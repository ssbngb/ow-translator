[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ReleaseDir,
    [string]$SelfContainedReleaseDir
)

$ErrorActionPreference = 'Stop'
$ReleaseDir = (Get-Item -LiteralPath $ReleaseDir).FullName
if (!$SelfContainedReleaseDir) { $SelfContainedReleaseDir = "$ReleaseDir-self-contained" }
$SelfContainedReleaseDir = (Get-Item -LiteralPath $SelfContainedReleaseDir).FullName
$audit = Join-Path $PSScriptRoot 'audit-release.ps1'
$fixture = [IO.Directory]::CreateDirectory((Join-Path ([IO.Path]::GetTempPath()) ('ow-release-audit-' + [Guid]::NewGuid().ToString('N'))))
$source = Join-Path $fixture.FullName 'source'
$package = Join-Path $fixture.FullName 'package'
$selfContainedPackage = Join-Path $fixture.FullName 'self-contained-package'
$zip = Join-Path $fixture.FullName 'package.zip'
$originalManifest = Join-Path $ReleaseDir 'release-manifest.json'
$packageManifest = Join-Path $package 'release-manifest.json'
[void][IO.Directory]::CreateDirectory($source)
$passed = 0

function Assert-Rejected([string]$Expected, [scriptblock]$Action) {
    try { & $Action }
    catch {
        if ($_.ToString() -notlike "*$Expected*") { throw }
        $script:passed++
        Write-Host "Rejected fixture: $Expected"
        return
    }
    throw "Audit accepted a negative fixture: $Expected"
}

function Invoke-Git([string[]]$Options) {
    $result = & git --no-replace-objects -C $source @Options
    if ($LASTEXITCODE -ne 0) { throw "Git fixture setup failed: $Options" }
    return $result
}

function New-FixtureCommit([string]$Tree, [string[]]$Parents = @()) {
    $lines = @("tree $Tree") + @($Parents | ForEach-Object { "parent $_" }) +
        @('author Fixture <fixture@example.invalid> 1700000000 +0000',
          'committer Fixture <fixture@example.invalid> 1700000000 +0000', '', 'audit fixture')
    $id = ($lines -join "`n") | & git --no-replace-objects -C $source hash-object -t commit -w --stdin
    if ($LASTEXITCODE -ne 0) { throw 'Cannot create synthetic Git snapshot.' }
    return $id
}

function Update-Manifest([string]$ChangedPath, [string]$Directory = $package) {
    $manifestPath = Join-Path $Directory 'release-manifest.json'
    $changedFile = Join-Path $Directory $ChangedPath
    $manifest = Get-Content -Raw -LiteralPath $manifestPath | ConvertFrom-Json
    if (Test-Path -LiteralPath $changedFile) {
        ($manifest.Files | Where-Object Path -eq $ChangedPath).SHA256 =
            (Get-FileHash -LiteralPath $changedFile).Hash
    } else {
        $manifest.Files = @($manifest.Files | Where-Object Path -ne $ChangedPath)
    }
    $manifest | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $manifestPath -Encoding UTF8
}

function New-AuditZip([string]$Directory = $package) {
    [IO.File]::Delete($zip)
    $archive = [IO.Compression.ZipFile]::Open($zip, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($file in Get-ChildItem -LiteralPath $Directory -File -Force -Recurse) {
            $path = $file.FullName.Substring($Directory.Length + 1).Replace('\', '/')
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $file.FullName, $path,
                [IO.Compression.CompressionLevel]::Fastest)
        }
    } finally { $archive.Dispose() }
}

function New-CodeViewFixture {
    $projectDirectory = [IO.Directory]::CreateDirectory((Join-Path $fixture.FullName 'codeview'))
    $projectPath = Join-Path $projectDirectory.FullName 'AuditCodeViewFixture.csproj'
    [IO.File]::WriteAllText($projectPath, @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <DebugType>portable</DebugType>
    <DebugSymbols>true</DebugSymbols>
    <NuGetAudit>false</NuGetAudit>
  </PropertyGroup>
</Project>
'@)
    [IO.File]::WriteAllText((Join-Path $projectDirectory.FullName 'CodeViewFixture.cs'), 'internal sealed class CodeViewFixture { }')
    $output = Join-Path $projectDirectory.FullName 'output'
    & dotnet build $projectPath -c Release -o $output --nologo -v:q | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'CodeView fixture build failed.' }
    return (Join-Path $output 'AuditCodeViewFixture.dll')
}

