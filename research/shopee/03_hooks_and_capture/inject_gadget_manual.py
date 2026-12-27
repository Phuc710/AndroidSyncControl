"""
inject_gadget_manual.py — Manual frida-gadget injection vào Shopee APK
Không cần aapt riêng — dùng apktool jar trực tiếp + zipfile Python

Steps:
1. apktool decode APK (--skip-resources) 
2. Copy libfrida-gadget.so vào lib/armeabi-v7a/
3. Thêm System.loadLibrary("frida-gadget") vào MainActivity smali
4. apktool build lại
5. uber-apk-signer sign
6. adb install -r

Usage: python tools/inject_gadget_manual.py
"""

import subprocess, os, sys, shutil, zipfile, urllib.request, lzma
from pathlib import Path

ADB = str(Path("tools/android/adb/adb.exe").resolve())
JAVA = "java"
APKTOOL = str(Path("tools/apk_tools/apktool.jar").resolve())
UBER_SIGNER = str(Path("tools/gadget_patch/uber-apk-signer-1.3.0.jar").resolve())
WORK = Path("tools/gadget_patch")
WORK.mkdir(exist_ok=True)

GADGET_VERSION = "17.27.5"
ARCH = "armeabi-v7a"
GADGET_CACHE = Path.home() / ".objection/android" / ARCH / "libfrida-gadget.so"

SOURCE_APK = WORK / "shopee_base_original.apk"
DECODED_DIR = WORK / "shopee_decoded"
OUTPUT_APK = WORK / "shopee_patched_manual.apk"


def run(cmd, **kwargs):
    if isinstance(cmd, str):
        print(f"  $ {cmd[:100]}")
    else:
        print(f"  $ {' '.join(str(c) for c in cmd)[:100]}")
    r = subprocess.run(cmd, shell=isinstance(cmd, str), capture_output=True, text=True, **kwargs)
    if r.stdout.strip():
        for line in r.stdout.strip().splitlines()[:10]:
            print(f"    {line}")
    if r.returncode != 0 and r.stderr.strip():
        print(f"  [ERR] {r.stderr.strip()[:300]}")
    return r


def get_device():
    out = subprocess.run([ADB, "devices"], capture_output=True, text=True).stdout
    for line in out.splitlines():
        p = line.strip().split()
        if len(p) == 2 and p[1] == "device":
            return p[0]
    return None


def get_gadget():
    """Get frida-gadget .so — from objection cache or download."""
    if GADGET_CACHE.exists():
        print(f"  [✓] Using cached gadget: {GADGET_CACHE}")
        return GADGET_CACHE
    
    url = f"https://github.com/frida/frida/releases/download/{GADGET_VERSION}/frida-gadget-{GADGET_VERSION}-android-arm.so.xz"
    xz_path = WORK / f"libfrida-gadget.so.xz"
    so_path = WORK / "libfrida-gadget.so"
    
    if so_path.exists():
        return so_path
    
    print(f"  [↓] Downloading gadget...")
    urllib.request.urlretrieve(url, str(xz_path))
    with lzma.open(str(xz_path)) as fi, open(str(so_path), "wb") as fo:
        shutil.copyfileobj(fi, fo)
    xz_path.unlink()
    print(f"  [✓] Gadget ready: {so_path}")
    return so_path


def decode_apk():
    """apktool decode --skip-resources (faster, avoids aapt)."""
    if DECODED_DIR.exists():
        shutil.rmtree(DECODED_DIR)
    
    r = run([JAVA, "-jar", APKTOOL, "d", str(SOURCE_APK),
             "-o", str(DECODED_DIR),
             "-r",   # --no-res: Skip resource decode — no aapt needed
             "-f"])                 # Force overwrite
    return r.returncode == 0


