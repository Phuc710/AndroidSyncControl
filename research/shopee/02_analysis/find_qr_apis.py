import os, re
base = r"tools\gadget_patch\v386_decoded"
hits = set()
pat = re.compile(r'"([^"\n]*(?:qrcode|qr_code|login_by_qr|qr_login)[^"\n]*)"', re.I)
for r, _, fs in os.walk(base):
    if "smali" not in r: continue
    for f in fs:
        if not f.endswith(".smali"): continue
        txt = open(os.path.join(r, f), encoding="utf-8", errors="ignore").read()
        for m in pat.findall(txt):
            if " " not in m and len(m) < 120:
                hits.add(m)
for h in sorted(hits):
    print(" ", h)

