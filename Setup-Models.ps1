[CmdletBinding()]
param([switch]$Vulkan, [switch]$SkipText, [switch]$ImportText, [switch]$ReviewFrames)
$ErrorActionPreference = 'Stop'
$root = Join-Path $PSScriptRoot 'LocalModels'
New-Item -ItemType Directory -Path $root -Force | Out-Null

function Download($url, $path) {
    if (Test-Path -LiteralPath $path) { return }
    & curl.exe -fL --retry 2 --output "$path.part" $url
    if ($LASTEXITCODE -ne 0) { throw "Download failed: $url" }
    Move-Item -LiteralPath "$path.part" -Destination $path -Force
}

$backend = if ($Vulkan) { 'vulkan' } else { 'cpu' }
$sd = Join-Path $root "sd-$backend"
$tag = 'master-1122-3b12781'
$asset = "sd-master-3b12781-bin-win-$backend-x64.zip"
if (!(Get-ChildItem $sd -Filter sd-cli.exe -File -Recurse -ErrorAction SilentlyContinue)) {
    $zip = Join-Path $root $asset
    Download "https://github.com/leejet/stable-diffusion.cpp/releases/download/$tag/$asset" $zip
    Expand-Archive -LiteralPath $zip -DestinationPath $sd -Force
}
$sdExe = Get-ChildItem $sd -Filter sd-cli.exe -File -Recurse | Select-Object -First 1
if (!$sdExe) { throw 'sd-cli.exe was not found in the release archive.' }

$checkpoint = Join-Path $root 'sd_turbo_q4_0.gguf'
Download 'https://huggingface.co/samoudi/sd-turbo-gguf/resolve/main/sd_turbo_q4_0.gguf' $checkpoint
if ((Get-FileHash -LiteralPath $checkpoint).Hash -ne 'd069ef2b2d3d5c2465662d706c242a1016db56163c109bd7e3008a94cdd00359') {
    throw "Checksum mismatch: $checkpoint"
}

$python = Join-Path $root 'piper-env/Scripts/python.exe'
if (!(Test-Path -LiteralPath $python)) {
    & python -m venv (Join-Path $root 'piper-env')
    if ($LASTEXITCODE -ne 0) { throw 'Python 3.9+ x64 is required.' }
}
& $python -m pip install 'piper-tts==1.8.0'
if ($LASTEXITCODE -ne 0) { throw 'Piper installation failed.' }
$voice = 'ru_RU-irina-medium.onnx'
$repository = 'https://huggingface.co/rhasspy/piper-voices/resolve/main/ru/ru_RU/irina/medium'
Download "$repository/$voice" (Join-Path $root $voice)
Download "$repository/$voice.json" (Join-Path $root "$voice.json")
$secondVoice = 'ru_RU-dmitri-medium.onnx'
$secondRepository = 'https://huggingface.co/rhasspy/piper-voices/resolve/main/ru/ru_RU/dmitri/medium'
Download "$secondRepository/$secondVoice" (Join-Path $root $secondVoice)
Download "$secondRepository/$secondVoice.json" (Join-Path $root "$secondVoice.json")

$textModel = if ($ImportText) { 'qwen2.5:3b' } else { 'qwen3:4b-instruct-2507-q4_K_M' }
$config = [ordered]@{
    textModel = $textModel
    imageExe = $sdExe.FullName.Substring($root.Length + 1)
    checkpoint = 'sd_turbo_q4_0.gguf'
    piperPython = 'piper-env/Scripts/python.exe'
    voiceModel = $voice
    secondVoiceModel = $secondVoice
    frameReviewModel = if ($ReviewFrames) { 'moondream:latest' } else { '' }
}
if ($ReviewFrames) {
    & ollama pull $config.frameReviewModel
    if ($LASTEXITCODE -ne 0) { throw 'Frame review model download failed.' }
}
$config | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $root 'models.json') -Encoding UTF8
if (!$SkipText) {
    if ($ImportText) {
        $file = 'qwen2.5-3b-instruct-q4_k_m.gguf'
        $gguf = Join-Path $root $file
        Download "https://huggingface.co/Qwen/Qwen2.5-3B-Instruct-GGUF/resolve/7dabda4d13d513e3e842b20f0d435c732f172cbe/$file" $gguf
        if ((Get-FileHash -LiteralPath $gguf).Hash -ne '626b4a6678b86442240e33df819e00132d3ba7dddfe1cdc4fbb18e0a9615c62d') {
            throw "Checksum mismatch: $gguf"
        }
        $modelfile = Join-Path $root 'Modelfile'
        Set-Content -LiteralPath $modelfile -Value "FROM ./$file" -Encoding ascii
        & ollama create $config.textModel -f $modelfile
    }
    else { & ollama pull $config.textModel }
    if ($LASTEXITCODE -ne 0) { throw 'Start Ollama and retry the language model download.' }
}
