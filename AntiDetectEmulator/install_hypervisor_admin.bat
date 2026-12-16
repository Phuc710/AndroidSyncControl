@echo off
:: Auto-elevate to Administrator to install Android Emulator Hypervisor Driver (AEHD)
net session >nul 2>&1
if %errorlevel% neq 0 (
    echo Requesting Administrator privileges to install AEHD Hypervisor Driver...
    powershell -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b
)
cd /d "%~dp0runtime\android_sdk\extras\google\Android_Emulator_Hypervisor_Driver"
call silent_install.bat
echo.
"%~dp0runtime\android_sdk\emulator\emulator.exe" -accel-check
pause

