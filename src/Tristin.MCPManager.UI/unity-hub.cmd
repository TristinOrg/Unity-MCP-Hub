@echo off
if "%~1"=="" (
    "%~dp0UnityMCPHub.exe" --help
    exit /b 0
)
"%~dp0UnityMCPHub.exe" %*
exit /b %errorlevel%
