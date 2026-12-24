param(
    [Parameter(Mandatory = $true)][string]$TesseractExe,
    [Parameter(Mandatory = $true)][string]$DataDirectory,
    [string]$FixturesDirectory = (Join-Path (Split-Path -Parent $PSScriptRoot) 'dist/tesseract-fixtures'),
    [string]$Languages = 'eng+kor+jpn+chi_sim'
)

$ErrorActionPreference = 'Stop'

function Get-CharacterErrors([string]$Expected, [string]$Actual) {
    $expectedChars = [regex]::Replace($Expected, '\s+', '').ToCharArray()
    $actualChars = [regex]::Replace($Actual, '\s+', '').ToCharArray()
    $costs = [int[,]]::new($expectedChars.Length + 1, $actualChars.Length + 1)
    for ($i = 0; $i -le $expectedChars.Length; $i++) { $costs[$i, 0] = $i }
    for ($j = 0; $j -le $actualChars.Length; $j++) { $costs[0, $j] = $j }
    for ($i = 1; $i -le $expectedChars.Length; $i++) {
        for ($j = 1; $j -le $actualChars.Length; $j++) {
            $substitution = if ($expectedChars[$i - 1] -ceq $actualChars[$j - 1]) { 0 } else { 1 }
            $costs[$i, $j] = [Math]::Min(
                [Math]::Min($costs[($i - 1), $j] + 1, $costs[$i, ($j - 1)] + 1),
                $costs[($i - 1), ($j - 1)] + $substitution)
        }
    }
    return [pscustomobject]@{ Errors = $costs[$expectedChars.Length, $actualChars.Length]; Characters = $expectedChars.Length }
}

$times = [Collections.Generic.List[double]]::new()
$details = [Collections.Generic.List[string]]::new()
$exact = 0
$rows = 0
$rowCountErrors = 0
$characterErrors = 0
$characters = 0

foreach ($image in Get-ChildItem -LiteralPath $FixturesDirectory -Filter 'frame-*.png' | Sort-Object Name) {
    $expected = @(Get-Content -LiteralPath ([IO.Path]::ChangeExtension($image.FullName, '.txt')))
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $actual = @(& $TesseractExe $image.FullName stdout --tessdata-dir $DataDirectory --psm 6 -l $Languages 2>$null |
        Where-Object { $_ -and $_.Trim() })
    $timer.Stop()
    $times.Add($timer.Elapsed.TotalMilliseconds)
    $rowCountErrors += [Math]::Abs($actual.Count - $expected.Count)

    for ($i = 0; $i -lt [Math]::Min($expected.Count, $actual.Count); $i++) {
        $rows++
        $expectedNormalized = [regex]::Replace($expected[$i].Trim(), '\s+', '')
        $actualNormalized = [regex]::Replace($actual[$i].Trim(), '\s+', '')
        if ($actualNormalized -ceq $expectedNormalized) { $exact++ }
        $errorCount = Get-CharacterErrors $expected[$i] $actual[$i]
        $characterErrors += $errorCount.Errors
        $characters += $errorCount.Characters
        if ($actualNormalized -cne $expectedNormalized) {
            $details.Add("$($image.Name) [$i] expected=$($expected[$i]) actual=$($actual[$i])")
        }
    }
}

$sorted = @($times | Sort-Object)
$p50 = $sorted[[Math]::Ceiling(.50 * $sorted.Count) - 1]
$p95 = $sorted[[Math]::Ceiling(.95 * $sorted.Count) - 1]
"Data=$DataDirectory Languages=$Languages"
"exact=$exact/$rows row-count-errors=$rowCountErrors CER=$([Math]::Round(100 * $characterErrors / [Math]::Max(1, $characters), 2))% frames=$($times.Count) P50=$([Math]::Round($p50, 1))ms P95=$([Math]::Round($p95, 1))ms"
$details | Select-Object -First 12
