param([string]$BuildDirectory,[Parameter(Mandatory=$true)][string]$Destination)
$ErrorActionPreference='Stop'
$root=Split-Path -Parent $PSScriptRoot
if(!$BuildDirectory){$BuildDirectory=Join-Path $root 'Build/AlternativeHistoryCinema'}
$build=(Resolve-Path -LiteralPath $BuildDirectory).Path
foreach($item in 'AlternativeHistory.exe','UnityPlayer.dll','AlternativeHistory_Data','MonoBleedingEdge'){
    if(!(Test-Path -LiteralPath (Join-Path $build $item))){throw "Missing Unity build file: $item"}
}
$dest=[IO.Path]::GetFullPath($Destination)
if(Test-Path -LiteralPath $dest){throw 'Use a new package directory.'}
New-Item -ItemType Directory -Force $dest,(Join-Path $dest 'App') | Out-Null
foreach($item in 'AlternativeHistory.exe','UnityPlayer.dll','UnityCrashHandler64.exe','AlternativeHistory_Data','MonoBleedingEdge'){
    $from=Join-Path $build $item
    if(Test-Path -LiteralPath $from){Copy-Item -LiteralPath $from -Destination (Join-Path $dest 'App') -Recurse}
}
foreach($entry in 'Start.cmd','Setup.cmd','Setup.ps1','Run.ps1','Setup-Kaggle.cmd','Setup-Kaggle.ps1','Ollama.ps1','Dependencies.ps1','requirements-windows.txt','Tools','Data'){
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $entry) -Destination $dest -Recurse
}
foreach($doc in 'installation.md','usage.md','architecture.md','development.md'){
    Copy-Item -LiteralPath (Join-Path $root "docs/$doc") -Destination $dest
}
Copy-Item -LiteralPath (Join-Path $root 'docs/installation.md') -Destination (Join-Path $dest 'READ-ME.md')
Write-Host "Clean Windows package created at $dest"
