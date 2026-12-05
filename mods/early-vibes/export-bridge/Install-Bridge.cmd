@echo off
setlocal
powershell.exe -NoLogo -NoProfile -ExecutionPolicy RemoteSigned -File "%~dp0Install-Bridge.ps1"
if errorlevel 1 (
  echo Setup did not finish. Read the error above.
  pause
  exit /b 1
)
pause
