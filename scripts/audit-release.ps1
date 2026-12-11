[CmdletBinding()]
param(
    [string]$SourceRoot,
    [string]$ReleaseDir,
    [string]$ZipPath,
    [string]$ExpectedManifestPath
)

$ErrorActionPreference = 'Stop'
if (!$SourceRoot) { $SourceRoot = Split-Path -Parent $PSScriptRoot }
$SourceRoot = (Get-Item -LiteralPath $SourceRoot).FullName
$manifestName = 'release-manifest.json'
$utf8 = [Text.UTF8Encoding]::new($false, $true)

function Test-ForbiddenName([string]$Name) {
    return ($Name -ilike 'oneocr*' -or $Name -ilike 'onnxruntime*' -or
            $Name -ilike '*.key' -or $Name -ilike 'config.json*' -or
            $Name -ilike '*.dpapi-backup-*' -or $Name -ilike '*.onemodel' -or $Name -ilike '*secret*')
}

function Assert-SourcePath([string]$Path, [string]$Context) {
    $parts = $Path -split '/'
    for ($i = 0; $i -lt $parts.Length; $i++) {
        # The managed OneOCR adapter source directory shares its name with the native runtime.
        if ($i -eq 2 -and $i -lt $parts.Length - 1 -and $Path.StartsWith('src/OwTranslator.Ocr/OneOcr/', [StringComparison]::Ordinal)) { continue }
        if (Test-ForbiddenName $parts[$i]) { throw "Forbidden file name in ${Context}: $Path" }
    }
}

