"""
frida_reg_capture.py — Full HTTP/2 API + x-sap-sec + Body capture for Shopee Registration flow
Logs all mall.shopee.vn / shopee.vn API headers and full request bodies to analysis/reg_flow_capture.log
"""
import frida
import hpack
import os
import subprocess
import sys
import time
from collections import defaultdict

ROOT   = r"c:\Users\KAI\Desktop\ROOT_Shopee"
ADB    = rf"{ROOT}\tools\android\adb\adb.exe"
DEVICE = "R9HR6046KPB"
OUT    = rf"{ROOT}\analysis\reg_flow_capture.log"

JS_CODE = r"""
"use strict";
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
                out.append(("D", sid, payload))
        return out


def adb(*args):
    return subprocess.run([ADB, "-s", DEVICE] + list(args), capture_output=True, text=True).stdout.strip()


def main():
    duration = int(sys.argv[1]) if len(sys.argv) > 1 else 90
    os.makedirs(os.path.dirname(OUT), exist_ok=True)
    adb("forward", "tcp:27042", "tcp:27042")
    dev = frida.get_device_manager().add_remote_device("127.0.0.1:27042")
    sess = dev.attach("Gadget")
    h2 = H2Parser()
    streams = {}

    with open(OUT, "w", encoding="utf-8") as logf:
        def log(s):
            print(s)
            logf.write(s + "\n")
            logf.flush()

        def on_msg(msg, data):
            if msg["type"] != "send":
                return
            p = msg["payload"]
            if p.get("event") == "ssl_raw" and data:
                for kind, sid, val in h2.feed(p["ssl"], data):
                    key = (p["ssl"], sid)
                    if kind == "H":
                        auth = val.get(":authority", "")
                        path = val.get(":path", "")
                        method = val.get(":method", "")
                        if any(ext in path for ext in (".avif", ".webp", ".png", ".jpg", ".mp4")):
                            continue
                        streams[key] = f"{method} https://{auth}{path}"
                        log(f"\n=== [{method}] https://{auth}{path} (sid={sid}) ===")
                        for hk, hv in val.items():
                            if hk.startswith(":"):
                                continue
                            log(f"  {hk}: {hv}")
                    elif kind == "D":
                        ep = streams.get(key, f"sid={sid}")
                        if val.startswith(b"{") or b"phone" in val or b"otp" in val or b"password" in val or b"captcha" in val:
                            log(f"[BODY {ep}]\n{val.decode('utf-8', errors='replace')[:3000]}")

        sc = sess.create_script(JS_CODE)
        sc.on("message", on_msg)
        sc.load()
        log(f"Registration capture active for {duration}s...")
        time.sleep(duration)
        sess.detach()
        log("Capture finished.")


if __name__ == "__main__":
    main()

