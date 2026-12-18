import os, re, shutil

print("7z:", shutil.which("7z"))
try:
    import py7zr
    print("py7zr: installed")
except ImportError:
    print("py7zr: NOT installed")

base = r"tools\gadget_patch\v386_decoded"
hits = set()
pat = re.compile(r'"([^"\n]*(?:shopee-rn-live|bundle_configs|api/v4/rn|rn_bundle)[^"\n]*)"', re.I)
for r, _, fs in os.walk(base):
    if "smali" not in r:
        continue
    for f in fs:
        if not f.endswith(".smali"):
            continue
        txt = open(os.path.join(r, f), encoding="utf-8", errors="ignore").read()
        for m in pat.findall(txt):
            if " " not in m and len(m) < 160:
                hits.add(m)

print("RN_MANIFEST_HITS:", len(hits))
for h in sorted(hits):
    print(" ", h)

