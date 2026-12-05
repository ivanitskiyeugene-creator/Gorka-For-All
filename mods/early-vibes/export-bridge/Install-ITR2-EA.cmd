@echo off
setlocal
powershell.exe -NoLogo -NoProfile -ExecutionPolicy RemoteSigned -File "%~dp0Install-ITR2-EA.ps1"
if errorlevel 1 (
  echo EA bridge setup did not finish. The current ITR2 bridge was not changed.
  pause
  exit /b 1
)
pause
