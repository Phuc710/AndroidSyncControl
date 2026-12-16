import os, re

base = r"tools\gadget_patch\v386_decoded"
hits = set()
pat = re.compile(r'"([^"\n]*(?:api/v[0-9]+/(?:checkout|cart|order|voucher|coin|payment|buyer|shop|item|pdp|search|flash_sale|recommendation|account|user)/[^"\n]*))"', re.I)

for r, _, fs in os.walk(base):
    if "smali" not in r:
        continue
    for f in fs:
        if not f.endswith(".smali"):
            continue
        txt = open(os.path.join(r, f), encoding="utf-8", errors="ignore").read()
        for m in pat.findall(txt):
            if " " not in m and len(m) < 150 and not m.startswith("L"):
                hits.add(m)

print(f"CORE_NATIVE_APIS={len(hits)}")
for h in sorted(hits):
    print(" ", h)

