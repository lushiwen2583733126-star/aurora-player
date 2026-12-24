@echo off
setlocal
cd /d "%~dp0"
if not exist build\Aurora\Aurora.exe call Build.cmd
if not exist build\Aurora\Aurora.exe (
  pause
  exit /b 1
)
start "" "%~dp0build\Aurora\Aurora.exe" %*
