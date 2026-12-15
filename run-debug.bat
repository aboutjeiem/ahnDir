@echo off
setlocal

cd /d "%~dp0"

set "EXE=%CD%\src\Explorer.App\bin\Debug\net10.0-windows\ahnDir.exe"

if not exist "%EXE%" (
    echo [INFO] Debug executable not found. Building first...
    dotnet build src\Explorer.App
    if errorlevel 1 (
        echo.
        echo Build failed.
        pause
        exit /b 1
    )
)

start "" "%EXE%" %*
exit /b 0
