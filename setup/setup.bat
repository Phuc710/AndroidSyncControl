@echo off
setlocal
cd /d "%~dp0"

where python >nul 2>&1
if %ERRORLEVEL% NEQ 0 (
    where py >nul 2>&1
    if %ERRORLEVEL% NEQ 0 (
        echo [X] Python 3.8+ chua duoc cai dat. Vui long cai Python tai https://www.python.org/downloads/
        pause
        exit /b 1
    )
    set "PY_CMD=py"
) else (
    set "PY_CMD=python"
)

if "%~1"=="" (
    %PY_CMD% "%~dp0setup_emulator.py" --auto
) else (
    %PY_CMD% "%~dp0setup_emulator.py" %*
)
pause