function Get-SafeFiles([string]$Path, [switch]$Source) {
    $root = Get-Item -Force -LiteralPath $Path
    if (!$root.PSIsContainer -or ($root.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Cannot audit directory: $Path"
    }
    $pending = [Collections.Generic.Stack[string]]::new()
    $pending.Push($root.FullName)
    while ($pending.Count -gt 0) {
        foreach ($item in Get-ChildItem -Force -LiteralPath $pending.Pop()) {
            $relative = $item.FullName.Substring($root.FullName.Length + 1).Replace('\', '/')
            if ($Source -and $relative -eq '.git') { continue }
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint -or $item.LinkType -eq 'HardLink') {
                throw "Cannot audit a filesystem link: $relative"
            }
            if ($Source) {
                $sourcePath = if ($item.PSIsContainer) { "$relative/" } else { $relative }
                Assert-SourcePath $sourcePath 'worktree'
            } else { Assert-PackagePath $relative }
            if ($item.PSIsContainer) { $pending.Push($item.FullName) }
            elseif (!$Source) { $item }
        }
    }
}

function Read-Git([string]$Arguments) {
    $git = (Get-Command git -CommandType Application | Select-Object -First 1).Source
    $start = [Diagnostics.ProcessStartInfo]::new($git, "--no-replace-objects -c core.commitGraph=false $Arguments")
    $start.WorkingDirectory = $SourceRoot
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.StandardOutputEncoding = $utf8
    $environment = $start.EnvironmentVariables
    foreach ($name in @($environment.Keys)) {
        if ($name -like 'GIT_*') { $environment.Remove($name) }
    }
    $environment['GIT_CONFIG_NOSYSTEM'] = '1'
    $environment['GIT_CONFIG_GLOBAL'] = 'NUL'
    $environment['GIT_NO_LAZY_FETCH'] = '1'
    $process = [Diagnostics.Process]::Start($start)
    try {
        $output = $process.StandardOutput.ReadToEnd()
        $process.WaitForExit()
        if ($process.ExitCode -ne 0) { throw "Git audit command failed: $Arguments" }
        return $output
    } finally { $process.Dispose() }
}

function Assert-GitEntries([string]$Records, [string]$Context, [switch]$AllowTrees) {
    foreach ($record in ($Records -split '\x00')) {
        if (!$record) { continue }
        $fields = $record -split "`t", 2
        if ($fields.Length -ne 2) { throw "Invalid Git record in $Context." }
        if ($AllowTrees -and $fields[0] -match '^040000 tree ') {
            Assert-SourcePath ($fields[1] + '/') $Context
            continue
        }
        if ($fields[0] -notmatch '^(100644|100755) ') { throw "Unverified Git mode in ${Context}: $($fields[1])" }
        Assert-SourcePath $fields[1] $Context
    }
}

function Test-GitPaths {
    $marker = Get-Item -Force -LiteralPath (Join-Path $SourceRoot '.git')
    if (($marker.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $marker.LinkType -eq 'HardLink') {
        throw 'Cannot audit a linked Git repository marker.'
    }
    $gitRoot = [IO.Path]::GetFullPath((Read-Git 'rev-parse --show-toplevel').TrimEnd("`r", "`n"))
    if ($gitRoot -ine $SourceRoot) { throw 'Git worktree does not match SourceRoot.' }
    if ((Read-Git 'rev-parse --is-shallow-repository').Trim() -ne 'false') {
        throw 'Cannot audit incomplete Git history in a shallow repository.'
    }
    $graftPath = (Read-Git 'rev-parse --path-format=absolute --git-path info/grafts').TrimEnd("`r", "`n")
    if (Test-Path -LiteralPath $graftPath) { throw 'Cannot audit Git history with a graft file.' }
    Assert-GitEntries (Read-Git 'ls-files --stage -z') 'index'
    $trees = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($line in ((Read-Git 'log --all --format=%T') -split '\r?\n')) {
        if (!$line) { continue }
        if ($line -notmatch '^(?:[a-f0-9]{40}|[a-f0-9]{64})$') { throw 'Invalid Git tree ID.' }
        if ($trees.Add($line)) { Assert-GitEntries (Read-Git "ls-tree -r -t -z --full-tree $line") "history tree $line" -AllowTrees }
    }
    Write-Host "Scanned Git index and $($trees.Count) reachable trees."
}

function Assert-PackagePath([string]$Path) {
    if (!$Path -or !$Path.IsNormalized() -or $Path -match '[\\:\x00-\x1f\x7f<>"|?*]' -or $Path.StartsWith('/')) {
        throw "Invalid release path: $Path"
    }
    foreach ($part in ($Path -split '/')) {
        if (!$part -or $part.EndsWith('.') -or $part.EndsWith(' ') -or
            $part -match '^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])(?:\.|$)') { throw "Invalid release path: $Path" }
        if ((Test-ForbiddenName $part) -or $part -ilike '*.pdb') { throw "Forbidden file name in release: $Path" }
    }
}

function Get-StreamHash([IO.Stream]$Stream) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($sha.ComputeHash($Stream)).Replace('-', '') }
    finally { $sha.Dispose() }
}

