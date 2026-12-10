@echo off
cd /d "%~dp0"
if not defined ALT_HISTORY_DATA set "ALT_HISTORY_DATA=%CD%\Data\Projects"
if exist "Build\AlternativeHistoryCinema\AlternativeHistory.exe" (
  if not exist "Logs" mkdir "Logs"
  start "" "Build\AlternativeHistoryCinema\AlternativeHistory.exe" -logFile "%CD%\Logs\player-cinema.log"
  exit /b
)
echo Add this project folder to Unity Hub and open it with Unity 2021.3.35f1.
pause
