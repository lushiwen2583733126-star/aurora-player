@echo off
cd /d "%~dp0"
where pythonw.exe >nul 2>nul
if errorlevel 1 (
  echo Python with Tk is required. Please install Python or use your existing Python runtime.
  pause
  exit /b 1
)
start "" pythonw.exe "%~dp0aurora.py" %*
