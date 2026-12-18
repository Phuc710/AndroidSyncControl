"""
frida_mint_capture.py — Attach to Frida Gadget on port 27042 + load shopee_ssl_bypass.js
Usage: python tools/frida_mint_capture.py
"""
import frida, sys, os, time, subprocess

ROOT    = r"c:\Users\KAI\Desktop\ROOT_Shopee"
ADB     = rf"{ROOT}\tools\android\adb\adb.exe"
DEVICE  = "R9HR6046KPB"
HOOK_JS = rf"{ROOT}\tools\frida_agent\bundle.js" if os.path.exists(rf"{ROOT}\tools\frida_agent\bundle.js") else rf"{ROOT}\tools\shopee_ssl_bypass.js"
PC_PORT = 27042

def adb(*args):
    return subprocess.run([ADB, "-s", DEVICE] + list(args),
                          capture_output=True, text=True).stdout.strip()

def check_port():
    tcp = adb("shell", "cat /proc/net/tcp /proc/net/tcp6 2>/dev/null")
    for line in tcp.splitlines():
        parts = line.strip().split()
        if len(parts) > 1:
            try:
                port = int(parts[1].split(":")[-1], 16)
                if port == 27042:
                    return True
            except: pass
    return False

def on_message(message, data):
    if message["type"] == "send":
        print("[FRIDA MSG]", message["payload"])
    elif message["type"] == "error":
        print("[FRIDA ERR]", message["stack"])
    else:
        print("[FRIDA]", message)

def main():
    print("=" * 60)
    print(" Shopee MINT Capture — Frida Gadget @ 127.0.0.1:27042")
    print("=" * 60)

    # Step 1: Setup adb forward
    print("[1] ADB port forward 27042...")
    adb("forward", "tcp:27042", "tcp:27042")

    # Step 2: Check port
    print("[2] Checking port 27042 on device...")
    for i in range(30):  # wait up to 30s
        if check_port():
            print("    ✅ Port 27042 OPEN!")
            break
        print(f"    ... waiting ({i+1}/30)")
        time.sleep(1)
    else:
        print("    ❌ Port 27042 not found after 30s. Is Shopee running with gadget?")
        sys.exit(1)

    # Step 3: Connect to gadget
    print("[3] Connecting to Frida Gadget...")
    try:
        device_mgr = frida.get_device_manager()
        device = device_mgr.add_remote_device("127.0.0.1:27042")
        print(f"    ✅ Frida device: {device.name}")
    except Exception as e:
        print(f"    ❌ Failed to connect: {e}")
        sys.exit(1)

    # Step 4: Attach to Gadget
    print("[4] Attaching to Gadget session...")
    try:
        session = device.attach("Gadget")
        print("    ✅ Attached!")
    except Exception as e:
        print(f"    ❌ Attach failed: {e}")
        sys.exit(1)

    # Step 5: Load hook script
    print("[5] Loading shopee_ssl_bypass.js...")
    js_code = open(HOOK_JS, "r", encoding="utf-8").read()
    script = session.create_script(js_code)
    script.on("message", on_message)
    script.load()
    print("    ✅ Script loaded! Hooks active.")
    print()
    print(">>> Now browse Shopee on the phone: open app, search products, login...")
    print(">>> Press Ctrl+C to stop capturing.\n")

    # Step 6: Keep alive
    try:
        sys.stdin.read()
    except KeyboardInterrupt:
        print("\n[DONE] Capture stopped.")
        session.detach()

if __name__ == "__main__":
    main()

