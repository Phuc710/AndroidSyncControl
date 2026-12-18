"""
frida_native_capture.py — Pure native Frida HTTP/2 + HPACK + MINT/SHP native capture
Hooks SSL_write in libssl.so (and any loaded SSL libs) with raw binary framing,
decodes HTTP/2 HEADERS frames via hpack.Decoder per SSL* stream, and logs:
- Full URLs, Methods, x-sap-sec, af-ac-enc-dat, x-shopee-*, Cookie, User-Agent
- Exports of libshpssdk.so & libGXAnalyzeDREAndroid.so
"""
import frida
import hpack
import os
import struct
import subprocess
import sys
import time
from collections import defaultdict

ROOT   = r"c:\Users\KAI\Desktop\ROOT_Shopee"
ADB    = rf"{ROOT}\tools\android\adb\adb.exe"
DEVICE = "R9HR6046KPB"
OUTLOG = rf"{ROOT}\analysis\live_capture.log"

JS_CODE = r"""
"use strict";

function tryHookSSL(mod) {
    const exp = mod.findExportByName("SSL_write");
    if (!exp) return false;
    send({ event: "hooked_ssl", module: mod.name, addr: exp.toString() });
    Interceptor.attach(exp, {
        onEnter(args) {
            try {
                const sslPtr = args[0].toString();
                const len = args[2].toInt32();
                if (len <= 0 || len > 131072) return;
                const data = args[1].readByteArray(len);
                send({ event: "ssl_raw", ssl: sslPtr, len: len }, data);
            } catch (e) {}
        }
    });
    return true;
}

const hookedMods = new Set();
for (const m of Process.enumerateModules()) {
    if (/ssl|cronet|tnet|boring/i.test(m.name) && !hookedMods.has(m.name)) {
        if (tryHookSSL(m)) hookedMods.add(m.name);
    }
}

// Inspect libshpssdk.so and libGXAnalyzeDREAndroid.so exports if loaded
for (const target of ["libshpssdk.so", "libGXAnalyzeDREAndroid.so", "libNornTarget.so"]) {
    const m = Process.findModuleByName(target);
    if (m) {
        const exps = m.enumerateExports().map(e => e.name).slice(0, 30);
        send({ event: "sec_module", name: target, base: m.base.toString(), exports: exps });
    }
}

send({ event: "ready", hooked: Array.from(hookedMods) });
"""


class H2StreamParser:
    def __init__(self):
        self.bufs = defaultdict(bytearray)
        self.decoders = defaultdict(hpack.Decoder)
        self.is_h2 = {}

    def feed(self, ssl_ptr, data: bytes):
        results = []
        buf = self.bufs[ssl_ptr]
        buf.extend(data)

        if ssl_ptr not in self.is_h2:
            if buf.startswith(b"PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"):
                self.is_h2[ssl_ptr] = True
                del buf[:24]
            elif len(buf) >= 4 and (buf[:4] in (b"GET ", b"POST", b"PUT ", b"HEAD", b"DELE", b"OPTI")):
                self.is_h2[ssl_ptr] = False
                txt = bytes(buf).decode("utf-8", errors="replace")
                buf.clear()
                results.append(("HTTP/1.x", txt))
                return results
            elif len(buf) >= 9:
                # Mid-stream HTTP/2 connection (already past preface)
                self.is_h2[ssl_ptr] = True
            else:
                return results

        if not self.is_h2.get(ssl_ptr, False):
            if len(buf) > 0:
                txt = bytes(buf).decode("utf-8", errors="replace")
                buf.clear()
                results.append(("HTTP/1.x", txt))
            return results

        # Parse HTTP/2 frames: 3-byte length, 1-byte type, 1-byte flags, 4-byte stream_id
        while len(buf) >= 9:
            frame_len = (buf[0] << 16) | (buf[1] << 8) | buf[2]
            ftype = buf[3]
            flags = buf[4]
            stream_id = struct.unpack(">I", buf[5:9])[0] & 0x7FFFFFFF
            if frame_len > 1048576:
                # Out of sync (mid-frame attach) — reset buffer
                buf.clear()
                break
            if len(buf) < 9 + frame_len:
                break
            payload = bytes(buf[9:9 + frame_len])
            del buf[:9 + frame_len]

            if ftype == 1:  # HEADERS
                offset = 0
                if flags & 0x08:  # PADDED
                    pad_len = payload[0]
                    offset += 1
                    payload = payload[offset:len(payload) - pad_len] if pad_len < len(payload) else b""
                if flags & 0x20:  # PRIORITY
                    payload = payload[5:]
                try:
                    headers = self.decoders[ssl_ptr].decode(payload)
                    results.append(("H2_HEADERS", stream_id, headers))
                except Exception as e:
                    results.append(("H2_ERR", stream_id, str(e)))
            elif ftype == 0:  # DATA
                if any(k in payload for k in (b"{", b"shopee", b"device", b"token")):
                    results.append(("H2_DATA", stream_id, payload[:1000].decode("utf-8", errors="replace")))
        return results


def adb(*args):
    return subprocess.run([ADB, "-s", DEVICE] + list(args),
                          capture_output=True, text=True).stdout.strip()


def main():
    duration = int(sys.argv[1]) if len(sys.argv) > 1 else 25
    os.makedirs(os.path.dirname(OUTLOG), exist_ok=True)
    adb("forward", "tcp:27042", "tcp:27042")

    dev = frida.get_device_manager().add_remote_device("127.0.0.1:27042")
    sess = dev.attach("Gadget")

    parser = H2StreamParser()
    req_count = 0
    sap_sec_samples = []

    with open(OUTLOG, "w", encoding="utf-8") as logf:
        def log(s):
            print(s)
            logf.write(s + "\n")
            logf.flush()

        def on_msg(msg, data):
            nonlocal req_count
            if msg["type"] != "send":
                log(f"[ERR] {msg}")
                return
            p = msg["payload"]
            ev = p.get("event")
            if ev == "ssl_raw" and data:
                for item in parser.feed(p["ssl"], data):
                    if item[0] == "H2_HEADERS":
                        _, sid, hdrs = item
                        req_count += 1
                        hdr_dict = {k.lower() if isinstance(k, str) else k.decode(): (v if isinstance(v, str) else v.decode(errors='replace')) for k, v in hdrs}
                        path = hdr_dict.get(":path", "")
                        auth = hdr_dict.get(":authority", "")
                        method = hdr_dict.get(":method", "")
                        log(f"\n[H2 #{req_count} sid={sid}] {method} https://{auth}{path}")
                        for k, v in hdr_dict.items():
                            if any(x in k for x in ("sap", "af-", "shopee", "device", "cookie", "csrf", "user-agent", "x-")):
                                log(f"  {k}: {v[:200]}{'...' if len(v) > 200 else ''}")
                                if "x-sap-sec" in k:
                                    sap_sec_samples.append((auth + path, v))
                    elif item[0] == "HTTP/1.x":
                        req_count += 1
                        log(f"\n[HTTP1 #{req_count}]\n{item[1][:1500]}")
                    elif item[0] == "H2_DATA":
                        log(f"[H2_DATA sid={item[1]}] {item[2][:500]}")
            else:
                log(f"[FRIDA] {p}")

        sc = sess.create_script(JS_CODE)
        sc.on("message", on_msg)
        sc.load()
        log(f"Capturing for {duration}s... (logs -> {OUTLOG})")
        time.sleep(duration)
        sess.detach()
        log(f"\nDone. Decoded {req_count} requests, {len(sap_sec_samples)} x-sap-sec headers.")


if __name__ == "__main__":
    main()
