[CmdletBinding()]
param(
    [string]$SourceRoot,
    [string]$ReleaseDir,
    [string]$ZipPath
)

$ErrorActionPreference = 'Stop'
if (!$SourceRoot) { $SourceRoot = Split-Path -Parent $PSScriptRoot }
$violations = [System.Collections.Generic.List[string]]::new()

function Test-ForbiddenName([string]$Name) {
    return ($Name -ilike 'oneocr*' -or $Name -ilike 'onnxruntime*' -or
            $Name -ilike '*.key' -or $Name -ieq 'config.json' -or
            $Name -ilike '*.onemodel' -or $Name -ilike '*secret*')
}

function Test-Directory([string]$Path, [switch]$Source) {
    $root = Get-Item -Force -LiteralPath $Path
    if (!$root.PSIsContainer) { throw "Expected a directory: $Path" }
    if ($root.Attributes -band [System.IO.FileAttributes]::ReparsePoint) { throw "Cannot audit linked root: $Path" }
    $pending = [System.Collections.Generic.Stack[string]]::new()
    $pending.Push($root.FullName)
    while ($pending.Count -gt 0) {
        foreach ($item in Get-ChildItem -Force -LiteralPath $pending.Pop()) {
            if ($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) {
                throw "Cannot audit a filesystem link: $($item.FullName)"
            }
            if ($item.PSIsContainer) {
                if ($Source -and $item.Name -in @('.git', 'bin', 'obj', 'dist', 'publish')) { continue }
                $pending.Push($item.FullName)
            } elseif ((Test-ForbiddenName $item.Name) -or (!$Source -and $item.Extension -ieq '.pdb')) {
                $violations.Add($item.FullName)
            }
        }
    }
    Write-Host "Scanned directory: $($root.FullName)"
}

# Check staged paths even when their working-tree directories are excluded.
# NUL delimiters preserve quoted, non-ASCII and multiline filenames.
function Read-GitRecords([string]$Arguments) {
    $start = [Diagnostics.ProcessStartInfo]::new('git', $Arguments)
    $start.WorkingDirectory = (Get-Item -LiteralPath $SourceRoot).FullName
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.StandardOutputEncoding = [Text.Encoding]::UTF8
    $process = [Diagnostics.Process]::Start($start)
    try {
        $records = $process.StandardOutput.ReadToEnd()
        $process.WaitForExit()
        if ($process.ExitCode -ne 0) { throw "Git audit command failed: $Arguments" }
        $records -split '\x00'
    } finally { $process.Dispose() }
}

function Test-GitPaths {
    foreach ($record in (Read-GitRecords 'ls-files --stage -z')) {
        if (!$record) { continue }
        $fields = $record -split "`t", 2
        if ($fields.Length -ne 2) { throw 'Invalid Git index record.' }
        if ($fields[0].StartsWith('120000 ') -or (Test-ForbiddenName ($fields[1] -split '/')[-1])) {
            $violations.Add("index: $($fields[1])")
        }
    }
    # Include removed and renamed files in all locally reachable branches and tags.
    foreach ($path in (Read-GitRecords 'log --all --format= --name-only -z --')) {
        if ($path -and (Test-ForbiddenName ($path -split '/')[-1])) { $violations.Add("history: $path") }
    }
}

# Without explicit targets, also check the portable release if it exists.
if (!$PSBoundParameters.ContainsKey('ReleaseDir') -and !$PSBoundParameters.ContainsKey('ZipPath')) {
    $portable = Join-Path $SourceRoot 'dist/OWTranslator-win-x64'
    if ((Test-Path -LiteralPath $portable) -or (Test-Path -LiteralPath "$portable.zip")) {
        $ReleaseDir = $portable
        $ZipPath = "$portable.zip"
    }
}

Test-Directory $SourceRoot -Source
if (Test-Path -LiteralPath (Join-Path $SourceRoot '.git')) { Test-GitPaths }
if ($ReleaseDir) { Test-Directory $ReleaseDir }
if ($ZipPath) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [System.IO.Compression.ZipFile]::OpenRead((Get-Item -LiteralPath $ZipPath).FullName)
    try {
        foreach ($entry in $archive.Entries) {
            $name = ($entry.FullName -split '[\\/]')[-1]
            $unixType = ($entry.ExternalAttributes -shr 16) -band 0xf000
            if ((Test-ForbiddenName $name) -or $name -ilike '*.pdb' -or $unixType -eq 0xa000 -or
                ($entry.ExternalAttributes -band [System.IO.FileAttributes]::ReparsePoint)) {
                $violations.Add("${ZipPath}!/$($entry.FullName)")
            }
        }
    } finally {
        $archive.Dispose()
    }
    Write-Host "Scanned ZIP entries: $ZipPath"
}

if ($violations.Count) {
    throw ("Forbidden file names found:" + [Environment]::NewLine + ($violations -join [Environment]::NewLine))
}

if ($ReleaseDir) {
    $exe = Get-Item -LiteralPath (Join-Path $ReleaseDir 'OwTranslator.App.exe')
    $start = [System.Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $exe.FullName
    $start.WorkingDirectory = $exe.DirectoryName
    $start.Arguments = '--oneocr-worker --self-test'
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.WindowStyle = [System.Diagnostics.ProcessWindowStyle]::Hidden
    $worker = [System.Diagnostics.Process]::Start($start)
    try {
        if (!$worker.WaitForExit(15000)) {
            $worker.Kill()
            $worker.WaitForExit()
            throw "Worker smoke check timed out: $($exe.FullName) --oneocr-worker"
        }
        if ($worker.ExitCode -ne 0) { throw "Worker smoke check exited $($worker.ExitCode): $($exe.FullName)" }
        Write-Host 'Worker protocol and managed dependencies passed the self-test.'
    } finally {
        $worker.Dispose()
    }
}
Write-Host 'Release audit passed for the listed targets.'
