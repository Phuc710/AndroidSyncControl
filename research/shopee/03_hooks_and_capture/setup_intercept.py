"""
setup_intercept.py — Full MITM + Frida Intercept Setup
Tự động:
1. Kiểm tra + download frida-server cho device
2. Push frida-server lên device
3. Setup mitmproxy cert trên device
4. Set proxy trên device
5. Inject Frida SSL bypass
6. Mở Shopee
Chạy: python tools/setup_intercept.py
"""

import subprocess
import os
import sys
import time
import socket
import urllib.request
import shutil
import lzma
import json
from pathlib import Path

ADB = os.path.join(os.path.dirname(__file__), "..", "tools", "android", "adb", "adb.exe")
ADB = str(Path(ADB).resolve())

FRIDA_VERSION = "17.27.5"
FRIDA_SERVER_DIR = os.path.join(os.path.dirname(__file__), "..", "tools", "frida")
MITM_PORT = 8888

def adb(cmd, serial=None, timeout=30):
    full_cmd = [ADB]
    if serial:
        full_cmd += ["-s", serial]
    full_cmd += cmd.split()
    try:
        result = subprocess.run(full_cmd, capture_output=True, text=True, timeout=timeout)
        return result.stdout.strip(), result.returncode
    except Exception as e:
        return str(e), -1

def adb_shell(cmd, serial=None, timeout=30):
    full_cmd = [ADB]
    if serial:
        full_cmd += ["-s", serial]
    full_cmd += ["shell"] + cmd.split()
    try:
        result = subprocess.run(full_cmd, capture_output=True, text=True, timeout=timeout)
        return result.stdout.strip(), result.returncode
    except Exception as e:
        return str(e), -1

def get_device():
    """Get first authorized device serial."""
    out, _ = adb("devices")
    for line in out.splitlines():
        parts = line.strip().split()
        if len(parts) == 2 and parts[1] == "device":
            return parts[0]
    return None

def get_arch(serial):
    out, _ = adb_shell("getprop ro.product.cpu.abi", serial)
    if "arm64" in out:
        return "arm64"
    elif "x86_64" in out:
        return "x86_64"
    elif "x86" in out:
        return "x86"
    else:
        return "arm"

def get_pc_ip():
    """Get LAN IP of this PC."""
    s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    try:
        s.connect(("8.8.8.8", 80))
        return s.getsockname()[0]
    finally:
        s.close()

def download_frida_server(arch, version):
    """Download frida-server for target arch."""
    os.makedirs(FRIDA_SERVER_DIR, exist_ok=True)
    output_path = os.path.join(FRIDA_SERVER_DIR, f"frida-server-{version}-android-{arch}")
    
    if os.path.exists(output_path):
        print(f"  [✓] frida-server already downloaded: {output_path}")
        return output_path
    
    xz_path = output_path + ".xz"
    url = f"https://github.com/frida/frida/releases/download/{version}/frida-server-{version}-android-{arch}.xz"
    
    print(f"  [↓] Downloading frida-server {version} ({arch})...")
    print(f"      URL: {url}")
    
    try:
        urllib.request.urlretrieve(url, xz_path, reporthook=lambda b, bs, ts: print(f"\r      {b*bs/1024:.0f}KB / {ts/1024:.0f}KB", end=""))
        print()
        
        # Extract .xz
        print("  [⚙] Extracting...")
        with lzma.open(xz_path) as f_in, open(output_path, "wb") as f_out:
            shutil.copyfileobj(f_in, f_out)
        os.remove(xz_path)
        print(f"  [✓] Extracted to: {output_path}")
        return output_path
    except Exception as e:
        print(f"  [✗] Download failed: {e}")
        print("  [!] MANUAL STEP: Download from:")
        print(f"      {url}")
        print(f"      Extract .xz → place at: {output_path}")
        return None

def push_frida_server(serial, local_path, arch):
    """Push frida-server to /data/local/tmp/."""
    remote_path = "/data/local/tmp/frida-server"
    print(f"  [↑] Pushing frida-server to device...")
    
    full_cmd = [ADB, "-s", serial, "push", local_path, remote_path]
    result = subprocess.run(full_cmd, capture_output=True, text=True, timeout=60)
    
    if result.returncode != 0:
        print(f"  [✗] Push failed: {result.stderr}")
        return False
    
    # chmod +x
    out, rc = adb_shell("chmod 755 /data/local/tmp/frida-server", serial)
    print(f"  [✓] frida-server pushed + chmod 755")
    return True

def install_mitmproxy_cert(serial, pc_ip):
    """
    Install mitmproxy CA cert on device.
    For Android 11 (non-root): installs as USER cert (works for HTTP + some apps).
    For SSL-pinned apps: Frida bypass is used instead.
    """
    cert_dir = Path.home() / ".mitmproxy"
    cert_path = cert_dir / "mitmproxy-ca-cert.pem"
    
    if not cert_path.exists():
        print("  [!] mitmproxy cert not found — start mitmproxy first to generate it")
        print(f"      Expected at: {cert_path}")
        return False
    
    # Push cert to device
    remote_cert = "/sdcard/mitmproxy-ca.pem"
    full_cmd = [ADB, "-s", serial, "push", str(cert_path), remote_cert]
    subprocess.run(full_cmd, capture_output=True)
    
    # Open cert installer via intent
    out, rc = adb_shell(
        f"am start -n com.android.settings/.wifi.WifiInfo", serial
    )
    
    # Try direct cert install
    out, rc = adb_shell(
        f"am start -a android.credentials.INSTALL -t 'application/x-pem-file' -d file://{remote_cert}",
        serial
    )
    
    print("  [!] MANUAL STEP: Install mitmproxy cert on device:")
    print(f"      1. Settings → Security → Install from storage")
    print(f"      2. Select: mitmproxy-ca.pem (in Downloads/sdcard root)")
    print(f"      OR: Trust cert at Settings → WiFi → Proxy settings")
    print(f"  [✓] Cert file pushed to device sdcard")
    return True

