@echo off
setlocal
powershell.exe -NoLogo -NoProfile -ExecutionPolicy RemoteSigned -File "%~dp0Refresh-Bridge-905.ps1"
if errorlevel 1 (
  echo Bridge refresh did not finish. Read the error above; no request is retried automatically.
  pause
  exit /b 1
)
pause