def inject_gadget_so(gadget_path):
    """Copy gadget .so into decoded APK lib folder."""
    lib_dir = DECODED_DIR / "lib" / "armeabi-v7a"
    lib_dir.mkdir(parents=True, exist_ok=True)
    
    dest = lib_dir / "libfrida-gadget.so"
    shutil.copy2(str(gadget_path), str(dest))
    print(f"  [✓] Copied gadget: {dest} ({dest.stat().st_size/1024/1024:.1f}MB)")
    return dest


def find_main_smali():
    """Find the main Application or Activity smali to inject loadLibrary."""
    smali_dirs = list(DECODED_DIR.glob("smali*/"))
    
    # Priority: Application class, then MainActivity
    candidates = [
        "com/shopee/vn/ShopeeApp.smali",
        "com/shopee/vn/app/ShopeeApp.smali", 
        "com/shopee/app/ShopeeApp.smali",
        "com/shopee/vn/MainActivity.smali",
        "com/shopee/vn/main/MainActivity.smali",
    ]
    
    for smali_dir in smali_dirs:
        for candidate in candidates:
            path = smali_dir / candidate
            if path.exists():
                return path
    
    # Fallback: search for Application subclass
    for smali_dir in smali_dirs:
        for smali_file in smali_dir.rglob("*.smali"):
            content = smali_file.read_text(encoding="utf-8", errors="ignore")
            if "android/app/Application" in content and "onCreate" in content:
                return smali_file
    
    return None


def inject_load_library(smali_path):
    """Inject System.loadLibrary("frida-gadget") at start of onCreate()."""
    content = smali_path.read_text(encoding="utf-8", errors="ignore")
    
    # Smali code to inject
    LOAD_GADGET = '''
    # injected by ENI — frida-gadget loader
    const-string v0, "frida-gadget"
    invoke-static {v0}, Ljava/lang/System;->loadLibrary(Ljava/lang/String;)V
'''
    
    # Find onCreate method
    if ".method public onCreate()V" not in content:
        # Try direct access
        if ".method protected onCreate" in content or ".method public attachBaseContext" in content:
            target = ".method protected onCreate" if ".method protected onCreate" in content else ".method public attachBaseContext"
        else:
            print(f"  [!] onCreate not found in {smali_path.name}, injecting static block")
            # Add static constructor instead
            STATIC_INJECT = f"""
.method static constructor <clinit>()V
    .registers 1
{LOAD_GADGET}
    return-void
.end method

"""
            # Insert before first .method
            idx = content.find(".method ")
            if idx >= 0:
                content = content[:idx] + STATIC_INJECT + content[idx:]
                smali_path.write_text(content, encoding="utf-8")
                print(f"  [✓] Static initializer injected in {smali_path.name}")
                return True
            return False
    else:
        target = ".method public onCreate()V"
    
    # Insert gadget load after method prologue
    method_start = content.find(target)
    if method_start == -1:
        return False
    
    # Find .locals or first instruction
    after_method = content[method_start:]
    locals_idx = after_method.find(".locals")
    if locals_idx == -1:
        locals_idx = after_method.find(".registers")
    
    if locals_idx >= 0:
        # Ensure at least 1 register
        line_end = after_method.find("\n", locals_idx)
        locals_line = after_method[locals_idx:line_end]
        
        # Update register count if needed  
        reg_num = int(''.join(filter(str.isdigit, locals_line.split()[-1] or "1")))
        if reg_num < 1:
            after_method = after_method.replace(locals_line, f"    .locals 1")
        
        insert_at = method_start + line_end + 1
        content = content[:insert_at] + LOAD_GADGET + content[insert_at:]
        smali_path.write_text(content, encoding="utf-8")
        print(f"  [✓] loadLibrary injected in {smali_path.name}::{target.split()[2]}")
        return True
    
    return False


def build_apk():
    """apktool rebuild."""
    r = run([JAVA, "-jar", APKTOOL, "b", str(DECODED_DIR),
             "-o", str(OUTPUT_APK)])
    return r.returncode == 0 and OUTPUT_APK.exists()


