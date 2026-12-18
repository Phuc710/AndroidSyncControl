@echo off
chcp 65001 >nul
title ROOT_Shopee — 1-Click Chiếm Quyền + Bypass Shopee
color 0A

echo.
echo ==================================================================
echo   ⚡ ROOT_Shopee — 1-CLICK FULL AUTO
echo   BƯỚC 1: Chiếm quyền USB/ADB (AOAv2 libusb)
echo   BƯỚC 2: Bypass Shopee Risk Engine (M02/D02/L01)
echo ==================================================================
echo.

cd /d "%~dp0"
set PYTHON=python
set TOOLS_DIR=%~dp0tools

echo [*] Kiểm tra Python...
%PYTHON% --version >nul 2>&1
if errorlevel 1 (
    echo [-] Không tìm thấy Python! Cài Python 3.10+ và thêm vào PATH.
    pause
    exit /b 1
)

echo [*] Bước 1: Chiếm quyền thiết bị (AOAv2 Zero-Click)...
%PYTHON% "%TOOLS_DIR%\auto_auth_engine.py"

echo.
echo [*] Kiểm tra trạng thái thiết bị sau khi chiếm quyền...
set ADB="%TOOLS_DIR%\android\adb\adb.exe"
%ADB% devices

echo.
echo [*] Bước 2: Chạy Shopee Bypass Pipeline...
%PYTHON% "%TOOLS_DIR%\bypass_shopee.py"

echo.
echo ==================================================================
echo   ✅ Hoàn tất! Shopee đã được làm mới như máy mới.
echo ==================================================================
echo.
pause
