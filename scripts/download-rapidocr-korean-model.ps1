param([switch]$InstallForApp)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$modelDirectory = if ($InstallForApp) {
    Join-Path $env:LOCALAPPDATA 'OWTranslator/rapidocr-korean'
} else {
    Join-Path $repoRoot 'dist/rapidocr-korean'
}
New-Item -ItemType Directory -Path $modelDirectory -Force | Out-Null

$files = @(
    @{
        Name = 'korean_PP-OCRv5_rec_mobile.onnx'
        Uri = 'https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv5/rec/korean_PP-OCRv5_rec_mobile.onnx'
        Sha256 = 'cd6e2ea50f6943ca7271eb8c56a877a5a90720b7047fe9c41a2e541a25773c9b'
    },
    @{
        Name = 'ppocrv5_korean_dict.txt'
        Uri = 'https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/paddle/PP-OCRv5/rec/korean_PP-OCRv5_rec_mobile/ppocrv5_korean_dict.txt'
        Sha256 = 'a88071c68c01707489baa79ebe0405b7beb5cca229f4fc94cc3ef992328802d7'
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
        if ($file.Sha256) {
            $actual = (Get-FileHash -LiteralPath $temporary -Algorithm SHA256).Hash.ToLowerInvariant()
            if ($actual -ne $file.Sha256) {
                throw "SHA-256 mismatch for $($file.Name). Expected $($file.Sha256), received $actual."
            }
        }
        Move-Item -LiteralPath $temporary -Destination $target -Force
        $sizeMiB = [Math]::Round((Get-Item -LiteralPath $target).Length / 1MB, 2)
        Write-Host "$($file.Name) ready ($sizeMiB MiB)"
    }
    finally {
        if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary }
    }
}
