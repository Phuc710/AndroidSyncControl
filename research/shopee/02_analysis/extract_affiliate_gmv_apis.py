import os, re, zipfile

hits_api = set()
hits_rn = set()
hits_kw = set()

pat_api = re.compile(r'"([^"\n]*(?:api/v[0-9]+/|/v[0-9]+/)[^"\n]*)"', re.I)
pat_rn = re.compile(r'"([^"\n]*@shopee-rn/[^"\n]*(?:aff|kol|creator|gmv|comm|rank|live|video|product)[^"\n]*)"', re.I)
kw = ("affiliate", "kol", "creator", "gmv", "commission", "comm_rate", "top_selling", "ranking", "best_seller", "aff_")

for base in (r"tools\gadget_patch\v386_decoded", r"tools\gadget_patch\df7_decoded"):
    for r, _, fs in os.walk(base):
        if "smali" not in r:
            continue
        for f in fs:
            if not f.endswith(".smali"):
                continue
            txt = open(os.path.join(r, f), encoding="utf-8", errors="ignore").read()
            tlow = txt.lower()
            if not any(k in tlow for k in kw):
                continue
            for m in pat_api.findall(txt):
                if " " not in m and len(m) < 160 and any(k in m.lower() for k in ("aff", "kol", "creator", "gmv", "comm", "rank", "top", "item", "shop", "earn", "reward")):
                    hits_api.add(m)
            for m in pat_rn.findall(txt):
                if " " not in m and len(m) < 160:
                    hits_rn.add(m)

print(f"=== AFFILIATE / KOL / GMV APIS ({len(hits_api)}) ===")
for h in sorted(hits_api):
    print(" ", h)

print(f"\n=== AFFILIATE / CREATOR RN ROUTES ({len(hits_rn)}) ===")
for h in sorted(hits_rn):
    print(" ", h)

