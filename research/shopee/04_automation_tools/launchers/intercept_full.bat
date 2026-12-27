@echo off
chcp 65001 >nul
title 🔥 ENI Full Shopee MINT Intercept Session
color 0A

echo.
echo ═══════════════════════════════════════════════════════════
echo   ENI's Shopee MINT Full Intercept  - Gadget + mitmproxy  
echo ═══════════════════════════════════════════════════════════
echo.

:: ── Auto detect Python ────────────────────────────────────────
set PYTHON=python
where python >nul 2>&1 || (echo [ERROR] Python not found && pause && exit /b 1)

:: ── Auto detect PC IP ─────────────────────────────────────────
for /f "tokens=*" %%i in ('python -c "import socket; s=socket.socket(); s.connect(('8.8.8.8',80)); print(s.getsockname()[0]); s.close()"') do set PC_IP=%%i
echo [INFO] PC IP: %PC_IP%

:: ── Set device proxy ──────────────────────────────────────────
echo [1/4] Setting device WiFi proxy to %PC_IP%:8888...
tools\android\adb\adb.exe -s R9HR6046KPB shell settings put global http_proxy %PC_IP%:8888
tools\android\adb\adb.exe -s R9HR6046KPB shell settings put global https_proxy %PC_IP%:8888

:: ── Port forward ──────────────────────────────────────────────
echo [2/4] Forwarding Frida gadget port 27042...
tools\android\adb\adb.exe -s R9HR6046KPB forward tcp:27042 tcp:27042

:: ── Launch mitmproxy in new window ────────────────────────────
echo [3/4] Starting mitmproxy (port 8888)...
start "mitmproxy - Shopee MINT Capture" cmd /k "title mitmproxy MINT && mitmdump -s tools\shopee_intercept.py --listen-port 8888 --ssl-insecure --set block_global=false"

timeout /t 2 >nul

:: ── Launch Frida hook in new window ───────────────────────────
echo [4/4] Starting Frida gadget interceptor (120s session)...
start "frida - Shopee Hook" cmd /k "title Frida Gadget Hook && python tools\frida_attach_and_hook.py 120"

echo.
echo ✅ All components launched!
echo.
echo 📱 USE SHOPEE ON YOUR PHONE NOW:
echo    - Browse products
echo    - Search items  
echo    - Open cart
echo    - Go to account page
echo    (Trigger as many requests as possible in 120 seconds!)
echo.
echo 📊 After session, run: python tools\analyze_shopee_traffic.py
echo.
echo [Press any key when done to clear device proxy]
pause >nul

:: ── Clear proxy ───────────────────────────────────────────────
echo [CLEANUP] Clearing device proxy...
tools\android\adb\adb.exe -s R9HR6046KPB shell settings put global http_proxy :0
tools\android\adb\adb.exe -s R9HR6046KPB shell settings put global https_proxy :0
echo [CLEANUP] Proxy cleared.
echo.
echo 📊 Analyzing captured data...
python tools\analyze_shopee_traffic.py
echo.
pause

