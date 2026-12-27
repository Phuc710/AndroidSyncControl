import zipfile, struct

dex = zipfile.ZipFile(r"tools\gadget_patch\splits_orig\split_dfpluginshopee7.apk").read("classes.dex")

def uleb(buf, off):
    r = s = 0
    while True:
        b = buf[off]; off += 1
        r |= (b & 0x7f) << s
        if not (b & 0x80): return r, off
        s += 7

ss, so = struct.unpack_from("<II", dex, 56)
ts, to = struct.unpack_from("<II", dex, 64)
ps, po = struct.unpack_from("<II", dex, 72)
fs, fo = struct.unpack_from("<II", dex, 80)
ms, mo = struct.unpack_from("<II", dex, 88)
cs, co = struct.unpack_from("<II", dex, 96)

S = [dex[p:dex.index(b"\x00", p)].decode("utf-8", "replace") for i in range(ss) for _, p in [uleb(dex, struct.unpack_from("<I", dex, so + i * 4)[0])]]
T = [S[struct.unpack_from("<I", dex, to + i * 4)[0]] for i in range(ts)]
M = [struct.unpack_from("<HHI", dex, mo + i * 8) for i in range(ms)]

def proto_params(pidx):
    shorty_idx, ret_idx, params_off = struct.unpack_from("<III", dex, po + pidx * 12)
    if params_off == 0:
        return [], T[ret_idx]
    cnt = struct.unpack_from("<I", dex, params_off)[0]
    plist = [T[struct.unpack_from("<H", dex, params_off + 4 + k * 2)[0]] for k in range(cnt)]
    return plist, T[ret_idx]

def read_enc_val(off):
    b = dex[off]; off += 1
    vt = b & 0x1f; va = b >> 5
    if vt == 0x17:
        idx = int.from_bytes(dex[off:off+va+1], "little")
        return S[idx], off + va + 1
    if vt == 0x1c:
        cnt, off = uleb(dex, off)
        vals = []
        for _ in range(cnt):
            v, off = read_enc_val(off)
            vals.append(v)
        return vals, off
    if vt == 0x1d:
        tid, off = uleb(dex, off)
        cnt, off = uleb(dex, off)
        d = {}
        for _ in range(cnt):
            nid, off = uleb(dex, off)
            v, off = read_enc_val(off)
            d[S[nid]] = v
        return (T[tid], d), off
    if vt in (0x00, 0x02, 0x03, 0x04, 0x06):
        sz = va + 1
        return int.from_bytes(dex[off:off+sz], "little"), off + sz
    if vt == 0x1e: return None, off
    if vt == 0x1f: return bool(va), off
    return f"<vt={vt}>", off + va + 1

def read_ann_set(off):
    if off == 0: return []
    sz = struct.unpack_from("<I", dex, off)[0]
    res = []
    for j in range(sz):
        aoff = struct.unpack_from("<I", dex, off + 4 + j * 4)[0]
        tid, p = uleb(dex, aoff + 1)
        cnt, p = uleb(dex, p)
        d = {}
        for _ in range(cnt):
            nid, p = uleb(dex, p)
            v, p = read_enc_val(p)
            d[S[nid]] = v
        res.append((T[tid], d))
    return res

target_ifaces = {
    "Lcom/shopee/live/livestreaming/anchor/network/service/a;",
    "Lcom/shopee/live/livestreaming/anchor/heartbeat/f;",
    "Lcom/shopee/live/livestreaming/core/network/a;",
}

body_types = set()

for i in range(cs):
    c_idx, acc, sup, itf_off, src_idx, ann_off, data_off, static_off = struct.unpack_from("<IIIIIIII", dex, co + i * 32)
    cname = T[c_idx]
    if cname not in target_ifaces or ann_off == 0:
        continue
    c_ann, f_sz, m_sz, p_sz = struct.unpack_from("<IIII", dex, ann_off)
    print(f"\n=== {cname} ===")
    p = ann_off + 16 + f_sz * 8
    m_map = {}
    for _ in range(m_sz):
        mid, maoff = struct.unpack_from("<II", dex, p); p += 8
        anns = [(t, d) for t, d in read_ann_set(maoff) if "retrofit2/http" in t]
        plist, rtype = proto_params(M[mid][1])
        m_map[S[M[mid][2]]] = (anns, plist, rtype)
    p_map = {}
    for _ in range(p_sz):
        mid, rl_off = struct.unpack_from("<II", dex, p); p += 8
        cnt = struct.unpack_from("<I", dex, rl_off)[0]
        p_anns = []
        for k in range(cnt):
            asoff = struct.unpack_from("<I", dex, rl_off + 4 + k * 4)[0]
            p_anns.append([x for x in read_ann_set(asoff) if "retrofit2/http" in x[0]])
        p_map[S[M[mid][2]]] = p_anns

    for mname, (anns, plist, rtype) in sorted(m_map.items()):
        pa = p_map.get(mname, [])
        ep = str(anns)
        if cname == "Lcom/shopee/live/livestreaming/core/network/a;" and not any(k in ep for k in ("no_host", "report_quality", "play_url", "play_param", "end", "show", "message", "exit")):
            continue
        print(f"  {mname}(): {anns}")
        for idx, pt in enumerate(plist):
            ann_str = pa[idx] if idx < len(pa) else []
            print(f"    param[{idx}] {pt}  ann={ann_str}")
            if "com/shopee/live/" in pt:
                body_types.add(pt)

# Dump fields of all discovered body_types
print(f"\n=== BODY / ENTITY CLASS FIELDS ({len(body_types)}) ===")
fields_by_cls = {}
for i in range(fs):
    c, t, n = struct.unpack_from("<HHI", dex, fo + i * 8)
    fields_by_cls.setdefault(T[c], []).append((S[n], T[t]))

for bt in sorted(body_types):
    print(f"\n[{bt}]")
    for fn, ft in fields_by_cls.get(bt, []):
        print(f"  {fn} : {ft}")

