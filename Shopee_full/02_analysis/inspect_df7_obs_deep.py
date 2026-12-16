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
fs, fo = struct.unpack_from("<II", dex, 80)
ms, mo = struct.unpack_from("<II", dex, 88)
cs, co = struct.unpack_from("<II", dex, 96)

S = [dex[p:dex.index(b"\x00", p)].decode("utf-8", "replace") for i in range(ss) for _, p in [uleb(dex, struct.unpack_from("<I", dex, so + i * 4)[0])]]
T = [S[struct.unpack_from("<I", dex, to + i * 4)[0]] for i in range(ts)]
M = [struct.unpack_from("<HHI", dex, mo + i * 8) for i in range(ms)]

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

print("=== ALL RETROFIT INTERFACES WITH /h, pause, no_host, session, coin ===")
for i in range(cs):
    c_idx, acc, sup, itf_off, src_idx, ann_off, data_off, static_off = struct.unpack_from("<IIIIIIII", dex, co + i * 32)
    if ann_off == 0: continue
    c_ann, f_sz, m_sz, p_sz = struct.unpack_from("<IIII", dex, ann_off)
    if m_sz == 0: continue
    cname = T[c_idx]
    p = ann_off + 16 + f_sz * 8
    matched = []
    for _ in range(m_sz):
        mid, maoff = struct.unpack_from("<II", dex, p); p += 8
        anns = read_ann_set(maoff)
        http_anns = [(t, d) for t, d in anns if "retrofit2/http" in t]
        if http_anns and any(k in str(http_anns) for k in ("/h", "no_host", "pause", "coin/", "exit", "joinv2", "play_url")):
            matched.append((S[M[mid][2]], http_anns))
    params_map = {}
    for _ in range(p_sz):
        mid, rl_off = struct.unpack_from("<II", dex, p); p += 8
        cnt = struct.unpack_from("<I", dex, rl_off)[0]
        p_anns = []
        for k in range(cnt):
            asoff = struct.unpack_from("<I", dex, rl_off + 4 + k * 4)[0]
            p_anns.append([x for x in read_ann_set(asoff) if "retrofit2/http" in x[0]])
        params_map[S[M[mid][2]]] = p_anns
    if matched:
        print(f"\n[{cname}]")
        for mname, ha in matched:
            print(f"  {mname}(): {ha} | params={params_map.get(mname)}")

print("\n=== REQUEST / PUSH / LIVE / HEARTBEAT ENTITY FIELDS ===")
for i in range(fs):
    c, t, n = struct.unpack_from("<HHI", dex, fo + i * 8)
    cn = T[c]
    if "$" in cn: continue
    if any(k in cn for k in ("StartLive", "UpdateLive", "Heartbeat", "PushUrl", "PushAddr", "LiveType", "NoHost")) and "com/shopee/live/" in cn:
        print(f"  {cn} -> {S[n]} : {T[t]}")

