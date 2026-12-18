import os, re

base = r"tools\gadget_patch\df7_decoded\smali"

# 1. Check heartbeat interval in anchor/heartbeat/h.smali
hb_h = os.path.join(base, r"com\shopee\live\livestreaming\anchor\heartbeat\h.smali")
if os.path.exists(hb_h):
    txt = open(hb_h, encoding="utf-8", errors="ignore").read()
    print("=== HEARTBEAT h.smali CONSTANTS & CALLS ===")
    for m in re.findall(r'(?:const(?:/16|/high16|/wide16|/wide32)?\s+[vp]\d+,\s*0x[0-9a-f]+|const-string\s+[vp]\d+,\s*"[^"]+"|invoke-\S+\s+\{[^\}]+\},\s*L[^\n]+)', txt):
        if any(k in m for k in ("0x", "heartbeat", "schedule", "postDelayed", "interval", "Repository")):
            print(" ", m)

# 2. Find all callers of anchor/network/service/a;->* and core/network/a;->s / J
targets = [
    "anchor/network/service/a;->b(",
    "anchor/network/service/a;->c(",
    "anchor/network/service/a;->d(",
    "anchor/network/service/a;->e(",
    "anchor/network/service/a;->f(",
    "anchor/network/service/a;->i(",
    "anchor/network/service/a;->k(",
    "anchor/network/service/a;->l(",
    "anchor/network/service/a;->o(",
    "anchor/network/service/a;->p(",
    "core/network/a;->s(",
    "core/network/a;->J(",
]

print("\n=== CALLERS & JSON KEYS ===")
for root, _, files in os.walk(base):
    for f in files:
        if not f.endswith(".smali"):
            continue
        p = os.path.join(root, f)
        txt = open(p, encoding="utf-8", errors="ignore").read()
        matched = [t for t in targets if t in txt]
        if matched:
            rel = os.path.relpath(p, base)
            keys = sorted(set(re.findall(r'const-string\s+[vp]\d+,\s*"([a-zA-Z0-9_]{2,40})"', txt)))
            # filter out common noise
            keys = [k for k in keys if k not in ("TAG", "UTF", "json", "http", "https", "true", "false", "null") and not k.startswith("Live")]
            print(f"\n[{rel}] calls={matched}")
            print(f"  strings={keys[:50]}")

