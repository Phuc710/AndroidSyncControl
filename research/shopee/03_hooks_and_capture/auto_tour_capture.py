"""
auto_tour_capture.py — Automated Shopee multi-feature UI tour + Full Native Frida Capture
Drives Shopee through: Home -> Scroll -> Search -> Product Detail -> Me Tab -> Login Screen
while capturing ALL HTTP/2 APIs, security headers (x-sap-sec, x-sap-ri, af-ac-enc-sz-token),
request bodies, system properties, and file probes.
"""
import frida
import hpack
import os
import re
import subprocess
import sys
import threading
import time
from collections import defaultdict

ROOT   = r"c:\Users\KAI\Desktop\ROOT_Shopee"
ADB    = rf"{ROOT}\tools\android\adb\adb.exe"
DEVICE = "R9HR6046KPB"
OUT    = rf"{ROOT}\analysis\full_feature_capture.log"

JS_CODE = r"""
"use strict";

const propGet = Module.findGlobalExportByName("__system_property_get");
const seenProps = new Set();
if (propGet) {
    Interceptor.attach(propGet, {
        onEnter(args) {
            try { this.key = args[0].readUtf8String(); this.valPtr = args[1]; }
            catch (e) { this.key = null; }
        },
        onLeave() {
            if (this.key && !seenProps.has(this.key)) {
                seenProps.add(this.key);
                let val = "";
                try { val = this.valPtr.readUtf8String(); } catch (e) {}
                send({ event: "prop", key: this.key, val: val });
            }
        }
    });
}

const seenPaths = new Set();
for (const fnName of ["openat", "faccessat", "__open_2"]) {
    const fn = Module.findGlobalExportByName(fnName);
    if (!fn) continue;
    const idx = (fnName === "__open_2") ? 0 : 1;
    Interceptor.attach(fn, {
        onEnter(args) {
            try {
                const p = args[idx].readUtf8String();
                if (!p) return;
                if (p.startsWith("/proc/") || p.startsWith("/sys/") ||
                    p.startsWith("/sdcard") || p.startsWith("/storage") ||
                    p.includes("su") || p.includes("magisk") || p.includes("frida") ||
                    p.includes("xposed") || p.includes("ssaid") || p.includes("build.prop")) {
                    const k = fnName + ":" + p;
                    if (!seenPaths.has(k)) {
                        seenPaths.add(k);
                        send({ event: "file", op: fnName, path: p });
                    }
                }
            } catch (e) {}
        }
    });
}

const sslMod = Process.findModuleByName("libssl.so");
if (sslMod) {
    const sslWrite = sslMod.findExportByName("SSL_write");
    if (sslWrite) {
        Interceptor.attach(sslWrite, {
            onEnter(args) {
                try {
                    const sslPtr = args[0].toString();
                    const len = args[2].toInt32();
                    if (len <= 0 || len > 131072) return;
                    send({ event: "ssl_raw", ssl: sslPtr }, args[1].readByteArray(len));
                } catch (e) {}
            }
        });
    }
}

send({ event: "ready" });
"""


class H2Parser:
    def __init__(self):
        self.bufs = defaultdict(bytearray)
        self.dec = defaultdict(hpack.Decoder)

    def feed(self, ssl_ptr, data):
        out = []
        buf = self.bufs[ssl_ptr]
        buf.extend(data)
        if buf.startswith(b"PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"):
            del buf[:24]
        while len(buf) >= 9:
            flen = (buf[0] << 16) | (buf[1] << 8) | buf[2]
            ftype, flags = buf[3], buf[4]
            sid = int.from_bytes(buf[5:9], "big") & 0x7FFFFFFF
            if flen > 1048576:
                buf.clear()
                break
            if len(buf) < 9 + flen:
                break
            payload = bytes(buf[9:9 + flen])
            del buf[:9 + flen]
            if ftype == 1:
                if flags & 0x08:
                    pad = payload[0]
                    payload = payload[1:len(payload) - pad] if pad < len(payload) else b""
                if flags & 0x20:
                    payload = payload[5:]
                try:
                    hdrs = self.dec[ssl_ptr].decode(payload)
                    out.append(("H", sid, {k.lower() if isinstance(k, str) else k.decode(): (v if isinstance(v, str) else v.decode(errors="replace")) for k, v in hdrs}))
                except Exception:
                    pass
            elif ftype == 0 and len(payload) > 0:
                if b"{" in payload or b"shopee" in payload or b"device" in payload or b"item" in payload:
                    out.append(("D", sid, payload[:2000].decode("utf-8", errors="replace")))
        return out


def adb(*args):
    return subprocess.run([ADB, "-s", DEVICE] + list(args), capture_output=True, text=True).stdout.strip()


def find_and_tap(text_patterns, fallback_xy=None):
    adb("shell", "uiautomator dump /sdcard/ui.xml >/dev/null 2>&1")
    xml = adb("shell", "cat /sdcard/ui.xml 2>/dev/null")
    for pat in text_patterns:
        m = re.search(rf'text="[^"]*{pat}[^"]*"[^>]*bounds="\[(\d+),(\d+)\]\[(\d+),(\d+)\]"', xml, re.I)
        if not m:
            m = re.search(rf'content-desc="[^"]*{pat}[^"]*"[^>]*bounds="\[(\d+),(\d+)\]\[(\d+),(\d+)\]"', xml, re.I)
        if m:
            x = (int(m.group(1)) + int(m.group(3))) // 2
            y = (int(m.group(2)) + int(m.group(4))) // 2
            print(f"[UI] Tapping '{pat}' @ ({x}, {y})")
            adb("shell", f"input tap {x} {y}")
            return True
    if fallback_xy:
        print(f"[UI] Fallback tap {text_patterns[0]} @ {fallback_xy}")
        adb("shell", f"input tap {fallback_xy[0]} {fallback_xy[1]}")
        return True
    return False


