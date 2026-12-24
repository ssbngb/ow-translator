param([switch]$InstallForApp)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$modelDirectory = if ($InstallForApp) {
    Join-Path $env:LOCALAPPDATA 'OWTranslator/rapidocr-v6-multilingual'
} else {
    Join-Path $repoRoot 'dist/rapidocr-v6-multilingual'
}
New-Item -ItemType Directory -Path $modelDirectory -Force | Out-Null

$files = @(
    @{
        Name = 'PP-OCRv6_det_small.onnx'
        Uri = 'https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv6/det/PP-OCRv6_det_small.onnx'
        Sha256 = '090f04abcd9d9a7498bc4ebf677e4cb9bdce1fe4197ddb7e529f1ef44e1ff94f'
    },
    @{
        Name = 'PP-OCRv6_rec_small.onnx'
        Uri = 'https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv6/rec/PP-OCRv6_rec_small.onnx'
        Sha256 = '6f327246b50388f3c176ae304bd95767ea6dc0c9ae92153ef8cbe210b3c14884'
    },
    @{
        Name = 'ppocrv6_dict.txt'
        Uri = 'https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/paddle/PP-OCRv6/rec/PP-OCRv6_rec_small/ppocrv6_dict.txt'
        Sha256 = 'b5f2bfe2bdd9448429e3e82b51c789775d9b42f2403d082b00662eb77e401c5d'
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
