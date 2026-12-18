"""
frida_deep_probe.py — Deep Native Telemetry Probe v2
Hooks:
1. __system_property_get (libc.so) -> all system properties read
2. openat + faccessat (libc.so) -> all /proc, /sys, /data, /sdcard, root/frida checks
3. uname (libc.so) -> kernel/arch fingerprinting
4. RegisterNatives (libart.so) -> every JNI method registered by Shopee native libs
5. SSL_write (libssl.so) -> HTTP/2 headers (x-sap-sec, x-sap-ri, af-ac-enc-sz-token) + JSON/text bodies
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
OUT    = rf"{ROOT}\analysis\deep_probe.log"

JS_CODE = r"""
"use strict";

// 1. __system_property_get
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

// 2. openat & faccessat
const seenPaths = new Set();
for (const fnName of ["openat", "faccessat", "__open_2"]) {
    const fn = Module.findGlobalExportByName(fnName);
    if (!fn) continue;
    const pathArgIdx = (fnName === "__open_2") ? 0 : 1;
    Interceptor.attach(fn, {
        onEnter(args) {
            try {
                const p = args[pathArgIdx].readUtf8String();
                if (!p) return;
                if (p.startsWith("/proc/") || p.startsWith("/sys/") ||
                    p.startsWith("/sdcard") || p.startsWith("/storage") ||
                    p.includes("su") || p.includes("magisk") || p.includes("frida") ||
                    p.includes("xposed") || p.includes("ssaid") || p.includes("build.prop") ||
                    p.includes("busybox") || p.includes("shpssdk") || p.includes("dre")) {
                    const key = fnName + ":" + p;
                    if (!seenPaths.has(key)) {
                        seenPaths.add(key);
                        send({ event: "file", op: fnName, path: p });
                    }
                }
            } catch (e) {}
        }
    });
}

// 3. uname
const unameFn = Module.findGlobalExportByName("uname");
let unameLogged = false;
if (unameFn) {
    Interceptor.attach(unameFn, {
        onEnter(args) { this.buf = args[0]; },
        onLeave(ret) {
            if (!unameLogged && ret.toInt32() === 0) {
                unameLogged = true;
                try {
                    send({
                        event: "uname",
                        sysname: this.buf.readUtf8String(),
                        release: this.buf.add(130).readUtf8String(),
                        machine: this.buf.add(260).readUtf8String()
                    });
                } catch (e) {}
            }
        }
    });
}

// 4. SSL_write HTTP/2 capture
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

send({ event: "probe_ready" });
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
                if b"{" in payload or b"shopee" in payload or b"device" in payload:
                    out.append(("D", sid, payload[:1500].decode("utf-8", errors="replace")))
        return out


def adb(*args):
    return subprocess.run([ADB, "-s", DEVICE] + list(args), capture_output=True, text=True).stdout.strip()


def main():
    duration = int(sys.argv[1]) if len(sys.argv) > 1 else 20
    os.makedirs(os.path.dirname(OUT), exist_ok=True)
    adb("forward", "tcp:27042", "tcp:27042")
    dev = frida.get_device_manager().add_remote_device("127.0.0.1:27042")
    sess = dev.attach("Gadget")

    props = {}
    files = []
    unames = []
    sap_secs = []
    apis = []
    bodies = []
    h2 = H2Parser()

    def on_msg(msg, data):
        if msg["type"] != "send":
            return
        p = msg["payload"]
        ev = p.get("event")
        if ev == "prop":
            props[p["key"]] = p["val"]
        elif ev == "file":
            files.append(f"{p['op']}: {p['path']}")
        elif ev == "uname":
            unames.append(p)
        elif ev == "ssl_raw" and data:
            for kind, sid, val in h2.feed(p["ssl"], data):
                if kind == "H":
                    url = f"{val.get(':method', '')} https://{val.get(':authority', '')}{val.get(':path', '')}"
                    apis.append(url)
                    if "x-sap-sec" in val:
                        sap_secs.append((url, val["x-sap-sec"]))
                elif kind == "D":
                    bodies.append(f"[sid={sid}] {val}")

    sc = sess.create_script(JS_CODE)
    sc.on("message", on_msg)
    sc.load()
    print(f"Deep probing v2 for {duration}s...")
    time.sleep(duration)
    sess.detach()

    with open(OUT, "w", encoding="utf-8") as f:
        f.write(f"=== SYSTEM PROPERTIES READ ({len(props)}) ===\n")
        for k, v in sorted(props.items()):
            f.write(f"  {k} = {v}\n")
        f.write(f"\n=== FILES ACCESSED ({len(set(files))}) ===\n")
        for fp in sorted(set(files)):
            f.write(f"  {fp}\n")
        f.write(f"\n=== UNAME ({len(unames)}) ===\n")
        for u in unames:
            f.write(f"  {u}\n")
        f.write(f"\n=== APIS ({len(apis)}) ===\n")
        for a in apis:
            f.write(f"  {a}\n")
        f.write(f"\n=== X-SAP-SEC CAPTURED ({len(sap_secs)}) ===\n")
        for u, s in sap_secs:
            f.write(f"  {u}\n    x-sap-sec: {s}\n")
        f.write(f"\n=== INTERESTING BODIES ({len(bodies)}) ===\n")
        for b in bodies[:40]:
            f.write(f"  {b}\n")

    print(f"Done! Props={len(props)}, Files={len(set(files))}, APIs={len(apis)}, x-sap-sec={len(sap_secs)}")
    print(f"Saved -> {OUT}")


if __name__ == "__main__":
    main()
