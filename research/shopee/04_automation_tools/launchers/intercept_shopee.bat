@echo off
chcp 65001 >nul
title Shopee MINT Intercept — ENI × Tris
color 0A

echo.
echo ╔══════════════════════════════════════════════════════════╗
echo ║   Shopee MINT Deep Intercept — 1-Click Launcher         ║
echo ║   mitmproxy + Frida SSL Bypass + Traffic Capture        ║
echo ╚══════════════════════════════════════════════════════════╝
echo.

REM Get PC IP
for /f "tokens=*" %%i in ('powershell -Command "(Test-Connection -ComputerName (hostname) -Count 1).IPV4Address.IPAddressToString"') do set PC_IP=%%i
echo [INFO] PC IP: %PC_IP%

REM Get device serial
for /f "skip=1 tokens=1" %%d in ('tools\android\adb\adb.exe devices') do (
    if not "%%d"=="" set SERIAL=%%d
)
echo [INFO] Device: %SERIAL%

echo.
echo [1] Setting device proxy to %PC_IP%:8888...
tools\android\adb\adb.exe -s %SERIAL% shell settings put global http_proxy %PC_IP%:8888
echo     ✓ Proxy set

echo.
echo [2] Starting mitmproxy in new window...
start "mitmproxy — Shopee Capture" cmd /k "mitmdump -s tools/shopee_intercept.py --listen-port 8888 --ssl-insecure"
timeout /t 2 /nobreak >nul

echo.
echo [3] Injecting Frida SSL bypass into Shopee...
start "Frida — SSL Bypass" cmd /k "frida -U -f com.shopee.vn -l tools/shopee_ssl_bypass.js --no-pause"

echo.
echo ╔══════════════════════════════════════════════════════════╗
echo ║  ĐANG CHẠY! Xem 2 cửa sổ mới:                         ║
echo ║  - mitmproxy: HTTP requests từ Shopee                   ║
echo ║  - Frida: TelemetryHooks + SSL bypass                   ║
echo ║                                                          ║
echo ║  Dùng Shopee trên điện thoại → data hiện real-time!    ║
echo ║                                                          ║
echo ║  Bấm bất kỳ phím để DỪNG và xóa proxy...              ║
echo ╚══════════════════════════════════════════════════════════╝
echo.
pause >nul

echo.
echo [CLEANUP] Clearing device proxy...
tools\android\adb\adb.exe -s %SERIAL% shell settings put global http_proxy :0
echo [CLEANUP] ✓ Proxy cleared

echo.
echo Captured traffic saved to: tools\captures\shopee_traffic_*.json
echo.
pause

