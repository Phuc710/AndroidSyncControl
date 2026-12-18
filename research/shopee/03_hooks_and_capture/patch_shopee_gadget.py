"""
patch_shopee_gadget.py — Inject frida-gadget into Shopee APK
Non-root approach: Pull APK → objection patchapk → sign → install

Requirements:
  pip install objection
  Java 17+ in PATH
  apksigner (from Android SDK build-tools) OR uber-apk-signer

Usage:
  python tools/patch_shopee_gadget.py
"""

import subprocess
import os
import sys
import time
import shutil
import urllib.request
from pathlib import Path

ADB = str(Path("tools/android/adb/adb.exe").resolve())
WORK_DIR = Path("tools/gadget_patch")
WORK_DIR.mkdir(exist_ok=True)

UBER_SIGNER_VERSION = "1.3.0"
UBER_SIGNER_JAR = WORK_DIR / f"uber-apk-signer-{UBER_SIGNER_VERSION}.jar"
UBER_SIGNER_URL = f"https://github.com/patrickfav/uber-apk-signer/releases/download/v{UBER_SIGNER_VERSION}/uber-apk-signer-{UBER_SIGNER_VERSION}.jar"


def run(cmd, **kwargs):
    print(f"  $ {' '.join(cmd) if isinstance(cmd, list) else cmd}")
    result = subprocess.run(cmd, shell=isinstance(cmd, str), capture_output=True, text=True, **kwargs)
    if result.stdout.strip():
        print("   ", result.stdout.strip()[:200])
    if result.returncode != 0 and result.stderr.strip():
        print("  [ERR]", result.stderr.strip()[:300])
    return result


def get_device():
    out = subprocess.run([ADB, "devices"], capture_output=True, text=True).stdout
    for line in out.splitlines():
        parts = line.strip().split()
        if len(parts) == 2 and parts[1] == "device":
            return parts[0]
    return None


def download_uber_signer():
    if UBER_SIGNER_JAR.exists():
        print(f"  [✓] uber-apk-signer already downloaded")
        return True
    print(f"  [↓] Downloading uber-apk-signer...")
    try:
        urllib.request.urlretrieve(str(UBER_SIGNER_URL), str(UBER_SIGNER_JAR))
        print(f"  [✓] Downloaded: {UBER_SIGNER_JAR}")
        return True
    except Exception as e:
        print(f"  [✗] Download failed: {e}")
        return False


def pull_apk(serial):
    """Pull base.apk from device."""
    print("[2/5] Pulling Shopee base.apk from device...")
    
    # Get path
    result = subprocess.run(
        [ADB, "-s", serial, "shell", "pm", "path", "com.shopee.vn"],
        capture_output=True, text=True
    )
    base_apk_path = None
    for line in result.stdout.splitlines():
        if "base.apk" in line:
            base_apk_path = line.replace("package:", "").strip()
            break
    
    if not base_apk_path:
        print("  [✗] Could not find base.apk path")
        return None
    
    print(f"  [→] Device path: {base_apk_path}")
    local_apk = WORK_DIR / "shopee_base_original.apk"
    
    result = subprocess.run(
        [ADB, "-s", serial, "pull", base_apk_path, str(local_apk)],
        capture_output=True, text=True, timeout=120
    )
    if result.returncode == 0:
        size = local_apk.stat().st_size / (1024*1024)
        print(f"  [✓] Pulled: {local_apk} ({size:.1f} MB)")
        return local_apk
    else:
        print(f"  [✗] Pull failed: {result.stderr}")
        return None


