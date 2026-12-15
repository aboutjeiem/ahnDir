@echo off
setlocal

cd /d "%~dp0"

dotnet run --project src\Explorer.App -- %*
if errorlevel 1 (
    echo.
    echo Run failed.
    pause
    exit /b 1
)

exit /b 0
