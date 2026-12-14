# GiNZA を NER として使う準備をする。
#   1. %LOCALAPPDATA%\kawarimi-shiryo\.venv-ginza に Python の仮想環境を作り、ginza とモデルを入れる
#   2. %LOCALAPPDATA%\kawarimi-shiryo\settings.json の NerEngine を "ginza" にする（-NoSettings で省略）
# アプリは .venv-ginza\Scripts\python.exe と、アプリのフォルダの tools\ginza_ner_server.py を自動で探す。
# 設定を書き換えるので、アプリを閉じてから実行する。
param(
    [ValidateSet("ja_ginza_electra", "ja_ginza")]
    [string]$Model = "ja_ginza_electra",   # 精度重視。軽くしたいときは ja_ginza
    [string]$PythonVersion = "3.12",       # GiNZA（spaCy）が対応している版
    [string]$Destination = (Join-Path $env:LOCALAPPDATA "kawarimi-shiryo\.venv-ginza"),
    [switch]$NoSettings
)
$ErrorActionPreference = "Stop"

# 動作を確かめた版に固定する（知らないうちに別の版が入らないように）
$versions = @{
    "ginza"            = "5.3.1"
    "ja_ginza_electra" = "5.3.1"
    "ja_ginza"         = "5.3.0"
}

$python = Join-Path $Destination "Scripts\python.exe"
if (-not (Test-Path $python)) {
    Write-Host "仮想環境を作っています: $Destination（Python $PythonVersion）"
    py "-$PythonVersion" -m venv $Destination
    if ($LASTEXITCODE -ne 0) { throw "Python $PythonVersion で仮想環境を作れませんでした。py -0p で入っている版を確かめ、-PythonVersion で指定してください。" }
}

Write-Host "ginza と $Model を入れています（数百 MB あります）"
& $python -m pip install -U pip
& $python -m pip install "ginza==$($versions['ginza'])" "$Model==$($versions[$Model])"
if ($LASTEXITCODE -ne 0) { throw "pip install に失敗しました。" }

# モデル名はコードに埋め込まず、引数で渡す
& $python -c "import sys, spacy; spacy.load(sys.argv[1]); print('GiNZA を読み込めました')" $Model
if ($LASTEXITCODE -ne 0) { throw "GiNZA を読み込めませんでした。" }

if (-not $NoSettings) {
    $dir = Join-Path $env:LOCALAPPDATA "kawarimi-shiryo"
    $path = Join-Path $dir "settings.json"
    New-Item -ItemType Directory -Force $dir | Out-Null
    $settings = if (Test-Path $path) { Get-Content $path -Raw -Encoding utf8 | ConvertFrom-Json } else { [pscustomobject]@{} }
    $settings | Add-Member -Force -NotePropertyName NerEngine -NotePropertyValue "ginza"
    $settings | Add-Member -Force -NotePropertyName GinzaModel -NotePropertyValue $Model
    $settings | ConvertTo-Json | Set-Content $path -Encoding utf8
    Write-Host "設定を NerEngine = ginza（$Model）にしました: $path"
}

Write-Host "準備ができました。アプリを起動し、診断の画面で NER が GiNZA になっているか確かめてください。"
