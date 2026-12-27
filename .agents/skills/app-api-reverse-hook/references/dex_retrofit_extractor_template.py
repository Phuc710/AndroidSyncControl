"""Extract Retrofit HTTP endpoints and Entity fields directly from Android classes.dex -> JSON."""
import argparse
import json
import struct
import zipfile

HTTP_MAP = {
    "Lretrofit2/http/GET;": "GET",
    "Lretrofit2/http/POST;": "POST",
    "Lretrofit2/http/PUT;": "PUT",
    "Lretrofit2/http/DELETE;": "DELETE",
    "Lretrofit2/http/PATCH;": "PATCH",
    "Lretrofit2/http/HEAD;": "HEAD",
    "Lretrofit2/http/HTTP;": "HTTP",
    "Lretrofit2/http/f;": "GET",
    "Lretrofit2/http/o;": "POST",
    "Lretrofit2/http/p;": "PUT",
    "Lretrofit2/http/b;": "DELETE",
    "Lretrofit2/http/n;": "PATCH",
    "Lretrofit2/http/h;": "HTTP",
}


def uleb128(buf: bytes, off: int):
    res, shift = 0, 0
    while True:
        b = buf[off]
        off += 1
        res |= (b & 0x7F) << shift
        if not (b & 0x80):
            return res, off
        shift += 7


def extract_from_dex(dex: bytes) -> list:
    ss, so = struct.unpack_from("<II", dex, 56)
    ts, to = struct.unpack_from("<II", dex, 64)
    ps, po = struct.unpack_from("<II", dex, 72)
    ms, mo = struct.unpack_from("<II", dex, 88)
    cs, co = struct.unpack_from("<II", dex, 96)

    strings = [
        dex[p:dex.index(b"\x00", p)].decode("utf-8", "replace")
        for i in range(ss)
        for _, p in [uleb128(dex, struct.unpack_from("<I", dex, so + i * 4)[0])]
    ]
    types = [strings[struct.unpack_from("<I", dex, to + i * 4)[0]] for i in range(ts)]
    methods = [struct.unpack_from("<HHI", dex, mo + i * 8) for i in range(ms)]

    def read_enc_val(off):
        b = dex[off]
        off += 1
        vt, va = b & 0x1F, b >> 5
        if vt == 0x17:
            return strings[int.from_bytes(dex[off:off + va + 1], "little")], off + va + 1
        if vt == 0x1C:
            cnt, off = uleb128(dex, off)
            vals = []
            for _ in range(cnt):
                v, off = read_enc_val(off)
                vals.append(v)
            return vals, off
        if vt == 0x1D:
            tid, off = uleb128(dex, off)
            cnt, off = uleb128(dex, off)
            d = {}
            for _ in range(cnt):
                nid, off = uleb128(dex, off)
                v, off = read_enc_val(off)
                d[strings[nid]] = v
            return (types[tid], d), off
        if vt in (0x00, 0x02, 0x03, 0x04, 0x06):
            return int.from_bytes(dex[off:off + va + 1], "little"), off + va + 1
        if vt == 0x1E:
            return None, off
        if vt == 0x1F:
            return bool(va), off
        return None, off + va + 1

    def read_ann_set(off):
        if off == 0:
            return []
        sz = struct.unpack_from("<I", dex, off)[0]
        res = []
        for j in range(sz):
            aoff = struct.unpack_from("<I", dex, off + 4 + j * 4)[0]
            tid, p = uleb128(dex, aoff + 1)
            cnt, p = uleb128(dex, p)
            d = {}
            for _ in range(cnt):
                nid, p = uleb128(dex, p)
                v, p = read_enc_val(p)
                d[strings[nid]] = v
            res.append((types[tid], d))
        return res

    endpoints = []
    for i in range(cs):
        c_idx, _, _, _, _, ann_off, _, _ = struct.unpack_from("<IIIIIIII", dex, co + i * 32)
        if ann_off == 0:
            continue
        _, f_sz, m_sz, _ = struct.unpack_from("<IIII", dex, ann_off)
        p = ann_off + 16 + f_sz * 8
        for _ in range(m_sz):
            mid, maoff = struct.unpack_from("<II", dex, p)
            p += 8
            for atype, adata in read_ann_set(maoff):
                if atype in HTTP_MAP:
                    endpoints.append({
                        "class": types[c_idx],
                        "method": HTTP_MAP[atype] if atype != "Lretrofit2/http/HTTP;" else adata.get("method", "HTTP"),
                        "path": adata.get("value") or adata.get("path", ""),
                        "java_method": strings[methods[mid][2]],
                        "evidence_sources": ["dex_retrofit"],
                        "verified": False,
                    })
    return endpoints


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--apk", required=True)
    ap.add_argument("--out", default="analysis/static_dex_apis.json")
    args = ap.parse_args()

    all_eps = []
    with zipfile.ZipFile(args.apk) as z:
        for name in z.namelist():
            if name.endswith(".dex"):
                all_eps.extend(extract_from_dex(z.read(name)))

    with open(args.out, "w", encoding="utf-8") as f:
        json.dump({"count": len(all_eps), "endpoints": all_eps}, f, indent=2, ensure_ascii=False)
    print(f"[+] Extracted {len(all_eps)} Retrofit endpoints -> {args.out}")


if __name__ == "__main__":
    main()

