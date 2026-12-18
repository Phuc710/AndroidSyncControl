import zipfile, struct, re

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
proto_ids_size, proto_ids_off = struct.unpack_from("<II", dex, 72)
field_ids_size, field_ids_off = struct.unpack_from("<II", dex, 80)
method_ids_size, method_ids_off = struct.unpack_from("<II", dex, 88)
class_defs_size, class_defs_off = struct.unpack_from("<II", dex, 96)

strings = []
for i in range(string_ids_size):
    s_off = struct.unpack_from("<I", dex, string_ids_off + i * 4)[0]
    ulen, p = read_uleb128(dex, s_off)
    end = dex.index(b"\x00", p)
    strings.append(dex[p:end].decode("utf-8", errors="replace"))

types = [strings[struct.unpack_from("<I", dex, type_ids_off + i * 4)[0]] for i in range(type_ids_size)]

print(f"DEX loaded: {len(strings)} strings, {class_defs_size} classes")

# Find all classes related to heartbeat, pusher, session, live, coin, reward
target_classes = []
for i in range(class_defs_size):
    c_idx, acc, sup, itf_off, src_idx, ann_off, data_off, static_off = struct.unpack_from("<IIIIIIII", dex, class_defs_off + i * 32)
    cname = types[c_idx]
    if any(k in cname.lower() for k in ("heartbeat", "pusher", "pushurl", "pushparam", "nohost", "livetype", "createsession", "startlive", "coins", "reward")):
        target_classes.append((cname, acc, data_off, ann_off))

print(f"\n=== TARGET CLASSES ({len(target_classes)}) ===")
for cname, acc, data_off, ann_off in sorted(target_classes):
    print(f"  {cname} (acc=0x{acc:x})")

# Map fields of Heartbeat / PushUrl / PushParam / LiveSession entities
print("\n=== FIELDS OF KEY ENTITIES ===")
for i in range(field_ids_size):
    cls_idx, type_idx, name_idx = struct.unpack_from("<HHI", dex, field_ids_off + i * 8)
    cname = types[cls_idx]
    if any(k in cname.lower() for k in ("heartbeat", "pushurl", "pushparam", "nohost", "sessioncreate", "startlive", "createsession")):
        print(f"  {cname} -> {strings[name_idx]} : {types[type_idx]}")

