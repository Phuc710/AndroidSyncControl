import os, re, zipfile

hits_smali = set()
pat_s = re.compile(r'"([^"\n]{4,100}(?:voucher|promo_code|save_voucher|claim_voucher)[^"\n]{0,40})"', re.I)

for root, _, files in os.walk(r"tools\gadget_patch\v386_decoded"):
    if "smali" not in root:
        continue
    for f in files:
        if not f.endswith(".smali"):
            continue
        txt = open(os.path.join(root, f), encoding="utf-8", errors="ignore").read()
        for m in pat_s.findall(txt):
            if "/" in m and " " not in m and not m.startswith("L"):
                hits_smali.add(m)

print(f"=== SMALI VOUCHER PATHS ({len(hits_smali)}) ===")
for h in sorted(hits_smali):
    print(" ", h)

hits_assets = set()
pat_a = re.compile(rb'[\x20-\x7e]{4,90}(?:voucher|promo_code|promotion)[\x20-\x7e]{0,40}', re.I)
with zipfile.ZipFile(r"tools\gadget_patch\splits_orig\base.apk") as z:
    for n in z.namelist():
        if n.startswith("assets/") and (n.endswith(".hbc") or n.endswith(".js") or n.endswith(".bundle")):
            data = z.read(n)
            for m in pat_a.findall(data):
                s = m.decode("ascii", errors="ignore")
                if "api/v" in s or "/voucher" in s:
                    hits_assets.add(s)

print(f"\n=== ASSETS/HBC VOUCHER APIS ({len(hits_assets)}) ===")
for h in sorted(hits_assets)[:60]:
    print(" ", h)
