"""Pure-native Frida SSL_write/SSL_read + HTTP/2 HPACK & HTTP/1.1 capture -> JSONL."""
import argparse
import json
import time
import zlib
import frida
import hpack

FRIDA_JS = r"""
function hookLib(libName) {
    var mod = Process.findModuleByName(libName);
    if (!mod) return false;
    var w = mod.findExportByName("SSL_write");
    var r = mod.findExportByName("SSL_read");
    if (w) {
        Interceptor.attach(w, {
            onEnter: function(args) {
                var n = args[2].toInt32();
                if (n > 0 && n < 1048576) {
                    send({dir: "out", ssl: args[0].toString()}, args[1].readByteArray(n));
                }
            }
        });
    }
    if (r) {
        Interceptor.attach(r, {
            onEnter: function(args) { this.ssl = args[0].toString(); this.buf = args[1]; },
            onLeave: function(retval) {
                var n = retval.toInt32();
                if (n > 0 && n < 1048576) {
                    send({dir: "in", ssl: this.ssl}, this.buf.readByteArray(n));
                }
            }
        });
    }
    return !!(w || r);
}
if (!hookLib("libssl.so")) {
    Process.enumerateModules().forEach(function(m) {
        if (m.name.indexOf("ssl") !== -1 || m.name.indexOf("cronet") !== -1) hookLib(m.name);
    });
}
"""


class H2StreamParser:
    H2_PREFACE = b"PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"

    def __init__(self, out_file: str):
        self.out_fp = open(out_file, "a", encoding="utf-8")
        self.buffers = {}
        self.decoders = {}
        self.streams = {}

    def feed(self, ssl_ptr: str, direction: str, data: bytes):
        key = (ssl_ptr, direction)
        buf = self.buffers.get(key, b"") + data
        if buf.startswith(self.H2_PREFACE):
            buf = buf[len(self.H2_PREFACE):]

        if buf[:4] in (b"GET ", b"POST", b"PUT ", b"DELE", b"HTTP"):
            text = buf.decode("utf-8", errors="replace")
            self._emit({"ts": time.time(), "proto": "h1", "dir": direction, "raw": text[:4000]})
            self.buffers[key] = b""
            return

        dec = self.decoders.setdefault(key, hpack.Decoder())
        while len(buf) >= 9:
            length = int.from_bytes(buf[0:3], "big")
            ftype, flags = buf[3], buf[4]
            sid = int.from_bytes(buf[5:9], "big") & 0x7FFFFFFF
            if len(buf) < 9 + length:
                break
            payload = buf[9:9 + length]
            buf = buf[9 + length:]
            self._handle_frame(ssl_ptr, direction, dec, ftype, flags, sid, payload)
        self.buffers[key] = buf

    def _handle_frame(self, ssl_ptr, direction, dec, ftype, flags, sid, payload):
        skey = (ssl_ptr, sid)
        st = self.streams.setdefault(skey, {"req_headers": {}, "req_body": b"", "res_headers": {}, "res_body": b""})
        if ftype == 0x1:  # HEADERS
            try:
                hdrs = dict(dec.decode(payload))
            except Exception:
                return
            if direction == "out":
                st["req_headers"] = hdrs
            else:
                st["res_headers"] = hdrs
        elif ftype == 0x0:  # DATA
            if direction == "out":
                st["req_body"] += payload
            else:
                st["res_body"] += payload
        if flags & 0x1:  # END_STREAM
            if direction == "in" and st["req_headers"]:
                self._emit_stream(st)
                self.streams.pop(skey, None)

    def _emit_stream(self, st):
        rh = st["req_headers"]
        sh = st["res_headers"]
        body_out = st["req_body"]
        body_in = st["res_body"]
        if sh.get("content-encoding") == "gzip" and body_in:
            try:
                body_in = zlib.decompress(body_in, 16 + zlib.MAX_WBITS)
            except Exception:
                pass
        rec = {
            "ts": time.time(),
            "proto": "h2",
            "method": rh.get(":method", ""),
            "base_url": f"{rh.get(':scheme', 'https')}://{rh.get(':authority', '')}",
            "path": rh.get(":path", ""),
            "req_headers": {k: v for k, v in rh.items() if not k.startswith(":")},
            "req_body": body_out.decode("utf-8", errors="replace")[:4000],
            "status": sh.get(":status", ""),
            "res_body": body_in.decode("utf-8", errors="replace")[:4000],
            "evidence_sources": ["live_h2"],
        }
        self._emit(rec)

    def _emit(self, obj: dict):
        self.out_fp.write(json.dumps(obj, ensure_ascii=False) + "\n")
        self.out_fp.flush()


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--host", default="127.0.0.1:27042")
    ap.add_argument("--target", default="Gadget")
    ap.add_argument("--out", default="analysis/raw_capture.jsonl")
    args = ap.parse_args()

    parser = H2StreamParser(args.out)
    dev = frida.get_device_manager().add_remote_device(args.host)
    sess = dev.attach(args.target)
    script = sess.create_script(FRIDA_JS)
    script.on("message", lambda msg, data: parser.feed(msg["payload"]["ssl"], msg["payload"]["dir"], data) if msg["type"] == "send" and data else None)
    script.load()
    print(f"[+] Capturing HTTP/2 + HTTP/1.1 -> {args.out} (Ctrl+C to stop)")
    try:
        while True:
            time.sleep(1)
    except KeyboardInterrupt:
        pass


if __name__ == "__main__":
    main()

