param([string]$AdminUser = 'postgres')

$ErrorActionPreference = 'Stop'
$client = Get-Command psql -ErrorAction SilentlyContinue
if ($client) {
    $psql = $client.Source
} else {
    $psql = Join-Path $env:ProgramFiles 'PostgreSQL\17\bin\psql.exe'
}
if (!(Test-Path -LiteralPath $psql)) { throw 'PostgreSQL client (psql) is required.' }

$role = 'alternative_history_app'
$database = 'alternative_history'
$directory = Join-Path $env:LOCALAPPDATA 'AlternativeHistory'
$passFile = Join-Path $directory 'pgpass.conf'

function Invoke-AdminSql([string]$Sql) {
    $result = $Sql | & $psql -X -w -qAt -v ON_ERROR_STOP=1 -h 127.0.0.1 -p 5432 -U $AdminUser -d postgres 2>$null
    if ($LASTEXITCODE -ne 0) { throw 'PostgreSQL setup failed. Check administrator access and server availability.' }
    return $result
}

$existingRole = Invoke-AdminSql "SELECT 1 FROM pg_roles WHERE rolname = '$role';"
$databaseOwner = Invoke-AdminSql "SELECT pg_get_userbyid(datdba) FROM pg_database WHERE datname = '$database';"
if ($databaseOwner -and $databaseOwner -ne $role) { throw 'The target database already exists with another owner.' }
if ($existingRole -and !(Test-Path -LiteralPath $passFile)) { throw 'The application role exists. Configure its password file before retrying.' }
if (!$existingRole) {
    if (Test-Path -LiteralPath $passFile) { throw 'A local password file already exists. Review it before retrying.' }
    New-Item -ItemType Directory -Force $directory | Out-Null
    $bytes = New-Object byte[] 32
    $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
    $password = [Convert]::ToBase64String($bytes)
    $pending = Join-Path $directory 'pgpass.pending'
    if (Test-Path -LiteralPath $pending) { throw 'A pending password file exists from an interrupted setup.' }
    [IO.File]::WriteAllText($pending, ('127.0.0.1:5432:{0}:{1}:{2}' -f $database,$role,$password) + [Environment]::NewLine)
    Invoke-AdminSql "SET password_encryption = 'scram-sha-256'; CREATE ROLE $role LOGIN PASSWORD '$password';" | Out-Null
    Move-Item -LiteralPath $pending -Destination $passFile
}
if (!$databaseOwner) {
    Invoke-AdminSql "CREATE DATABASE $database OWNER $role;" | Out-Null
}
Invoke-AdminSql "REVOKE CONNECT ON DATABASE $database FROM PUBLIC;" | Out-Null
Write-Output 'PostgreSQL is configured for Alternative History.'