def patch_with_objection(apk_path):
    """Use objection to inject frida-gadget."""
    print("[3/5] Patching APK with frida-gadget via objection...")
    
    output_apk = WORK_DIR / "shopee_base_patched.apk"
    
    # objection patchapk -s <apk> --architecture armeabi-v7a
    result = subprocess.run(
        ["objection", "patchapk", "-s", str(apk_path), "--architecture", "armeabi-v7a"],
        cwd=str(WORK_DIR),
        capture_output=True, text=True, timeout=300
    )
    
    print(result.stdout[:500] if result.stdout else "")
    if result.returncode != 0:
        print(f"  [✗] objection patchapk failed: {result.stderr[:500]}")
        return None
    
    # objection outputs as shopee_base_original.objection.apk
    patched = WORK_DIR / "shopee_base_original.objection.apk"
    if patched.exists():
        shutil.move(str(patched), str(output_apk))
        print(f"  [✓] Patched APK: {output_apk}")
        return output_apk
    
    # Check other patterns
    for f in WORK_DIR.glob("*.objection.apk"):
        shutil.move(str(f), str(output_apk))
        print(f"  [✓] Patched APK: {output_apk}")
        return output_apk
    
    print("  [✗] Patched APK not found")
    return None


def sign_apk(apk_path):
    """Sign APK with uber-apk-signer (auto-generates debug keystore)."""
    print("[4/5] Signing patched APK...")
    
    if not download_uber_signer():
        print("  [!] Will try apksigner from Android SDK instead")
        return apk_path  # Try unsigned and hope for the best
    
    signed_dir = WORK_DIR / "signed"
    signed_dir.mkdir(exist_ok=True)
    
    result = subprocess.run(
        ["java", "-jar", str(UBER_SIGNER_JAR),
         "--apks", str(apk_path),
         "--out", str(signed_dir)],
        capture_output=True, text=True, timeout=120
    )
    
    print(result.stdout[:300] if result.stdout else "")
    
    # Find signed APK
    signed_apks = list(signed_dir.glob("*.apk"))
    if signed_apks:
        signed_path = signed_apks[0]
        print(f"  [✓] Signed APK: {signed_path}")
        return signed_path
    
    print(f"  [✗] Signing failed: {result.stderr[:200]}")
    return apk_path


def install_patched_apk(serial, apk_path):
    """Uninstall original + install patched (keeping user data via -r)."""
    print("[5/5] Installing patched APK on device...")
    
    # -r = replace existing, -t = allow test packages, -d = allow version downgrade
    result = subprocess.run(
        [ADB, "-s", serial, "install", "-r", "-t", "-d", str(apk_path)],
        capture_output=True, text=True, timeout=120
    )
    
    if "Success" in result.stdout:
        print("  [✓] Patched Shopee installed!")
        return True
    else:
        print(f"  [✗] Install failed: {result.stdout} {result.stderr}")
        print("  [!] If 'INSTALL_FAILED_VERSION_DOWNGRADE': uninstall first")
        print(f"      adb -s {serial} uninstall com.shopee.vn")
        print(f"      adb -s {serial} install -t -d {apk_path}")
        return False


def main():
    print("\n╔══════════════════════════════════════════════════════════╗")
    print("║  Shopee APK Gadget Patcher — Frida Non-Root Injection    ║")
    print("╚══════════════════════════════════════════════════════════╝\n")
    
    # 1. Find device
    print("[1/5] Finding authorized device...")
    serial = get_device()
    if not serial:
        print("  [✗] No device found!")
        sys.exit(1)
    print(f"  [✓] Device: {serial}")
    
    # 2. Pull APK
    apk = pull_apk(serial)
    if not apk:
        sys.exit(1)
    
    # 3. Patch
    patched = patch_with_objection(apk)
    if not patched:
        sys.exit(1)
    
    # 4. Sign
    signed = sign_apk(patched)
    
    # 5. Install
    success = install_patched_apk(serial, signed)
    
    if success:
        print(f"""
╔══════════════════════════════════════════════════════════════╗
║  PATCHED SHOPEE INSTALLED!                                   ║
╠══════════════════════════════════════════════════════════════╣
║                                                              ║
║  Now run:                                                    ║
║    frida -U gadget -l tools/shopee_ssl_bypass.js            ║
║                                                              ║
║  Shopee will auto-pause at startup, waiting for Frida.       ║
║  Your script loads, then Shopee resumes with all hooks!     ║
║                                                              ║
║  Revert: reinstall original Shopee from Play Store          ║
╚══════════════════════════════════════════════════════════════╝
        """)


if __name__ == "__main__":
    main()

