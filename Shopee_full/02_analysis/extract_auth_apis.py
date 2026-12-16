import os, re

pat = re.compile(r'"(/?api/v\d+/[^"\n]{3,90})"')
hits = set()
for root, _, files in os.walk(r"tools\gadget_patch\v386_decoded"):
    if ("biz\\user" not in root) and ("authentication" not in root) and ("account" not in root):
        continue
    for f in files:
        if not f.endswith(".smali"):
            continue
        txt = open(os.path.join(root, f), encoding="utf-8", errors="ignore").read()
        for m in pat.findall(txt):
            hits.add(m)

for h in sorted(hits):
    print("AUTH_API:", h)

