<#
.SYNOPSIS
  Portable Setup for AntiDetectEmulator inside project folder (easy to zip/package).
  Installs Android cmdline-tools, platform-tools, emulator, and Android 14 Google Play image
  directly into AntiDetectEmulator\runtime\android_sdk and AVDs into AntiDetectEmulator\runtime\avd_home.
#>
param(
    [switch]$DownloadSystemImage,
    [string]$AvdName = "AntiDetect_Base_A14"
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
$ProjectRoot = Split-Path -Parent $PSScriptRoot
$SdkRoot = Join-Path $ProjectRoot "runtime\android_sdk"
$AvdHome = Join-Path $ProjectRoot "runtime\avd_home"
$CmdlineDir = Join-Path $SdkRoot "cmdline-tools\latest"

New-Item -ItemType Directory -Force -Path $SdkRoot, $AvdHome | Out-Null

# Locate JDK 17+
$jdk = (Get-ChildItem "C:\Program Files\Java" -Directory -ErrorAction SilentlyContinue | Sort-Object Name -Descending | Select-Object -First 1).FullName
if (-not $jdk) { throw "JDK 17+ not found in C:\Program Files\Java" }
$env:JAVA_HOME = $jdk
$env:ANDROID_SDK_ROOT = $SdkRoot
$env:ANDROID_AVD_HOME = $AvdHome

# 1. Download Android Command-Line Tools (Windows) if not present
$SdkManager = Join-Path $CmdlineDir "bin\sdkmanager.bat"
if (-not (Test-Path $SdkManager)) {
    $zipUrl = "https://dl.google.com/android/repository/commandlinetools-win-11076708_latest.zip"
    $zipPath = Join-Path $SdkRoot "cmdline-tools.zip"
    Write-Host "[1/3] Downloading Android cmdline-tools into $SdkRoot ..."
    curl.exe -fSL --retry 3 --connect-timeout 15 -o $zipPath $zipUrl
    if ($LASTEXITCODE -ne 0) { throw "Failed to download Android cmdline-tools from $zipUrl" }
    $extractTmp = Join-Path $SdkRoot "_tmp_cmdline"
    if (Test-Path $extractTmp) { Remove-Item -Recurse -Force $extractTmp }
    New-Item -ItemType Directory -Force -Path $extractTmp | Out-Null
    tar -xf $zipPath -C $extractTmp
    if ($LASTEXITCODE -ne 0) { Expand-Archive -Path $zipPath -DestinationPath $extractTmp -Force }
    New-Item -ItemType Directory -Force -Path (Join-Path $SdkRoot "cmdline-tools") | Out-Null
    Move-Item (Join-Path $extractTmp "cmdline-tools") $CmdlineDir
    Remove-Item -Force $zipPath
    Remove-Item -Recurse -Force $extractTmp
    Write-Host "[+] Installed portable cmdline-tools -> $CmdlineDir"
} else {
    Write-Host "[+] Portable cmdline-tools already installed at $CmdlineDir"
}

if ($DownloadSystemImage) {
    Write-Host "[2/3] Accepting licenses & installing platform-tools, emulator, Android 14 Google Play x86_64..."
    "y`ny`ny`ny`ny`ny`ny`ny`n" | & $SdkManager --sdk_root=$SdkRoot --licenses | Out-Null
    & $SdkManager --sdk_root=$SdkRoot "platform-tools" "emulator" "system-images;android-34;google_apis_playstore;x86_64"

    $AvdManager = Join-Path $CmdlineDir "bin\avdmanager.bat"
    Write-Host "[3/3] Creating portable AVD '$AvdName' in $AvdHome ..."
    "no" | & $AvdManager create avd -n $AvdName -k "system-images;android-34;google_apis_playstore;x86_64" -d "pixel_7" --force
    Write-Host "[+] Portable AVD ready!"
}

