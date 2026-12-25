function Get-StoryOllamaTags {
    try { return Invoke-RestMethod -Uri 'http://127.0.0.1:11434/api/tags' -TimeoutSec 2 }
    catch { return $null }
}

function Get-StoryOllamaCli {
    $bundled = Join-Path (Get-Location).Path 'State/Ollama/ollama.exe'
    if (Test-Path -LiteralPath $bundled) { return $bundled }
    $installed = Join-Path $env:LOCALAPPDATA 'Programs/Ollama/ollama.exe'
    if (Test-Path -LiteralPath $installed) { return $installed }
    $command = Get-Command ollama.exe -ErrorAction SilentlyContinue
    if ($command) { return $command.Source }
}

function Install-StoryOllama {
    $state = Join-Path (Get-Location).Path 'State'
    New-Item -ItemType Directory -Force $state | Out-Null
    $archive = Join-Path $state 'ollama-windows-amd64.zip'
    $stage = Join-Path $state ('ollama-install-' + [Guid]::NewGuid().ToString('N'))
    $destination = Join-Path $state 'Ollama'
    $uri = 'https://github.com/ollama/ollama/releases/latest/download/ollama-windows-amd64.zip'
    Write-Host 'Скачиваем официальный Ollama для Windows x64.'
    & curl.exe -fL --retry 3 --connect-timeout 20 --progress-bar -o $archive $uri
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось скачать Ollama. Проверьте интернет и запустите мастер повторно.' }
    Expand-Archive -LiteralPath $archive -DestinationPath $stage
    if (!(Test-Path -LiteralPath (Join-Path $stage 'ollama.exe'))) { throw 'В архиве отсутствует ollama.exe.' }
    Move-Item -LiteralPath $stage -Destination $destination
    Remove-Item -LiteralPath $archive
}

function Start-StoryOllama {
    param([switch]$Install)
    $state = Join-Path (Get-Location).Path 'State'
    $cli = Get-StoryOllamaCli
    if (!$cli -and $Install) {
        Install-StoryOllama
        $cli = Get-StoryOllamaCli
    }
    if (!$cli) { return $null }
    if (Get-StoryOllamaTags) { return @{ Cli = $cli; Process = $null } }

    New-Item -ItemType Directory -Force $state | Out-Null
    $oldHost = $env:OLLAMA_HOST
    $oldModels = $env:OLLAMA_MODELS
    try {
        $env:OLLAMA_HOST = '127.0.0.1:11434'
        if ($cli -eq (Join-Path $state 'Ollama/ollama.exe')) {
            $env:OLLAMA_MODELS = Join-Path $state 'ollama-models'
        }
        $process = Start-Process -FilePath $cli -ArgumentList 'serve' -WindowStyle Hidden -PassThru -RedirectStandardOutput "$state/ollama.out" -RedirectStandardError "$state/ollama.err"
    } finally {
        $env:OLLAMA_HOST = $oldHost
        $env:OLLAMA_MODELS = $oldModels
    }
    for ($i=0; $i -lt 30; $i++) {
        if (Get-StoryOllamaTags) { return @{ Cli = $cli; Process = $process } }
        if ($process.HasExited) { break }
        Start-Sleep -Seconds 1
    }
    Stop-StoryOllama @{ Process = $process }
    throw 'Ollama не запустился. Подробности в State/ollama.err.'
}

function Stop-StoryOllama($Ollama) {
    if ($Ollama -and $Ollama.Process -and !$Ollama.Process.HasExited) {
        Stop-Process -Id $Ollama.Process.Id -ErrorAction SilentlyContinue
    }
}
