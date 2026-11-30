@echo off
setlocal
if not exist "%~dp0HakimiSetup.exe" goto developer
if /i "%~1"=="-SourceDir" goto developer
if /i "%~1"=="-ReleaseArchive" goto developer
if /i "%~1"=="-ExpectedSha256" goto developer
start "" /wait "%~dp0HakimiSetup.exe" %*
exit /b
:developer
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -STA -File "%~dp0Install.ps1" %*
if not errorlevel 1 exit /b 0
echo From a source checkout, a developer build needs Windows PowerShell. For native setup on an unmodified Windows client, use the prebuilt release ZIP.
pause
exit /b 1
