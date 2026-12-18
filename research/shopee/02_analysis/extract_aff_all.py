import os, re, zipfile

hits = set()
pat = re.compile(r'"([^"\n]{4,160}(?:affiliate|kol|gmv|commission|creator|leaderboard|top_sell|aff_)[^"\n]{0,60})"', re.I)

for base in (r"tools\gadget_patch\v386_decoded", r"tools\gadget_patch\df7_decoded"):
    for r, _, fs in os.walk(base):
        if "smali" not in r:
            continue
        for f in fs:
            if not f.endswith(".smali"):
                continue
            txt = open(os.path.join(r, f), encoding="utf-8", errors="ignore").read()
            for m in pat.findall(txt):
                if " " not in m and not m.startswith("L") and ("/" in m or "http" in m):
                    hits.add(m)

print(f"=== AFFILIATE / KOL / GMV / CREATOR PATHS ({len(hits)}) ===")
for h in sorted(hits):
    print(" ", h)