# Read the PE debug table on both Windows PowerShell 5.1 and PowerShell 7.
if (!('OwReleaseDebugTable' -as [type])) {
    Add-Type -TypeDefinition @"
using System;
using System.IO;
public static class OwReleaseDebugTable {
    public static void Check(Stream source) {
        var reader = new BinaryReader(source);
        if (reader.ReadUInt16() != 0x5a4d) throw new InvalidDataException("Missing DOS header.");
        source.Position = 0x3c;
        source.Position = reader.ReadUInt32();
        if (reader.ReadUInt32() != 0x4550) throw new InvalidDataException("Missing PE header.");
        reader.ReadUInt16();
        int sections = reader.ReadUInt16();
        source.Position += 12;
        int optionalSize = reader.ReadUInt16();
        reader.ReadUInt16();
        long optional = source.Position;
        ushort magic = reader.ReadUInt16();
        int directories = magic == 0x10b ? 96 : magic == 0x20b ? 112 : 0;
        if (directories == 0 || optionalSize < directories + 56) throw new InvalidDataException("Invalid PE optional header.");
        source.Position = optional + directories - 4;
        if (reader.ReadUInt32() < 7) return;
        source.Position = optional + directories + 6 * 8;
        long address = reader.ReadUInt32();
        long size = reader.ReadUInt32();
        if (size == 0 && address == 0) return;
        if (size == 0 || size % 28 != 0) throw new InvalidDataException("Invalid PE debug directory.");
        for (int i = 0; i < sections; i++) {
            source.Position = optional + optionalSize + i * 40 + 8;
            uint virtualSize = reader.ReadUInt32();
            long section = reader.ReadUInt32();
            uint rawSize = reader.ReadUInt32();
            long offset = reader.ReadUInt32();
            long relative = address - section;
            if (relative < 0 || relative >= Math.Max(virtualSize, rawSize)) continue;
            if (relative + size > rawSize || offset + relative + size > source.Length)
                throw new InvalidDataException("Invalid PE debug directory bounds.");
            for (long entry = 0; entry < size; entry += 28) {
                source.Position = offset + relative + entry + 12;
                if (reader.ReadUInt32() == 2) throw new InvalidDataException("PE CodeView record is forbidden in project binaries.");
            }
            return;
        }
        throw new InvalidDataException("PE debug directory is outside the sections.");
    }
}
"@
}

function Read-PackageJson($Files, [scriptblock]$Open, [string]$Name) {
    $stream = & $Open $Files[$Name]
    $reader = [IO.StreamReader]::new($stream, $utf8, $true)
    try { return ($reader.ReadToEnd() | ConvertFrom-Json) }
    finally { $reader.Dispose() }
}

function Assert-PublishedDependencies($Files, [scriptblock]$Open, [bool]$SelfContained) {
    $deps = Read-PackageJson $Files $Open 'OwTranslator.App.deps.json'
    $options = (Read-PackageJson $Files $Open 'OwTranslator.App.runtimeconfig.json').runtimeOptions
    $targetName = [string]$deps.runtimeTarget.name
    if ($targetName -notmatch '^\.NETCoreApp,Version=v\d+\.\d+/win-x64$' -or !$deps.targets) {
        throw 'Invalid win-x64 dependency target.'
    }
    $target = $deps.targets.PSObject.Properties[$targetName].Value
    if (!$target) { throw 'Missing win-x64 dependency target.' }

    $frameworks = if ($SelfContained) { $options.includedFrameworks } else { $options.frameworks }
    foreach ($frameworkName in @('Microsoft.NETCore.App', 'Microsoft.WindowsDesktop.App')) {
        $framework = @($frameworks | Where-Object name -CEQ $frameworkName)
        if ($framework.Count -ne 1 -or !$framework[0].version) { throw "Missing runtime framework: $frameworkName" }
        if ($SelfContained) {
            $pack = $target.PSObject.Properties["runtimepack.$frameworkName.Runtime.win-x64/$($framework[0].version)"]
            if (!$pack -or !$pack.Value.runtime -or !$pack.Value.native) { throw "Missing runtime pack: $frameworkName" }
        }
    }
    if (($SelfContained -and $options.frameworks) -or (!$SelfContained -and $options.includedFrameworks)) {
        throw 'Runtime configuration does not match the package deployment mode.'
    }

    foreach ($library in $target.PSObject.Properties) {
        foreach ($dependency in $library.Value.dependencies.PSObject.Properties) {
            if (!$target.PSObject.Properties["$($dependency.Name)/$($dependency.Value)"]) {
                throw "Missing dependency library: $($dependency.Name)"
            }
        }
        foreach ($section in @('runtime', 'native', 'resources', 'runtimeTargets')) {
            $assets = $library.Value.PSObject.Properties[$section]
            if (!$assets) { continue }
            foreach ($asset in $assets.Value.PSObject.Properties) {
                if ($section -eq 'runtimeTargets' -and $asset.Value.rid -ne 'win-x64') { continue }
                $path = ($asset.Name -split '/')[-1]
                if ($path -eq '_._') { continue }
                if ($section -eq 'resources' -or $asset.Value.assetType -eq 'resources') {
                    if (!$asset.Value.locale) { throw "Missing asset locale: $($asset.Name)" }
                    $path = "$($asset.Value.locale)/$path"
                }
                Assert-PackagePath $path
                if (!$Files.ContainsKey($path)) { throw "Missing dependency asset: $path" }
            }
        }
    }
}

