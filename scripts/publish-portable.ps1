[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
    [ValidateSet('win-x64')][string]$Runtime = 'win-x64',
    [switch]$SelfContained
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repo 'src/OwTranslator.App/OwTranslator.App.csproj'
$dist = [System.IO.Directory]::CreateDirectory((Join-Path $repo 'dist'))
if ($dist.Attributes -band [System.IO.FileAttributes]::ReparsePoint) {
    throw "Cannot replace release artifacts through a linked dist directory: $($dist.FullName)"
}
$name = "OWTranslator-$Runtime"
$release = Join-Path $dist.FullName $name
$zip = "$release.zip"
$stage = Join-Path $dist.FullName ('.stage-' + [Guid]::NewGuid().ToString('N'))
$stagedRelease = Join-Path $stage $name
$stagedZip = "$stagedRelease.zip"
$previousRelease = Join-Path $stage 'previous-release'
$previousZip = Join-Path $stage 'previous.zip'

# Serialize replacements of the directory and ZIP. Windows releases the lock on process exit.
$lock = [System.IO.FileStream]::new((Join-Path $dist.FullName '.publish.lock'),
    [System.IO.FileMode]::OpenOrCreate, [System.IO.FileAccess]::ReadWrite,
    [System.IO.FileShare]::None, 4096, [System.IO.FileOptions]::DeleteOnClose)
$keepStage = $false
try {
    [void][System.IO.Directory]::CreateDirectory($stagedRelease)
    $deployment = $SelfContained.IsPresent.ToString().ToLowerInvariant()
    # An ordinary Release build may have left an up-to-date DLL with a local PDB path in its PE header.
    # Compile every referenced project in the fresh staging directory.
    & dotnet publish $project -c $Configuration -r $Runtime --self-contained $deployment -o $stagedRelease `
        --artifacts-path (Join-Path $stage 'build') -p:DebugType=none -p:DebugSymbols=false -p:CopyOutputSymbolsToPublishDirectory=false
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish exited $LASTEXITCODE." }
    Copy-Item -LiteralPath (Join-Path $repo 'LICENSE') -Destination $stagedRelease
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'portable-readme.md') -Destination (Join-Path $stagedRelease 'README.md')
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [System.IO.Compression.ZipFile]::CreateFromDirectory($stagedRelease, $stagedZip)
    & (Join-Path $PSScriptRoot 'audit-release.ps1') -SourceRoot $repo -ReleaseDir $stagedRelease -ZipPath $stagedZip

    # Promote only audited outputs, and restore the existing pair on a failed move.
    $installedDirectory = $false
    try {
        if ([System.IO.Directory]::Exists($release)) {
            [System.IO.Directory]::Move($release, $previousRelease)
        }
        if ([System.IO.File]::Exists($zip)) {
            [System.IO.File]::Move($zip, $previousZip)
        }
        [System.IO.Directory]::Move($stagedRelease, $release)
        $installedDirectory = $true
        [System.IO.File]::Move($stagedZip, $zip)
    } catch {
        $keepStage = $true
        if ($installedDirectory) { [System.IO.Directory]::Move($release, $stagedRelease) }
        if ([System.IO.Directory]::Exists($previousRelease)) {
            [System.IO.Directory]::Move($previousRelease, $release)
        }
        if ([System.IO.File]::Exists($previousZip)) { [System.IO.File]::Move($previousZip, $zip) }
        $keepStage = $false
        throw
    }
} finally {
    try {
        if ($keepStage) {
            Write-Warning "Recovery files retained in $stage."
        } elseif (Test-Path -LiteralPath $stage) {
            $stageInfo = Get-Item -LiteralPath $stage -Force
            if ($stageInfo.Parent.FullName -ne $dist.FullName -or
                $stageInfo.Name -notmatch '^\.stage-[0-9a-f]{32}$' -or
                $stageInfo.Attributes -band [System.IO.FileAttributes]::ReparsePoint) {
                throw "Unexpected staging path: $stage"
            }
            Remove-Item -LiteralPath $stageInfo.FullName -Recurse -Force
        }
    } finally { $lock.Dispose() }
}
Write-Host "Published directory: $release"
Write-Host "Published ZIP: $zip"
