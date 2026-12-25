$ErrorActionPreference = 'Stop'
$root = (Get-Location).Path
. ([scriptblock]::Create([IO.File]::ReadAllText((Join-Path $root 'Ollama.ps1'))))

Write-Host 'Первый запуск «Альтернативной истории»'
Write-Host '1. Настроить генерацию новых проектов и облачных кадров'
Write-Host '2. Настроить генерацию текста и отложить Kaggle'
Write-Host '3. Открыть библиотеку проектов'
$mode = Read-Host 'Выберите 1, 2 или 3'
if ($mode -notin '1','2','3') { throw 'Запустите мастер повторно и выберите 1, 2 или 3.' }

Write-Host '[1/3] Проверяем программу и подготавливаем зависимости.'
. ([scriptblock]::Create([IO.File]::ReadAllText((Join-Path $root 'Dependencies.ps1'))))
Initialize-StoryDependencies -Generation:($mode -ne '3')
foreach ($file in 'App/AlternativeHistory.exe','Tools/PostgreSQL/bin/psql.exe') {
    if (!(Test-Path -LiteralPath (Join-Path $root $file))) { throw "Распакуйте архив целиком. Отсутствует $file." }
}
& ([scriptblock]::Create([IO.File]::ReadAllText((Join-Path $root 'Run.ps1')))) -Verify

if ($mode -ne '3') {
    Write-Host '[2/3] Настраиваем Ollama и загружаем Qwen для генерации текста.'
    $model = 'qwen3:4b-instruct-2507-q4_K_M'
    $ollama = $null
    try {
        $ollama = Start-StoryOllama -Install
        $running = Get-StoryOllamaTags
        if ($running.models.name -contains $model) {
            Write-Host "Модель $model уже готова."
        } else {
            Write-Host 'Скачиваем модель. Следите за прогрессом в этой консоли.'
            $previousHost = $env:OLLAMA_HOST
            try {
                $env:OLLAMA_HOST = '127.0.0.1:11434'
                & $ollama.Cli pull $model
                $pullResult = $LASTEXITCODE
            } finally { $env:OLLAMA_HOST = $previousHost }
            if ($pullResult -ne 0) { throw 'Загрузка модели прервана. Запустите мастер повторно, чтобы продолжить.' }
            $running = Get-StoryOllamaTags
            if ($running.models.name -notcontains $model) { throw 'Ollama не подтвердил наличие модели. Проверьте соединение и повторите настройку.' }
        }
    } finally { Stop-StoryOllama $ollama }
}

if ($mode -eq '1') {
    Write-Host '[3/3] Настраиваем Kaggle для облачных кадров.'
    try {
        & ([scriptblock]::Create([IO.File]::ReadAllText((Join-Path $root 'Setup-Kaggle.ps1'))))
    } catch {
        Write-Warning $_.Exception.Message
        Write-Host 'Настройку Kaggle можно продолжить отдельно через Setup-Kaggle.cmd.'
    }
} elseif ($mode -eq '2') {
    Write-Host '[3/3] Настройку Kaggle можно выполнить позже через Setup-Kaggle.cmd.'
}

New-Item -ItemType File -Force (Join-Path $root 'State/first-run.done') | Out-Null
Write-Host 'При открытии программы PostgreSQL и установленный Ollama запускаются автоматически.'
if ((Read-Host 'Нажмите Enter, чтобы открыть программу, или введите 0, чтобы выйти') -ne '0') {
    & ([scriptblock]::Create([IO.File]::ReadAllText((Join-Path $root 'Run.ps1'))))
}
