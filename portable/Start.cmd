@echo off
setlocal
cd /d "%~dp0"
chcp 65001 >nul
if not exist "State\first-run.done" (
  call "%~dp0Setup.cmd"
  exit /b
)
powershell.exe -NoProfile -Command "& ([scriptblock]::Create([IO.File]::ReadAllText((Join-Path (Get-Location) 'Run.ps1'))))"
if errorlevel 1 pause
