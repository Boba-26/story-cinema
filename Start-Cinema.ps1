[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$player = Join-Path $PSScriptRoot 'Build/Release/StoryCinema.exe'
if (!(Test-Path -LiteralPath $player)) { throw 'Build/Release/StoryCinema.exe was not found. Build the project in Unity first.' }
if (!(Get-Command ollama -ErrorAction SilentlyContinue)) { throw 'Install Ollama for Windows and try again.' }

function Test-Ollama {
    try {
        Invoke-RestMethod -Uri 'http://127.0.0.1:11434/api/version' -TimeoutSec 2 | Out-Null
        return $true
    }
    catch { return $false }
}

if (!(Test-Ollama)) {
    $env:OLLAMA_HOST = '127.0.0.1:11434'
    $env:OLLAMA_NO_CLOUD = '1'
    Start-Process -FilePath (Get-Command ollama).Source -ArgumentList 'serve' -WindowStyle Hidden
    $deadline = (Get-Date).AddSeconds(20)
    while (!(Test-Ollama)) {
        if ((Get-Date) -ge $deadline) { throw 'Ollama did not start on localhost:11434.' }
        Start-Sleep -Milliseconds 500
    }
}
Start-Process -FilePath $player -WorkingDirectory (Split-Path -Parent $player)
