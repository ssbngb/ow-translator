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
            $Name -ilike '*.key' -or $Name -ieq 'config.json')
}

function Test-Directory([string]$Path, [switch]$Source) {
    $root = Get-Item -Force -LiteralPath $Path
    if (!$root.PSIsContainer) { throw "Expected a directory: $Path" }
    $pending = [System.Collections.Generic.Stack[string]]::new()
    $pending.Push($root.FullName)
    while ($pending.Count -gt 0) {
        foreach ($item in Get-ChildItem -Force -LiteralPath $pending.Pop()) {
            if ($item.PSIsContainer) {
                if ($Source -and $item.Name -in @('.git', 'bin', 'obj', 'dist', 'publish')) { continue }
                if ($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) {
                    throw "Cannot audit a directory link recursively: $($item.FullName)"
                }
                $pending.Push($item.FullName)
            } elseif (Test-ForbiddenName $item.Name) {
                $violations.Add($item.FullName)
            }
        }
    }
    Write-Host "Scanned directory: $($root.FullName)"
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
if ($ReleaseDir) { Test-Directory $ReleaseDir }
if ($ZipPath) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [System.IO.Compression.ZipFile]::OpenRead((Get-Item -LiteralPath $ZipPath).FullName)
    try {
        foreach ($entry in $archive.Entries) {
            $name = ($entry.FullName -split '[\\/]')[-1]
            if (Test-ForbiddenName $name) {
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
    $start.Arguments = '--oneocr-worker'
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
        Write-Host 'Bare --oneocr-worker exited 0.'
    } finally {
        $worker.Dispose()
    }
}
Write-Host 'Release audit passed for the listed targets.'
