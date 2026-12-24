param([switch]$InstallForApp)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$modelDirectory = if ($InstallForApp) {
    Join-Path $env:LOCALAPPDATA 'OWTranslator/rapidocr-chinese'
} else {
    Join-Path $repoRoot 'dist/rapidocr-chinese'
}
New-Item -ItemType Directory -Path $modelDirectory -Force | Out-Null

$files = @(
    @{
        Name = 'ch_PP-OCRv5_mobile_det.onnx'
        Uri = 'https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv5/det/ch_PP-OCRv5_mobile_det.onnx'
        Sha256 = '4d97c44a20d30a81aad087d6a396b08f786c4635742afc391f6621f5c6ae78ae'
    },
    @{
        Name = 'ch_PP-OCRv5_rec_mobile.onnx'
        Uri = 'https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv5/rec/ch_PP-OCRv5_rec_mobile.onnx'
        Sha256 = '5825fc7ebf84ae7a412be049820b4d86d77620f204a041697b0494669b1742c5'
    },
    @{
        Name = 'ppocrv5_dict.txt'
        Uri = 'https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/paddle/PP-OCRv5/rec/ch_PP-OCRv5_rec_mobile/ppocrv5_dict.txt'
        Sha256 = 'd1979e9f794c464c0d2e0b70a7fe14dd978e9dc644c0e71f14158cdf8342af1b'
    }
)

foreach ($file in $files) {
    $target = Join-Path $modelDirectory $file.Name
    $temporary = "$target.download"
    try {
        Invoke-WebRequest -Uri $file.Uri -OutFile $temporary
        if ((Get-Item -LiteralPath $temporary).Length -le 0) {
            throw "Downloaded model file is empty: $($file.Name)"
        }
        $actual = (Get-FileHash -LiteralPath $temporary -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($file.Sha256 -and $actual -ne $file.Sha256) {
            throw "SHA-256 mismatch for $($file.Name). Expected $($file.Sha256), received $actual."
        }
        Move-Item -LiteralPath $temporary -Destination $target -Force
        $sizeMiB = [Math]::Round((Get-Item -LiteralPath $target).Length / 1MB, 2)
        Write-Host "$($file.Name) ready ($sizeMiB MiB; SHA-256 $actual)"
    }
    finally {
        if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary }
    }
}
