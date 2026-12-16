import zipfile, struct

dex = zipfile.ZipFile(r"tools\gadget_patch\splits_orig\split_dfpluginshopee7.apk").read("classes.dex")

def read_uleb128(buf, off):
    res, shift = 0, 0
    while True:
        b = buf[off]; off += 1
        res |= (b & 0x7f) << shift
        if not (b & 0x80):
            return res, off
        shift += 7

string_ids_size, string_ids_off = struct.unpack_from("<II", dex, 56)
type_ids_size, type_ids_off = struct.unpack_from("<II", dex, 64)
field_ids_size, field_ids_off = struct.unpack_from("<II", dex, 80)
method_ids_size, method_ids_off = struct.unpack_from("<II", dex, 88)
class_defs_size, class_defs_off = struct.unpack_from("<II", dex, 96)

strings = []
for i in range(string_ids_size):
    s_off = struct.unpack_from("<I", dex, string_ids_off + i * 4)[0]
    _, p = read_uleb128(dex, s_off)
    end = dex.index(b"\x00", p)
    strings.append(dex[p:end].decode("utf-8", errors="replace"))

types = [strings[struct.unpack_from("<I", dex, type_ids_off + i * 4)[0]] for i in range(type_ids_size)]

print("=== ANCHOR ENTITY / PUSHER / HEARTBEAT FIELDS ===")
for i in range(field_ids_size):
    cls_idx, type_idx, name_idx = struct.unpack_from("<HHI", dex, field_ids_off + i * 8)
    cname = types[cls_idx]
    if ("anchor/entity/" in cname or "urlmanager/" in cname or "anchor/heartbeat/" in cname or "CreateSession" in cname) and "$" not in cname:
        print(f"  {cname} -> {strings[name_idx]} : {types[type_idx]}")

print("\n=== HEARTBEAT & URLMANAGER METHODS ===")
for i in range(method_ids_size):
    cls_idx, proto_idx, name_idx = struct.unpack_from("<HHI", dex, method_ids_off + i * 8)
    cname = types[cls_idx]
    if "HeartbeatRepository" in cname or "urlmanager/" in cname or "SZLivePusherPresenter" in cname:
        mname = strings[name_idx]
        if not mname.startswith(("<", "access$")):
            print(f"  {cname} -> {mname}()")

