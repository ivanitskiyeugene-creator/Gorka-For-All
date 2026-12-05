@echo off
setlocal
powershell.exe -NoLogo -NoProfile -ExecutionPolicy RemoteSigned -File "%~dp0Install-ITR1.ps1"
if errorlevel 1 (
  echo ITR1 setup did not finish. Read the error above. The ITR2 bridge was not changed.
  pause
  exit /b 1
)
pause
