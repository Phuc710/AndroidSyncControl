@echo off
setlocal EnableExtensions EnableDelayedExpansion

echo ========================================================
echo   ANDROIDSYNCCONTROL - AUTO BUILD ^& RUN (ZERO STALE)
echo ========================================================

:: 1. Kill old instances and zombie scrcpy streams (KR-02)
taskkill /f /im AndroidSyncControl.exe >nul 2>&1
taskkill /f /im scrcpy.exe >nul 2>&1

:: 2. Resolve .NET 8 SDK (check system PATH first, then local portable SDK)
set "LOCAL_DOTNET_DIR=%LOCALAPPDATA%\Microsoft\dotnet"
set "DOTNET_EXE="

where dotnet >nul 2>&1
if %errorlevel%==0 (
    for /f "tokens=1" %%v in ('dotnet --list-sdks 2^>nul ^| findstr /b "8."') do (
        set "DOTNET_EXE=dotnet"
    )
)

if not defined DOTNET_EXE (
    if exist "%LOCAL_DOTNET_DIR%\dotnet.exe" (
        "%LOCAL_DOTNET_DIR%\dotnet.exe" --list-sdks 2>nul | findstr /b "8." >nul 2>&1
        if !errorlevel!==0 (
            set "DOTNET_EXE=%LOCAL_DOTNET_DIR%\dotnet.exe"
        )
    )
)

:: 3. Auto-bootstrap portable .NET 8 SDK (1-time, no admin UAC required)
if not defined DOTNET_EXE (
    echo [*] Chua co .NET 8 SDK. Dang tu dong tai va cai ban portable vao:
    echo     %LOCAL_DOTNET_DIR%
    powershell -NoProfile -ExecutionPolicy Bypass -Command ^
        "$ErrorActionPreference='Stop'; $dir='%LOCAL_DOTNET_DIR%'; New-Item -ItemType Directory -Force -Path $dir | Out-Null; $script=Join-Path $env:TEMP 'dotnet-install.ps1'; Invoke-WebRequest -UseBasicParsing -Uri 'https://dot.net/v1/dotnet-install.ps1' -OutFile $script; & $script -Channel 8.0 -InstallDir $dir"
    if %errorlevel% neq 0 (
        echo [X] Khong the tu dong cai .NET 8 SDK. Kiem tra lai ket noi mang!
        pause
        exit /b 1
    )
    set "DOTNET_EXE=%LOCAL_DOTNET_DIR%\dotnet.exe"
)

echo [*] Using SDK: !DOTNET_EXE!

:: 4. Incremental build latest code (NEVER silently run stale binary on compile error)
echo [*] Building latest code changes (Release x64)...
"!DOTNET_EXE!" build "%~dp0src\AndroidSyncControl\AndroidSyncControl.csproj" -c Release -p:Platform=x64 --nologo -v minimal
if %errorlevel% neq 0 (
    echo.
    echo [X] BUILD FAILED! Sua loi compile o tren roi chay lai run.bat.
    pause
    exit /b 1
)

:: 5. Sync to Program Files if installed there (prevent stale shortcut binary)
set "APP_DIR=%~dp0src\AndroidSyncControl\bin\x64\Release\net8.0-windows\win-x64"
set "PROG_DIR=C:\Program Files\AndroidSyncControl"
if exist "%PROG_DIR%" (
    xcopy /y /q "%APP_DIR%\AndroidSyncControl.*" "%PROG_DIR%\" >nul 2>&1
)

:: 6. Launch freshly compiled x64 Release binary
if exist "%APP_DIR%\AndroidSyncControl.exe" (
    echo [+] Launching freshly compiled AndroidSyncControl...
    start "" /D "%APP_DIR%" "%APP_DIR%\AndroidSyncControl.exe"
) else (
    echo [X] Khong tim thay file sau build: "%APP_DIR%\AndroidSyncControl.exe"
    pause
    exit /b 1
)

endlocal
exit /b 0
