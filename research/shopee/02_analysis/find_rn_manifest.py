import os, re, zipfile

z = zipfile.ZipFile(r"tools\gadget_patch\splits_orig\base.apk")
print("=== ASSETS WITH MANIFEST/BUNDLE/RN ===")
for n in z.namelist():
    if n.startswith("assets/") and any(k in n.lower() for k in ("manifest", "bundle", "rn", "plugin", "voucher")):
        print(" ", n, z.getinfo(n).file_size)

base = r"tools\gadget_patch\v386_decoded"
hits = set()
pat = re.compile(r'"([^"\n]*(?:plugin\.7z|bundle\.7z|api/v[0-9]+/[^"\n]*rn[^"\n]*|api/v[0-9]+/[^"\n]*bundle[^"\n]*)[^"\n]*)"', re.I)
for r, _, fs in os.walk(base):
    if "smali" not in r:
        continue
    for f in fs:
        if not f.endswith(".smali"):
            continue
        txt = open(os.path.join(r, f), encoding="utf-8", errors="ignore").read()
        for m in pat.findall(txt):
            if " " not in m and len(m) < 160 and not m.startswith("L"):
                hits.add(m)
print("=== SMALI RN BUNDLE API HITS ===")
for h in sorted(hits):
    print(" ", h)

