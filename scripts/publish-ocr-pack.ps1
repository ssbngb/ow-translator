[CmdletBinding()]
param(
    [string]$Version = '1.0.0',
    [string]$KoreanModelsDir = (Join-Path $env:LOCALAPPDATA 'OWTranslator\rapidocr-korean'),
    [string]$ChineseModelsDir = (Join-Path $env:LOCALAPPDATA 'OWTranslator\rapidocr-chinese'),
    [string]$OutputDir = (Join-Path (Split-Path -Parent $PSScriptRoot) 'dist')
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$workerProject = Join-Path $repo 'src/OwTranslator.RapidOcrWorker/OwTranslator.RapidOcrWorker.csproj'
$outRoot = [IO.Directory]::CreateDirectory($OutputDir).FullName
$stage = Join-Path $outRoot ('.ocr-pack-stage-' + [Guid]::NewGuid().ToString('N'))
$publishOut = Join-Path $stage 'publish'
$packRoot = Join-Path $stage 'pack'
$zipPath = Join-Path $outRoot 'OWTranslator-ocr-pack-win-x64.zip'

$pinnedModels = @(
    @{ Rel = 'models/v5/ch_PP-OCRv5_mobile_det.onnx'; SourceDir = $ChineseModelsDir; Name = 'ch_PP-OCRv5_mobile_det.onnx'; Sha256 = '4d97c44a20d30a81aad087d6a396b08f786c4635742afc391f6621f5c6ae78ae' },
    @{ Rel = 'models/v5/ch_PP-OCRv5_rec_mobile.onnx'; SourceDir = $ChineseModelsDir; Name = 'ch_PP-OCRv5_rec_mobile.onnx'; Sha256 = '5825fc7ebf84ae7a412be049820b4d86d77620f204a041697b0494669b1742c5' },
    @{ Rel = 'models/v5/ppocrv5_dict.txt'; SourceDir = $ChineseModelsDir; Name = 'ppocrv5_dict.txt'; Sha256 = 'd1979e9f794c464c0d2e0b70a7fe14dd978e9dc644c0e71f14158cdf8342af1b' },
    @{ Rel = 'models/v5/korean_PP-OCRv5_rec_mobile.onnx'; SourceDir = $KoreanModelsDir; Name = 'korean_PP-OCRv5_rec_mobile.onnx'; Sha256 = 'cd6e2ea50f6943ca7271eb8c56a877a5a90720b7047fe9c41a2e541a25773c9b' },
    @{ Rel = 'models/v5/ppocrv5_korean_dict.txt'; SourceDir = $KoreanModelsDir; Name = 'ppocrv5_korean_dict.txt'; Sha256 = 'a88071c68c01707489baa79ebe0405b7beb5cca229f4fc94cc3ef992328802d7' }
)

try {
    [void][IO.Directory]::CreateDirectory($packRoot)
    & dotnet publish $workerProject -c Release -r win-x64 --self-contained false -o $publishOut `
        --artifacts-path (Join-Path $stage 'build') -p:DebugType=none -p:DebugSymbols=false -p:CopyOutputSymbolsToPublishDirectory=false
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)." }

    # Copy required worker managed & win-x64 native binaries only (no duplicate Core/Ocr DLLs, no non-Windows runtimes).
    $runtimeCopies = @(
        @{ Src = (Join-Path $publishOut 'OwTranslator.RapidOcrWorker.dll'); Dst = 'OwTranslator.RapidOcrWorker.dll'; Required = $true },
        @{ Src = (Join-Path $publishOut 'OwTranslator.RapidOcrWorker.deps.json'); Dst = 'OwTranslator.RapidOcrWorker.deps.json'; Required = $false },
        @{ Src = (Join-Path $publishOut 'Microsoft.ML.OnnxRuntime.dll'); Dst = 'Microsoft.ML.OnnxRuntime.dll'; Required = $true },
        @{ Src = (Join-Path $publishOut 'System.Numerics.Tensors.dll'); Dst = 'System.Numerics.Tensors.dll'; Required = $false }
    )
    foreach ($item in $runtimeCopies) {
        if (Test-Path -LiteralPath $item.Src) {
            Copy-Item -LiteralPath $item.Src -Destination (Join-Path $packRoot $item.Dst)
        } elseif ($item.Required) {
            throw "Missing required worker binary: $($item.Src)"
        }
    }

    $nativeDstDir = [IO.Directory]::CreateDirectory((Join-Path $packRoot 'runtimes\win-x64\native')).FullName
    foreach ($nativeName in @('onnxruntime.dll', 'onnxruntime_providers_shared.dll')) {
        $candidates = @(
            (Join-Path $publishOut "runtimes\win-x64\native\$nativeName"),
            (Join-Path $publishOut $nativeName)
        )
        $found = $candidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
        if ($found) {
            Copy-Item -LiteralPath $found -Destination (Join-Path $nativeDstDir $nativeName)
        } elseif ($nativeName -eq 'onnxruntime.dll') {
            throw "Missing native onnxruntime.dll in $publishOut"
        }
    }

    $modelsOutDir = [IO.Directory]::CreateDirectory((Join-Path $packRoot 'models\v5')).FullName
    foreach ($m in $pinnedModels) {
        $src = Join-Path $m.SourceDir $m.Name
        if (!(Test-Path -LiteralPath $src)) {
            throw "Missing model file: $src. Run download-rapidocr-korean-model.ps1 and download-rapidocr-chinese-model.ps1 first."
        }
        $actual = (Get-FileHash -LiteralPath $src -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actual -ne $m.Sha256) {
            throw "SHA-256 mismatch for $($m.Name): expected $($m.Sha256), got $actual."
        }
        Copy-Item -LiteralPath $src -Destination (Join-Path $modelsOutDir $m.Name)
    }

    $files = @(Get-ChildItem -LiteralPath $packRoot -File -Recurse | Sort-Object FullName | ForEach-Object {
        [ordered]@{
            Path = $_.FullName.Substring($packRoot.Length + 1).Replace('\', '/')
            SHA256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        }
    })
    $manifest = [ordered]@{
        Format = 1
        Version = $Version
        Runtime = 'win-x64'
        EntryAssembly = 'OwTranslator.RapidOcrWorker.dll'
        Files = $files
    }
    $manifestPath = Join-Path $packRoot 'pack-manifest.json'
    [IO.File]::WriteAllText($manifestPath, ($manifest | ConvertTo-Json -Depth 4), [Text.UTF8Encoding]::new($false))

    Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
    $tempZip = "$zipPath.tmp"
    if (Test-Path -LiteralPath $tempZip) { Remove-Item -LiteralPath $tempZip -Force }
    $archive = [IO.Compression.ZipFile]::Open($tempZip, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($entryPath in @($files.Path) + 'pack-manifest.json') {
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                $archive,
                (Join-Path $packRoot ($entryPath.Replace('/', '\'))),
                $entryPath,
                [IO.Compression.CompressionLevel]::Optimal)
        }
    } finally { $archive.Dispose() }

    if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
    Move-Item -LiteralPath $tempZip -Destination $zipPath
    $zipHash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText("$zipPath.sha256", "$zipHash  OWTranslator-ocr-pack-win-x64.zip`n", [Text.UTF8Encoding]::new($false))
    $sizeMiB = [Math]::Round((Get-Item -LiteralPath $zipPath).Length / 1MB, 2)
    Write-Host "Published OCR pack: $zipPath ($sizeMiB MiB, SHA-256: $zipHash)"
} finally {
    if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
}