function Test-Package($Files, [scriptblock]$Open, [string]$ExpectedManifestHash) {
    if (!$Files.ContainsKey($manifestName)) { throw 'Missing release manifest.' }
    $stream = & $Open $Files[$manifestName]
    $manifestBytes = [IO.MemoryStream]::new()
    try {
        $stream.CopyTo($manifestBytes)
        $manifestBytes.Position = 0
        $manifestHash = Get-StreamHash $manifestBytes
        if ($ExpectedManifestHash -and $manifestHash -ine $ExpectedManifestHash) {
            throw 'Package manifest differs from the trusted expected manifest.'
        }
        $manifestBytes.Position = 0
        $reader = [IO.StreamReader]::new($manifestBytes, $utf8, $true)
        try { $manifest = $reader.ReadToEnd() | ConvertFrom-Json }
        finally { $reader.Dispose() }
    } finally { $stream.Dispose(); $manifestBytes.Dispose() }
    if ($manifest.Format -ne 1 -or $manifest.SelfContained -isnot [bool]) { throw 'Invalid release manifest.' }
    $expected = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($item in $manifest.Files) {
        Assert-PackagePath $item.Path
        if ($item.Path -ieq $manifestName -or $item.SHA256 -notmatch '^[a-fA-F0-9]{64}$' -or $expected.ContainsKey($item.Path)) {
            throw "Invalid or duplicate manifest entry: $($item.Path)"
        }
        $expected.Add($item.Path, $item.SHA256)
    }
    $required = @('OwTranslator.App.exe','OwTranslator.App.dll','OwTranslator.Core.dll','OwTranslator.Ocr.dll',
        'OwTranslator.App.deps.json','OwTranslator.App.runtimeconfig.json','Microsoft.Windows.SDK.NET.dll',
        'WinRT.Runtime.dll','LICENSE','README.md')
    if ($manifest.SelfContained) {
        $required += @('coreclr.dll', 'hostpolicy.dll', 'hostfxr.dll', 'PresentationFramework.dll',
            'PresentationCore.dll', 'WindowsBase.dll', 'System.Xaml.dll', 'wpfgfx_cor3.dll')
    }
    elseif ($expected.ContainsKey('coreclr.dll')) { throw 'Unexpected runtime in framework-dependent package.' }
    foreach ($name in $required) { if (!$expected.ContainsKey($name)) { throw "Missing required release file: $name" } }
    if ($Files.Count -ne $expected.Count + 1) { throw 'Release file count does not match the manifest.' }
    foreach ($name in $expected.Keys) {
        $parent = $name
        while ($parent.Contains('/')) {
            $parent = $parent.Substring(0, $parent.LastIndexOf('/'))
            if ($Files.ContainsKey($parent)) { throw "Release path is both a file and a directory: $parent" }
        }
        if (!$Files.ContainsKey($name)) { throw "Release file is missing: $name" }
        $stream = & $Open $Files[$name]
        try {
            if ((Get-StreamHash $stream) -ine $expected[$name]) { throw "SHA-256 mismatch: $name" }
        } finally { $stream.Dispose() }
        if ($name -in @('OwTranslator.App.dll','OwTranslator.Core.dll','OwTranslator.Ocr.dll')) {
            $stream = & $Open $Files[$name]
            $memory = [IO.MemoryStream]::new()
            try {
                $stream.CopyTo($memory)
                $memory.Position = 0
                [OwReleaseDebugTable]::Check($memory)
            } finally { $stream.Dispose(); $memory.Dispose() }
        }
    }
    Assert-PublishedDependencies $Files $Open $manifest.SelfContained
    $expected.Add($manifestName, $manifestHash)
    return ,$expected
}

