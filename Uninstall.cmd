@echo off
setlocal
set "uninstaller=%~dp0Uninstall.ps1"
cd /d "%TEMP%"
(
    "%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -STA -File "%uninstaller%"
    if not errorlevel 1 exit /b 0
    pause
    exit /b 1
)
