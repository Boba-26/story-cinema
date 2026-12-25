param([switch]$Verify)
$ErrorActionPreference = 'Stop'
$root = (Get-Location).Path
. ([scriptblock]::Create([IO.File]::ReadAllText((Join-Path $root 'Ollama.ps1'))))
$ollama = $null
. ([scriptblock]::Create([IO.File]::ReadAllText((Join-Path $root 'Dependencies.ps1'))))
Initialize-StoryDependencies
$bin = Join-Path $root 'Tools/PostgreSQL/bin'
$state = Join-Path $root 'State'
$cluster = Join-Path $state 'postgres'
$passFile = Join-Path $state 'pgpass.conf'
$port = if ($env:ALT_HISTORY_PORTABLE_PGPORT) { [int]$env:ALT_HISTORY_PORTABLE_PGPORT } else { 55432 }
if ($port -lt 1024 -or $port -gt 65535) { throw 'Choose a TCP port from 1024 to 65535.' }
New-Item -ItemType Directory -Force $state | Out-Null
$lock = [IO.File]::Open((Join-Path $state 'run.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
$serverRunning = $false
function Invoke-Database([string]$Database, [string[]]$Arguments) {
    $result = & "$bin/psql.exe" -X -w -qAt -v ON_ERROR_STOP=1 -d $Database @Arguments
    if ($LASTEXITCODE -ne 0) { throw 'PostgreSQL command failed.' }
    return $result
}
try {
    if (!(Test-Path -LiteralPath "$cluster/PG_VERSION")) {
        if (!(Test-Path -LiteralPath $passFile)) {
            $bytes = New-Object byte[] 32
            $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
            try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
            $password = [Convert]::ToBase64String($bytes)
            [IO.File]::WriteAllText($passFile, ('127.0.0.1:*:*:portable:' + $password + "`n"))
        }
        $passwordFile = Join-Path $state 'init-password.tmp'
        $password = ([IO.File]::ReadAllText($passFile).Trim() -split ':',5)[4]
        [IO.File]::WriteAllText($passwordFile,($password + "`n"))
        try {
            & "$bin/initdb.exe" -D $cluster -U portable --encoding=UTF8 --locale=C --auth=scram-sha-256 "--pwfile=$passwordFile" | Out-Null
            if ($LASTEXITCODE -ne 0) { throw 'PostgreSQL initialization failed.' }
        } finally { Remove-Item -LiteralPath $passwordFile -Force }
    }
    & "$bin/pg_ctl.exe" status -D $cluster | Out-Null
    if ($LASTEXITCODE -ne 0) {
        $serverLog = Join-Path $state 'postgres.log'
        $arguments = "start -D `"$cluster`" -l `"$serverLog`" -w -t 25 -o `"-h 127.0.0.1 -p $port`""
        $ctl = Start-Process -FilePath "$bin/pg_ctl.exe" -ArgumentList $arguments -WindowStyle Hidden -PassThru -RedirectStandardOutput "$state/pg-start.out" -RedirectStandardError "$state/pg-start.err"
        if (!$ctl.WaitForExit(30000)) { throw 'PostgreSQL startup failed. See State/postgres.log.' }
    }
    & "$bin/pg_ctl.exe" status -D $cluster | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'PostgreSQL startup failed. See State/postgres.log.' }
    $serverRunning = $true
    $env:PGHOST = '127.0.0.1'
    $env:PGPORT = "$port"
    $env:PGUSER = 'portable'
    $env:PGPASSFILE = $passFile
    $env:PGCONNECT_TIMEOUT = '5'
    Remove-Item Env:PGPASSWORD,Env:PGHOSTADDR,Env:PGSERVICE -ErrorAction SilentlyContinue
    $database = 'alternative_history'
    if (!(Invoke-Database postgres @('-c',"SELECT 1 FROM pg_database WHERE datname='$database'"))) {
        Invoke-Database postgres @('-c',"CREATE DATABASE $database") | Out-Null
    }
    if (!(Invoke-Database $database @('-c',"SELECT to_regclass('public.projects')"))) {
        Invoke-Database $database @('-1','-f',(Join-Path $root 'Data/projects.sql')) | Out-Null
    }
    $env:ALT_HISTORY_PSQL = "$bin/psql.exe"
    $env:ALT_HISTORY_PGHOST = $env:PGHOST
    $env:ALT_HISTORY_PGPORT = "$port"
    $env:ALT_HISTORY_PGUSER = 'portable'
    $env:ALT_HISTORY_PGDATABASE = $database
    $env:ALT_HISTORY_PGPASSFILE = $passFile
    $env:ALT_HISTORY_DATA = Join-Path $root 'Data/Projects'
    if (!$env:ALT_HISTORY_MODELS) { $env:ALT_HISTORY_MODELS = Join-Path $root 'LocalModels' }
    $env:ALT_HISTORY_FFMPEG = Join-Path $root 'Tools/ffmpeg.exe'
    $env:ALT_HISTORY_KAGGLE_CLI = Get-StoryKaggleCli
    if (!$env:KAGGLE_CONFIG_DIR) {
        $env:KAGGLE_CONFIG_DIR = Join-Path $state 'kaggle'
        New-Item -ItemType Directory -Force $env:KAGGLE_CONFIG_DIR | Out-Null
    }
    if ($Verify) {
        $count = Invoke-Database $database @('-c','SELECT count(*) FROM public.projects')
        Write-Output "Portable PostgreSQL restored $count projects."
        return
    }
    try { $ollama = Start-StoryOllama }
    catch { Write-Warning $_.Exception.Message }
    $app = Start-Process -FilePath (Join-Path $root 'App/AlternativeHistory.exe') -WorkingDirectory $root -ArgumentList "-logFile `"$state/player.log`"" -PassThru -Wait
    if ($app.ExitCode -ne 0) { throw "Unity exited with code $($app.ExitCode). See State/player.log." }
} finally {
    Stop-StoryOllama $ollama
    if ($serverRunning) { & "$bin/pg_ctl.exe" stop -D $cluster -m fast -w | Out-Null }
    $lock.Dispose()
}
