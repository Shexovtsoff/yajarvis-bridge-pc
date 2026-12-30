@echo off
setlocal
cd /d "%~dp0"
where pythonw >nul 2>&1
if %errorlevel%==0 (
    start "" pythonw main.py %*
    exit /b 0
)
where python >nul 2>&1
if %errorlevel%==0 (
    python main.py %*
    if errorlevel 1 pause
    exit /b %errorlevel%
)
echo Python не найден в PATH.
pause
exit /b 1
