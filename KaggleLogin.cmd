@echo off
cd /d "%~dp0"
setlocal
set "KAGGLE_CLI=%ALT_HISTORY_KAGGLE_CLI%"
if not defined KAGGLE_CLI if exist "Tools\KaggleCurrent\Scripts\kaggle.exe" set "KAGGLE_CLI=%CD%\Tools\KaggleCurrent\Scripts\kaggle.exe"
if not defined KAGGLE_CLI set "KAGGLE_CLI=kaggle.exe"
"%KAGGLE_CLI%" auth login
if errorlevel 1 (
  pause
  exit /b 1
)
"%KAGGLE_CLI%" quota
pause