def ui_tour():
    time.sleep(3)
    # 1. Dismiss welcome voucher if present
    find_and_tap(["BẮT ĐẦU", "Đóng"], fallback_xy=(360, 1440))
    time.sleep(3)

    # 2. Scroll Home feed
    print("[UI] Scrolling Home feed...")
    adb("shell", "input swipe 360 1200 360 400 400")
    time.sleep(2)

    # 3. Search flow
    print("[UI] Opening Search...")
    adb("shell", "input tap 280 115")
    time.sleep(2)
    adb("shell", 'input text "ao%sthun"')
    time.sleep(1)
    adb("shell", "input keyevent 66")  # ENTER
    time.sleep(4)

    # 4. Tap first product in search results
    print("[UI] Opening Product Detail...")
    adb("shell", "input tap 200 550")
    time.sleep(4)

    # 5. Scroll product detail & tap Add to Cart / Buy Now (triggers cart/login check)
    adb("shell", "input swipe 360 1100 360 500 300")
    time.sleep(1.5)
    find_and_tap(["Thêm vào Giỏ hàng", "Mua ngay"], fallback_xy=(420, 1460))
    time.sleep(3)

    # 6. Go back to Home and open Me tab -> Login
    adb("shell", "input keyevent 4")
    time.sleep(1)
    adb("shell", "input keyevent 4")
    time.sleep(1)
    adb("shell", "input keyevent 4")
    time.sleep(1)
    find_and_tap(["Tôi"], fallback_xy=(650, 1460))
    time.sleep(3)
    find_and_tap(["Đăng nhập"], fallback_xy=(520, 180))
    time.sleep(4)
    print("[UI] Tour complete!")


def main():
    os.makedirs(os.path.dirname(OUT), exist_ok=True)
    print("[1] Restarting Shopee...")
    adb("shell", "am force-stop com.shopee.vn")
    time.sleep(1)
    adb("shell", "monkey -p com.shopee.vn -c android.intent.category.LAUNCHER 1")
    time.sleep(5)
    adb("forward", "tcp:27042", "tcp:27042")

    dev = frida.get_device_manager().add_remote_device("127.0.0.1:27042")
    sess = dev.attach("Gadget")

    props = {}
    files = set()
    requests = []
    bodies = []
    sap_secs = []
    h2 = H2Parser()

    def on_msg(msg, data):
        if msg["type"] != "send":
            return
        p = msg["payload"]
        ev = p.get("event")
        if ev == "prop":
            props[p["key"]] = p["val"]
        elif ev == "file":
            files.add(f"{p['op']}: {p['path']}")
        elif ev == "ssl_raw" and data:
            for kind, sid, val in h2.feed(p["ssl"], data):
                if kind == "H":
                    method = val.get(":method", "")
                    auth = val.get(":authority", "")
                    path = val.get(":path", "")
                    url = f"{method} https://{auth}{path}"
                    # Keep non-image/video APIs in full detail
                    if not any(ext in path for ext in (".avif", ".webp", ".png", ".jpg", ".mp4")):
                        sec_hdrs = {k: v for k, v in val.items() if any(x in k for x in ("sap", "af-", "spc", "csrf", "cookie", "shopee", "user-agent"))}
                        requests.append((url, sec_hdrs))
                    if "x-sap-sec" in val:
                        sap_secs.append((url, val["x-sap-sec"]))
                elif kind == "D":
                    bodies.append(f"[sid={sid}] {val}")

    sc = sess.create_script(JS_CODE)
    sc.on("message", on_msg)
    sc.load()

    t = threading.Thread(target=ui_tour, daemon=True)
    t.start()
    t.join(timeout=45)
    time.sleep(2)
    sess.detach()

    with open(OUT, "w", encoding="utf-8") as f:
        f.write(f"=== FULL FEATURE CAPTURE SUMMARY ===\n")
        f.write(f"Props={len(props)}, Files={len(files)}, API_Requests={len(requests)}, x-sap-sec={len(sap_secs)}\n\n")
        f.write(f"=== X-SAP-SEC CAPTURED ({len(sap_secs)}) ===\n")
        for u, s in sap_secs:
            f.write(f"  {u}\n    x-sap-sec: {s}\n")
        f.write(f"\n=== ALL API REQUESTS ({len(requests)}) ===\n")
        for u, hdrs in requests:
            f.write(f"\n{u}\n")
            for k, v in hdrs.items():
                f.write(f"  {k}: {v[:220]}{'...' if len(v) > 220 else ''}\n")
        f.write(f"\n=== BODIES ({len(bodies)}) ===\n")
        for b in bodies[:60]:
            f.write(f"  {b}\n")
        f.write(f"\n=== SYSTEM PROPERTIES ({len(props)}) ===\n")
        for k, v in sorted(props.items()):
            f.write(f"  {k} = {v}\n")
        f.write(f"\n=== FILES ({len(files)}) ===\n")
        for fp in sorted(files):
            f.write(f"  {fp}\n")

    print(f"\nDone! Props={len(props)}, Files={len(files)}, APIs={len(requests)}, x-sap-sec={len(sap_secs)}")
    print(f"Saved -> {OUT}")


if __name__ == "__main__":
    main()

