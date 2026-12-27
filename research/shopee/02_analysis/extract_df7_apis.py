import zipfile, re

data = zipfile.ZipFile(r"tools\gadget_patch\splits_orig\split_dfpluginshopee7.apk").read("classes.dex")

apis = set()
for m in re.finditer(rb'(?:https?://[^\x00-\x1f"\' ]+/)?/?(?:api/v[0-9]+|dataapi|apmapi|sdkapi)/[a-zA-Z0-9_/\-\{\}\?=:&\.]+', data):
    s = m.group(0).decode("ascii", errors="ignore")
    apis.add(s)

print(f"=== CLEAN API ENDPOINTS IN dfpluginshopee7 ({len(apis)}) ===")
for a in sorted(apis):
    print(" ", a)