try {
    $null = Invoke-Git @('init', '-q')
    $safeTree = Invoke-Git @('write-tree')
    $left = New-FixtureCommit $safeTree
    $rightTree = ('100644 blob ' + (('separate parent' | & git --no-replace-objects -C $source hash-object -w --stdin)) +
        "`tREADME.md") | & git --no-replace-objects -C $source mktree
    if ($LASTEXITCODE -ne 0) { throw 'Cannot create a distinct merge parent.' }
    $right = New-FixtureCommit $rightTree
    $independentBackup = Join-Path $source 'settings.snapshot.dpapi-backup-test'
    [IO.File]::WriteAllText($independentBackup, 'generated fixture')
    Assert-Rejected 'settings.snapshot.dpapi-backup-test' { & $audit -SourceRoot $source }
    [IO.File]::Delete($independentBackup)
    $name = 'config.json.dpapi-backup-test'
    [IO.File]::WriteAllText((Join-Path $source $name), 'generated fixture')
    Assert-Rejected 'Forbidden file name in worktree' { & $audit -SourceRoot $source }
    $null = Invoke-Git @('add', '--', $name)
    $mergeTree = Invoke-Git @('write-tree')
    $null = Invoke-Git @('rm', '-f', '--', $name)
    $merge = New-FixtureCommit $mergeTree @($left, $right)
    $tip = New-FixtureCommit $safeTree @($merge)
    $null = Invoke-Git @('update-ref', 'refs/heads/merge-fixture', $tip)
    Assert-Rejected 'Forbidden file name in history tree' { & $audit -SourceRoot $source }
    $replaceRef = "refs/replace/$merge"
    $null = Invoke-Git @('update-ref', $replaceRef, $left)
    Assert-Rejected 'Forbidden file name in history tree' { & $audit -SourceRoot $source }
    $null = Invoke-Git @('update-ref', '-d', $replaceRef)

    $otherRepo = [IO.Directory]::CreateDirectory((Join-Path $fixture.FullName 'other-repo')).FullName
    & git --no-replace-objects -C $otherRepo init -q
    if ($LASTEXITCODE -ne 0) { throw 'Cannot create clean alternate Git repository.' }
    $previousGitDir = [Environment]::GetEnvironmentVariable('GIT_DIR')
    $previousGitWorkTree = [Environment]::GetEnvironmentVariable('GIT_WORK_TREE')
    try {
        $env:GIT_DIR = Join-Path $otherRepo '.git'
        $env:GIT_WORK_TREE = $otherRepo
        Assert-Rejected 'Forbidden file name in history tree' { & $audit -SourceRoot $source }
    } finally {
        if ($null -eq $previousGitDir) { Remove-Item Env:GIT_DIR }
        else { $env:GIT_DIR = $previousGitDir }
        if ($null -eq $previousGitWorkTree) { Remove-Item Env:GIT_WORK_TREE }
        else { $env:GIT_WORK_TREE = $previousGitWorkTree }
    }
    $null = Invoke-Git @('update-ref', '-d', 'refs/heads/merge-fixture')
    $null = Invoke-Git @('update-index', '--add', '--cacheinfo', "160000,$tip,synthetic-submodule")
    Assert-Rejected 'Unverified Git mode in index' { & $audit -SourceRoot $source }
    $null = Invoke-Git @('update-index', '--force-remove', '--', 'synthetic-submodule')

    Copy-Item -LiteralPath $ReleaseDir -Destination $package -Recurse
    Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem

    $readme = Join-Path $package 'README.md'
    [IO.File]::AppendAllText($readme, 'independent ZIP mutation')
    New-AuditZip
    Assert-Rejected 'Independent ZIP audit requires -ExpectedManifestPath' { & $audit -SourceRoot $source -ZipPath $zip }
    Assert-Rejected 'SHA-256 mismatch: README.md' {
        & $audit -SourceRoot $source -ZipPath $zip -ExpectedManifestPath $originalManifest
    }
    Update-Manifest 'README.md'
    New-AuditZip
    Assert-Rejected 'Package manifest differs from the trusted expected manifest' {
        & $audit -SourceRoot $source -ZipPath $zip -ExpectedManifestPath $originalManifest
    }
    Assert-Rejected 'ZIP and release directory differ' {
        & $audit -SourceRoot $source -ReleaseDir $ReleaseDir -ZipPath $zip
    }
    [IO.File]::Delete($zip)
    $archive = [IO.Compression.ZipFile]::Open($zip, [IO.Compression.ZipArchiveMode]::Create)
    try {
        [void]$archive.CreateEntry('README.md')
        [void]$archive.CreateEntry('readme.md')
    } finally { $archive.Dispose() }
    Assert-Rejected 'duplicate ZIP entry' {
        & $audit -SourceRoot $source -ZipPath $zip -ExpectedManifestPath $originalManifest
    }

    [IO.File]::Delete((Join-Path $package 'OwTranslator.Ocr.dll'))
    Update-Manifest 'OwTranslator.Ocr.dll'
    New-AuditZip
    Assert-Rejected 'Missing required release file: OwTranslator.Ocr.dll' {
        & $audit -SourceRoot $source -ZipPath $zip -ExpectedManifestPath $packageManifest
    }

    Copy-Item -LiteralPath (New-CodeViewFixture) -Destination (Join-Path $package 'OwTranslator.Ocr.dll')
    Copy-Item -LiteralPath $originalManifest -Destination $packageManifest -Force
    Update-Manifest 'README.md'
    Update-Manifest 'OwTranslator.Ocr.dll'
    New-AuditZip
    Assert-Rejected 'CodeView record is forbidden' {
        & $audit -SourceRoot $source -ZipPath $zip -ExpectedManifestPath $packageManifest
    }

    Copy-Item -LiteralPath $SelfContainedReleaseDir -Destination $selfContainedPackage -Recurse
    $selfContainedManifest = Join-Path $selfContainedPackage 'release-manifest.json'
    $nativeAsset = 'System.IO.Compression.Native.dll'
    [IO.File]::Delete((Join-Path $selfContainedPackage $nativeAsset))
    Update-Manifest $nativeAsset $selfContainedPackage
    New-AuditZip $selfContainedPackage
    Assert-Rejected "Missing dependency asset: $nativeAsset" {
        & $audit -SourceRoot $source -ZipPath $zip -ExpectedManifestPath $selfContainedManifest
    }
    Copy-Item -LiteralPath (Join-Path $SelfContainedReleaseDir $nativeAsset) -Destination $selfContainedPackage
    Copy-Item -LiteralPath (Join-Path $SelfContainedReleaseDir 'release-manifest.json') -Destination $selfContainedManifest -Force
    [IO.File]::Delete((Join-Path $selfContainedPackage 'PresentationCore.dll'))
    Update-Manifest 'PresentationCore.dll' $selfContainedPackage
    New-AuditZip $selfContainedPackage
    Assert-Rejected 'Missing required release file: PresentationCore.dll' {
        & $audit -SourceRoot $source -ZipPath $zip -ExpectedManifestPath $selfContainedManifest
    }
    Write-Host "Release negative fixtures passed ($passed)."
} finally {
    $resolved = Get-Item -LiteralPath $fixture.FullName
    if ($resolved.Parent.FullName.TrimEnd('\') -ne [IO.Path]::GetTempPath().TrimEnd('\') -or
        $resolved.Name -notmatch '^ow-release-audit-[a-f0-9]{32}$' -or
        ($resolved.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Unexpected fixture directory.'
    }
    Remove-Item -Recurse -Force -LiteralPath $resolved.FullName
}
