$ErrorActionPreference = 'Stop'
$root = (Get-Location).Path
. ([scriptblock]::Create([IO.File]::ReadAllText((Join-Path $root 'Dependencies.ps1'))))
$cli = Get-StoryKaggleCli
if (!(Test-Path -LiteralPath $cli)) {
    Initialize-StoryDependencies -Generation
    $cli = Get-StoryKaggleCli
}
if (!$env:KAGGLE_CONFIG_DIR) {
    $env:KAGGLE_CONFIG_DIR = Join-Path $root 'State/kaggle'
    New-Item -ItemType Directory -Force $env:KAGGLE_CONFIG_DIR | Out-Null
}
$slug = 'alternative-history-flux3-runtime-v1'
Write-Host 'Kaggle 1/3. Проверяем вход в аккаунт.'

function Read-KaggleOwner {
    $ErrorActionPreference = 'Continue'
    $view = & $cli config view 2>$null | Out-String
    if ($LASTEXITCODE -ne 0) { return }
    $match = [regex]::Match($view, '(?im)^\s*-\s*username\s*:\s*([a-z0-9][a-z0-9_-]*)\s*$')
    if ($match.Success) { return $match.Groups[1].Value }
}

$owner = Read-KaggleOwner
if (!$owner) {
    Write-Host "В браузере войдите в свой аккаунт Kaggle и подтвердите доступ для CLI."
    & $cli auth login
    if ($LASTEXITCODE -ne 0) { throw 'Вход в Kaggle не завершён. Откройте настройку ещё раз и завершите вход в браузере.' }
    $owner = Read-KaggleOwner
    if (!$owner) { throw 'Kaggle не вернул имя аккаунта. Завершите вход и повторите настройку.' }
}
$notebook = "$owner/$slug"
$url = "https://www.kaggle.com/code/$notebook"
Write-Host 'Kaggle 2/3. Проверяем состояние приватного ноутбука.'
$status = & {
    $ErrorActionPreference = 'Continue'
    $output = & $cli kernels status $notebook 2>&1 | Out-String
    @{ Text = $output; ExitCode = $LASTEXITCODE }
}
$statusText = $status.Text
$statusCode = $status.ExitCode
if ($statusCode -eq 0) {
    if ($statusText -match '(?i)has status "(?:[^"]*\.)?(complete|completed)"') {
        Write-Host 'Kaggle 3/3. Модель готова. В приложении выберите «В облаке · Kaggle».'
        return
    }
    if ($statusText -match '(?i)has status "(?:[^"]*\.)?(queued|running|new_script)"') {
        Write-Host "Kaggle готовит модель. Следите за запуском по ссылке $url. Запустите Setup-Kaggle.cmd повторно, чтобы проверить готовность."
        return
    }
    Write-Host "Ноутбук уже существует. Проверьте журнал по ссылке $url."
    if ((Read-Host 'Чтобы перезапустить существующий ноутбук и использовать квоту GPU, введите YES') -cne 'YES') { return }
} elseif ($statusText -notmatch '(?i)\b404\b|\bnot found\b|\b403\b|Permission .kernels\.get. was denied') {
    throw 'Kaggle не вернул статус ноутбука. Проверьте соединение и вход в аккаунт.'
}
$job = Join-Path $root 'State/kaggle-bootstrap'
New-Item -ItemType Directory -Force $job | Out-Null
Copy-Item -LiteralPath (Join-Path $root 'Tools/Kaggle/Bootstrap.py') -Destination "$job/render.py" -Force
$metadata = @{
    id = $notebook; title = 'Alternative History FLUX.3 Runtime V1'; code_file = 'render.py'
    kernel_type = 'script'; language = 'python'; is_private = $true; enable_internet = $true; enable_gpu = $true
}
[IO.File]::WriteAllText("$job/kernel-metadata.json", ($metadata | ConvertTo-Json), (New-Object Text.UTF8Encoding($false)))
Write-Host 'Kaggle 3/3. Отправляем приватное задание на подготовку модели. Задание использует квоту GPU.'
& $cli kernels push -p $job --timeout 5400 --accelerator NvidiaTeslaT4
if ($LASTEXITCODE -ne 0) {
    throw 'Kaggle не запустил задание. Проверьте подтверждение телефона, доступ к GPU и квоту в https://www.kaggle.com/settings. Затем запустите Setup-Kaggle.cmd ещё раз.'
}
Write-Host "Задание отправлено. Откройте $url, чтобы следить за подготовкой. Когда ноутбук закончит, выберите «В облаке · Kaggle» в приложении."