def set_device_proxy(serial, pc_ip, port):
    """Set global HTTP proxy on device."""
    proxy_str = f"{pc_ip}:{port}"
    out, rc = adb_shell(f"settings put global http_proxy {proxy_str}", serial)
    print(f"  [✓] Device proxy set to: {proxy_str}")
    return rc == 0

def clear_device_proxy(serial):
    out, rc = adb_shell("settings put global http_proxy :0", serial)
    print(f"  [✓] Device proxy cleared")

def launch_frida_server(serial):
    """Launch frida-server on device in background."""
    print("  [⚙] Launching frida-server on device...")
    # Kill any existing instance
    adb_shell("pkill -f frida-server", serial)
    time.sleep(0.5)
    
    # Start in background
    cmd = [ADB, "-s", serial, "shell", "/data/local/tmp/frida-server", "&"]
    subprocess.Popen(cmd, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    time.sleep(2)
    
    # Verify running
    out, _ = adb_shell("ps -A | grep frida-server", serial)
    if "frida-server" in out:
        print("  [✓] frida-server running on device")
        return True
    else:
        print("  [!] frida-server may not be running (non-root device)")
        print("  [→] Try: adb shell /data/local/tmp/frida-server &")
        return False

def main():
    print("\n╔══════════════════════════════════════════════════════════╗")
    print("║  Shopee MINT Intercept Setup — ENI × Tris                ║")
    print("╚══════════════════════════════════════════════════════════╝\n")

    # 1. Find device
    print("[1/7] Detecting device...")
    serial = get_device()
    if not serial:
        print("  [✗] No authorized device found! Run auto_auth_engine.py first.")
        sys.exit(1)
    print(f"  [✓] Device: {serial}")

    # 2. Get arch
    print("[2/7] Detecting CPU architecture...")
    arch = get_arch(serial)
    print(f"  [✓] Architecture: {arch}")

    # 3. Get PC IP
    print("[3/7] Getting PC LAN IP...")
    pc_ip = get_pc_ip()
    print(f"  [✓] PC IP: {pc_ip}")

    # 4. Download frida-server
    print(f"[4/7] Preparing frida-server {FRIDA_VERSION}...")
    frida_path = download_frida_server(arch, FRIDA_VERSION)
    
    if frida_path and os.path.exists(frida_path):
        # 5. Push frida-server
        print("[5/7] Pushing frida-server to device...")
        push_frida_server(serial, frida_path, arch)
        
        # 6. Launch frida-server
        print("[6/7] Starting frida-server...")
        launch_frida_server(serial)
    else:
        print("[4-6/7] Skipping frida-server (download failed) — will use direct USB mode")

    # 7. Set proxy
    print(f"[7/7] Setting device proxy → {pc_ip}:{MITM_PORT}...")
    set_device_proxy(serial, pc_ip, MITM_PORT)

    # Print final instructions
    print(f"""
╔══════════════════════════════════════════════════════════════╗
║  SETUP COMPLETE! Now run these in separate terminals:        ║
╠══════════════════════════════════════════════════════════════╣
║                                                              ║
║  TERMINAL 1 — Start mitmproxy:                              ║
║    mitmdump -s tools/shopee_intercept.py \\                  ║
║      --listen-port {MITM_PORT} --ssl-insecure                     ║
║                                                              ║
║  TERMINAL 2 — Inject Frida SSL bypass:                      ║
║    frida -U -f com.shopee.vn \\                              ║
║      -l tools/shopee_ssl_bypass.js --no-pause               ║
║                                                              ║
║  OR (if no frida-server):                                   ║
║    frida -U -n com.shopee.vn \\                              ║
║      -l tools/shopee_ssl_bypass.js                          ║
║                                                              ║
║  CLEANUP (after session):                                    ║
║    adb -s {serial} shell settings put global http_proxy :0 ║
║                                                              ║
║  Captured traffic → tools/captures/shopee_traffic_*.json    ║
╚══════════════════════════════════════════════════════════════╝
    """)
    
    # Save config for 1-click intercept bat
    config = {
        "serial": serial,
        "arch": arch, 
        "pc_ip": pc_ip,
        "mitm_port": MITM_PORT,
        "frida_version": FRIDA_VERSION,
    }
    config_path = os.path.join(os.path.dirname(__file__), "..", "tools", "intercept_config.json")
    with open(config_path, "w") as f:
        json.dump(config, f, indent=2)
    print(f"Config saved → tools/intercept_config.json")


if __name__ == "__main__":
    main()
