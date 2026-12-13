# NER モデル（XLM-RoBERTa 日本語 NER の ONNX 版、MIT ライセンス）を取得する。
# 元のモデル: https://huggingface.co/tsmatz/xlm-roberta-ner-japanese
# ONNX 版:    https://huggingface.co/jiting/xlm-roberta-ner-japanese_onnx
# 取得後は SHA-256 を確かめる。モデルは大きいのでリポジトリには含めない。
param(
    [string]$Destination = (Join-Path $PSScriptRoot "..\models\ner-ja-xlmr")
)
$ErrorActionPreference = "Stop"
$base = "https://huggingface.co/jiting/xlm-roberta-ner-japanese_onnx/resolve/main"
$files = @(
    @{ Remote = "onnx/model_quantized.onnx"; Local = "model.onnx";     Sha = "aced2a203ea3ac7e7ec6f6cb7a0044fc0b1391830c7c57563bdf2018d2d75d8a" },
    @{ Remote = "tokenizer.json";            Local = "tokenizer.json"; Sha = "3a56def25aa40facc030ea8b0b87f3688e4b3c39eb8b45d5702b3a1300fe2a20" },
    @{ Remote = "config.json";               Local = "config.json";    Sha = $null }
)
New-Item -ItemType Directory -Force $Destination | Out-Null
foreach ($f in $files) {
    $out = Join-Path $Destination $f.Local
    if ((Test-Path $out) -and $f.Sha -and ((Get-FileHash $out -Algorithm SHA256).Hash -eq $f.Sha.ToUpper())) {
        Write-Host "取得済み: $($f.Local)"
        continue
    }
    Write-Host "取得中: $($f.Remote)"
    Invoke-WebRequest -Uri "$base/$($f.Remote)" -OutFile $out
    if ($f.Sha -and ((Get-FileHash $out -Algorithm SHA256).Hash -ne $f.Sha.ToUpper())) {
        Remove-Item $out
        throw "SHA-256 が一致しません: $($f.Local)"
    }
}
Write-Host "NER モデルを $((Resolve-Path $Destination).Path) に置きました。"
