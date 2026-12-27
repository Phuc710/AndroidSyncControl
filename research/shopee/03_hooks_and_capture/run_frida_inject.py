"""
run_frida_inject.py — Live Shopee Frida session runner
Usage: python tools/run_frida_inject.py [duration_seconds]
"""
import frida, time, json, os, sys
from datetime import datetime

TARGET = "com.shopee.vn"
DURATION = int(sys.argv[1]) if len(sys.argv) > 1 else 30
SCRIPT_PATH = os.path.join(os.path.dirname(__file__), "shopee_ssl_bypass.js")
OUT_DIR = os.path.join(os.path.dirname(__file__), "captures")
os.makedirs(OUT_DIR, exist_ok=True)

SCRIPT = open(SCRIPT_PATH, "r", encoding="utf-8").read()

def main():
    dev = frida.get_usb_device()
    apps = dev.enumerate_applications()
    
    shopee_apps = [(a.identifier, a.name, a.pid) for a in apps 
                   if TARGET in a.identifier or "gadget" in a.name.lower()]
    
    print("[*] Shopee processes found:")
    for ident, name, pid in shopee_apps:
        print(f"    {ident} | {name} | PID={pid}")
    
    if not shopee_apps:
        print("[!] Shopee not running — launching...")
        import subprocess
        ADB = os.path.join(os.path.dirname(os.path.dirname(__file__)), 
                           "tools", "android", "adb", "adb.exe")
        subprocess.run([ADB, "shell", "monkey", "-p", TARGET, 
                       "-c", "android.intent.category.LAUNCHER", "1"])
        time.sleep(3)
        apps = dev.enumerate_applications()
        shopee_apps = [(a.identifier, a.name, a.pid) for a in apps if TARGET in a.identifier]
    
    pid = next((p for _, _, p in shopee_apps if p != 0), None)
    
    # Strategy 1: Try direct USB attach (requires root frida-server)
    # Strategy 2: Gadget TCP via adb forward port 27042 (our config)
    # Strategy 3: Attach by name "Gadget"
    
    session = None
    
    # Try TCP gadget first (our injected config uses listen mode on 27042)
    import subprocess, time as _time
    ADB_PATH = os.path.join(os.path.dirname(os.path.dirname(__file__)),
                            "tools", "android", "adb", "adb.exe")
    subprocess.run([ADB_PATH, "forward", "tcp:27042", "tcp:27042"],
                   capture_output=True)
    _time.sleep(0.5)
    
    try:
        mgr = frida.get_device_manager()
        remote_dev = mgr.add_remote_device("127.0.0.1:27042")
        apps2 = remote_dev.enumerate_applications()
        session = remote_dev.attach("Gadget")
        print(f"\n[+] Connected via Gadget TCP port 27042!")
    except Exception as e1:
        print(f"[~] TCP gadget failed: {e1}")
        # Try USB gadget attach by name
        try:
            session = dev.attach("Gadget")
            print(f"\n[+] Connected via USB Gadget!")
        except Exception as e2:
            print(f"[~] USB gadget failed: {e2}")
            if pid:
                print(f"\n[+] Attaching to PID {pid}...")
                session = dev.attach(pid)
            else:
                print("[x] All attach methods failed!")
                return
    
    if not session:
        return
    
    events = []
    
    def on_message(msg, data):
        if msg["type"] == "send":
            txt = str(msg["payload"])
            print(txt)
            events.append({"ts": datetime.now().isoformat(), "log": txt})
        elif msg["type"] == "error":
            print("[ERR]", msg.get("description", "")[:300])
    
    script = session.create_script(SCRIPT)
    script.on("message", on_message)
    script.load()
    
    print(f"\n[✓] All 11 hook layers ACTIVE on com.shopee.vn!")
    print(f"[→] Collecting telemetry for {DURATION}s...")
    print(f"[→] Use Shopee on phone NOW — browse, search, tap anything!")
    print(f"{'='*60}\n")
    
    time.sleep(DURATION)
    session.detach()
    
    # Save
    ts = datetime.now().strftime("%Y%m%d_%H%M%S")
    out_path = os.path.join(OUT_DIR, f"frida_events_{ts}.json")
    with open(out_path, "w", encoding="utf-8") as f:
        json.dump({"total": len(events), "duration_s": DURATION, "events": events}, 
                  f, indent=2, ensure_ascii=False)
    
    print(f"\n[✓] Session complete: {len(events)} events captured")
    print(f"[→] Saved: {out_path}")
    
    # Quick summary
    ssl_bypasses = sum(1 for e in events if "SSL-BYPASS" in e["log"])
    telemetry_reads = sum(1 for e in events if "TELEMETRY" in e["log"])
    requests_captured = sum(1 for e in events if "REQUEST-INTERCEPT" in e["log"])
    
    print(f"\n── SUMMARY ──────────────────────────────────────────────")
    print(f"  SSL bypasses triggered:     {ssl_bypasses}")
    print(f"  Telemetry reads detected:   {telemetry_reads}")  
    print(f"  HTTP requests intercepted:  {requests_captured}")
    print(f"  Total hook events:          {len(events)}")


if __name__ == "__main__":
    main()
