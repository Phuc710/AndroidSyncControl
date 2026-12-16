<#
.SYNOPSIS
    Auto-connect to an authorized Android device (ideal for broken-screen phones)
    and launch scrcpy using the canonical ROOT_Shopee toolchain (KR-01).
#>
param(
    [switch]$Otg,
    [switch]$TurnScreenOff,
    [int]$TimeoutSeconds = 60
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$AdbPath = Join-Path $RepoRoot "tools\android\adb\adb.exe"
$ScrcpyPath = Join-Path $RepoRoot "tools\android\scrcpy\scrcpy.exe"

if (-not (Test-Path $AdbPath)) {
    Write-Error "Khong tim thay adb.exe tai: $AdbPath"
    exit 1
}
if (-not (Test-Path $ScrcpyPath)) {
    Write-Error "Khong tim thay scrcpy.exe tai: $ScrcpyPath"
    exit 1
}

# KR-01: Force scrcpy to use the canonical ADB binary
$env:ADB = $AdbPath

# KR-02: Clean up any stale scrcpy processes
Get-Process scrcpy -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue

if ($Otg) {
    Write-Host "[*] Che do OTG HID (khong can USB Debugging) - dang thu ket noi..." -ForegroundColor Cyan
    & $ScrcpyPath --otg
    exit $LASTEXITCODE
}

Write-Host "[*] Dang khoi dong ADB daemon chuan..." -ForegroundColor Cyan
& $AdbPath start-server | Out-Null

Write-Host "[*] Dang cho dien thoai ket noi (toi da ${TimeoutSeconds}s)... Hay cam cap data vao PC." -ForegroundColor Yellow
$deadline = (Get-Date).AddSeconds($TimeoutSeconds)
$targetSerial = $null

while ((Get-Date) -lt $deadline) {
    $lines = & $AdbPath devices | Select-Object -Skip 1 | Where-Object { $_.Trim() -ne "" }
    foreach ($line in $lines) {
        $parts = $line -split "\s+"
        if ($parts.Count -ge 2) {
            $serial = $parts[0]
            $state = $parts[1]
            if ($state -eq "device") {
                $targetSerial = $serial
                break
            }
            elseif ($state -eq "unauthorized") {
                Write-Host "[!] Phat hien may $serial nhung dang 'unauthorized' (chua bam Cho phep tren man hinh)." -ForegroundColor Red
            }
            elseif ($state -eq "offline") {
                Write-Host "[!] May $serial dang 'offline', thu reconnect..." -ForegroundColor DarkYellow
                & $AdbPath reconnect offline | Out-Null
            }
        }
    }
    if ($targetSerial) { break }
    Start-Sleep -Milliseconds 1000
}

if (-not $targetSerial) {
    Write-Host "[X] Het thoi gian cho ma chua thay dien thoai nao o trang thai 'device'." -ForegroundColor Red
    Write-Host "    -> Kiem tra lai day cap (phai la cap truyen data), cong USB, hoac thu chay voi co -Otg neu chi hu cam ung." -ForegroundColor Gray
    exit 1
}

Write-Host "[+] Da ket noi thanh cong voi may: $targetSerial" -ForegroundColor Green
$scrcpyArgs = @("-s", $targetSerial, "--stay-awake", "--window-title", "ROOT_Shopee - $targetSerial")
if ($TurnScreenOff) {
    $scrcpyArgs += "--turn-screen-off"
}

Write-Host "[*] Dang mo man hinh dieu khien scrcpy..." -ForegroundColor Cyan
& $ScrcpyPath @scrcpyArgs

