import os, re

base = r"tools\gadget_patch\v386_decoded"
sessions = set()
live_dirs = set()
pat = re.compile(r'"([^"\n]*session/[^"\n]*)"')

for root, _, files in os.walk(base):
    r_unix = root.replace("\\", "/")
    if "com/shopee/live" in r_unix:
        live_dirs.add(r_unix.split("v386_decoded/")[-1])
    if "smali" not in r_unix:
        continue
    for f in files:
        if not f.endswith(".smali"):
            continue
        txt = open(os.path.join(root, f), encoding="utf-8", errors="ignore").read()
        for m in pat.findall(txt):
            if " " not in m and len(m) < 140 and not m.startswith("L"):
                sessions.add(m)

print(f"=== COM/SHOPEE/LIVE DIRS ({len(live_dirs)}) ===")
for d in sorted(live_dirs)[:50]:
    print(" ", d)

print(f"\n=== ALL session/ STRINGS ({len(sessions)}) ===")
for s in sorted(sessions):
    print(" ", s)