def sign_apk():
    """Sign with uber-apk-signer."""
    if not Path(UBER_SIGNER).exists():
        # Download
        url = "https://github.com/patrickfav/uber-apk-signer/releases/download/v1.3.0/uber-apk-signer-1.3.0.jar"
        print("  [↓] Downloading uber-apk-signer...")
        urllib.request.urlretrieve(url, UBER_SIGNER)
    
    signed_dir = WORK / "signed"
    signed_dir.mkdir(exist_ok=True)
    
    r = run([JAVA, "-jar", UBER_SIGNER,
             "--apks", str(OUTPUT_APK),
             "--out", str(signed_dir)])
    
    signed = list(signed_dir.glob("*.apk"))
    if signed:
        final = WORK / "shopee_final_signed.apk"
        shutil.copy2(str(signed[0]), str(final))
        print(f"  [✓] Signed: {final}")
        return final
    return None


def install(serial, apk_path):
    r = run([ADB, "-s", serial, "install", "-r", "-t", "-d", str(apk_path)])
    return "Success" in r.stdout


def main():
    print("\n╔══════════════════════════════════════════════════════════╗")
    print("║  Manual Frida-Gadget Injection — no aapt required       ║")
    print("╚══════════════════════════════════════════════════════════╝\n")
    
    serial = get_device()
    if not serial:
        print("[✗] No device!"); sys.exit(1)
    print(f"[✓] Device: {serial}")
    
    # Pull APK if not already done
    if not SOURCE_APK.exists():
        print("[→] Pulling Shopee APK...")
        result = subprocess.run([ADB, "-s", serial, "shell", "pm", "path", "com.shopee.vn"],
                                capture_output=True, text=True)
        base_path = next((l.replace("package:", "").strip() for l in result.stdout.splitlines() if "base.apk" in l), None)
        if not base_path:
            print("[✗] APK not found!"); sys.exit(1)
        subprocess.run([ADB, "-s", serial, "pull", base_path, str(SOURCE_APK)], check=True)
    
    print(f"[1/5] APK: {SOURCE_APK} ({SOURCE_APK.stat().st_size/1024/1024:.1f}MB)")
    
    print("\n[2/5] Getting frida-gadget...")
    gadget = get_gadget()
    
    print("\n[3/5] Decoding APK (skip-resources)...")
    if not decode_apk():
        print("[✗] Decode failed!"); sys.exit(1)
    
    print("\n[4/5] Injecting gadget .so + smali hook...")
    inject_gadget_so(gadget)
    
    smali = find_main_smali()
    if smali:
        print(f"  [→] Target: {smali.relative_to(DECODED_DIR)}")
        inject_load_library(smali)
    else:
        print("  [!] Main smali not found — gadget will NOT auto-load")
        print("      (gadget still embeds; Frida must connect manually)")
    
    print("\n[5/5] Building + signing patched APK...")
    if not build_apk():
        print("[✗] Build failed!"); sys.exit(1)
    
    final = sign_apk()
    if not final:
        print("[!] Signing failed — trying unsigned install")
        final = OUTPUT_APK
    
    print(f"\n[→] Installing: {final}")
    if install(serial, final):
        print("""
╔══════════════════════════════════════════════════════════════╗
║  ✅ PATCHED SHOPEE INSTALLED WITH FRIDA-GADGET!             ║
╠══════════════════════════════════════════════════════════════╣
║                                                              ║
║  To start intercepting:                                     ║
║    1. Open Shopee on phone (it will pause at startup)       ║
║    2. Run: frida -U gadget -l tools/shopee_ssl_bypass.js   ║
║    3. Shopee resumes — all hooks active!                    ║
║                                                              ║
║  Revert: reinstall Shopee from Play Store                   ║
╚══════════════════════════════════════════════════════════════╝
        """)
    else:
        print("[✗] Install failed — may need: adb uninstall com.shopee.vn first")


if __name__ == "__main__":
    main()
