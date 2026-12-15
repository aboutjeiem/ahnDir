@echo off
setlocal

cd /d "%~dp0"

tasklist /FI "IMAGENAME eq ahnDir.exe" 2>NUL | find /I "ahnDir.exe" >NUL
if %ERRORLEVEL%==0 (
    echo [ERROR] ahnDir.exe is currently running. Close it before publishing.
    goto :fail
)

echo [1/3] Cleaning previous publish folders...
if exist "publish\ahnDir-framework" rmdir /S /Q "publish\ahnDir-framework"
if exist "publish\ahnDir-standalone" rmdir /S /Q "publish\ahnDir-standalone"

echo [2/3] Publishing framework-dependent build...
dotnet publish src\Explorer.App -c Release -p:DebugType=none -o publish\ahnDir-framework
if errorlevel 1 goto :fail

echo [3/3] Publishing standalone single-file build...
dotnet publish src\Explorer.App -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -o publish\ahnDir-standalone
if errorlevel 1 goto :fail

echo.
echo Publish succeeded:
echo   - %CD%\publish\ahnDir-framework\ahnDir.exe
echo   - %CD%\publish\ahnDir-standalone\ahnDir.exe
echo.
if /I not "%~1"=="--nopause" pause
exit /b 0

:fail
echo.
echo Publish failed.
if /I not "%~1"=="--nopause" pause
exit /b 1