function Test-Worker([string]$Exe) {
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $Exe
    $start.WorkingDirectory = [IO.Path]::GetDirectoryName($Exe)
    $start.Arguments = '--oneocr-worker --self-test'
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $worker = [Diagnostics.Process]::Start($start)
    try {
        if (!$worker.WaitForExit(15000)) {
            $worker.Kill()
            throw 'Worker self-test timed out.'
        }
        if ($worker.ExitCode -ne 0) { throw "Worker self-test exited $($worker.ExitCode)." }
        Write-Host 'Worker protocol and managed dependencies passed the self-test.'
    } finally { $worker.Dispose() }
}

if (!$PSBoundParameters.ContainsKey('ReleaseDir') -and !$PSBoundParameters.ContainsKey('ZipPath')) {
    $portable = Join-Path $SourceRoot 'dist/OWTranslator-win-x64'
    if ((Test-Path -LiteralPath $portable) -or (Test-Path -LiteralPath "$portable.zip")) {
        $ReleaseDir = $portable
        $ZipPath = "$portable.zip"
    }
}

Get-SafeFiles $SourceRoot -Source
Test-GitPaths
$expectedManifestHash = $null
if ($ExpectedManifestPath) {
    $expectedManifestHash = (Get-FileHash -LiteralPath $ExpectedManifestPath -Algorithm SHA256).Hash
}
if ($ZipPath -and !$ReleaseDir -and !$expectedManifestHash) {
    throw 'Independent ZIP audit requires -ExpectedManifestPath from a trusted source.'
}
$directoryHashes = $null
if ($ReleaseDir) {
    $root = (Get-Item -LiteralPath $ReleaseDir).FullName
    $files = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($file in (Get-SafeFiles $root)) {
        $files.Add($file.FullName.Substring($root.Length + 1).Replace('\', '/'), $file)
    }
    $directoryHashes = Test-Package $files { param($file) $file.OpenRead() } $expectedManifestHash
    Write-Host "Verified release directory ($($files.Count) files): $root"
}
if ($ZipPath) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::OpenRead((Get-Item -LiteralPath $ZipPath).FullName)
    try {
        $entries = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::OrdinalIgnoreCase)
        foreach ($entry in $archive.Entries) {
            $name = $entry.FullName
            Assert-PackagePath $name
            $type = ($entry.ExternalAttributes -shr 16) -band 0xf000
            if (($type -ne 0 -and $type -ne 0x8000) -or
                ($entry.ExternalAttributes -band ([IO.FileAttributes]::ReparsePoint -bor [IO.FileAttributes]::Directory)) -or
                $entries.ContainsKey($name)) { throw "Invalid or duplicate ZIP entry: $name" }
            $entries.Add($name, $entry)
        }
        $zipHashes = Test-Package $entries { param($entry) $entry.Open() } $expectedManifestHash
        if ($directoryHashes) {
            if ($directoryHashes.Count -ne $zipHashes.Count) { throw 'ZIP file count differs from the directory.' }
            foreach ($name in $directoryHashes.Keys) {
                if (!$zipHashes.ContainsKey($name) -or $zipHashes[$name] -ine $directoryHashes[$name]) {
                    throw "ZIP and release directory differ: $name"
                }
            }
        }
        Write-Host "Verified ZIP ($($entries.Count) files): $ZipPath"
    } finally { $archive.Dispose() }
}
if ($ReleaseDir) { Test-Worker (Join-Path $root 'OwTranslator.App.exe') }
Write-Host 'Release audit passed for the listed targets.'
