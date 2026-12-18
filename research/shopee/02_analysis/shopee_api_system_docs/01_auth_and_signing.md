# 01 — Auth & Native Signing Mechanisms

## Header: `X-Livestreaming-Auth`
- **Library:** `libshopeeaegis.so`
- **Unidbg Verified:** `True`
- **Canonical Format:**
```
ls_android_v1_10001_{ts_sec}_{UUID}\n{METHOD}\n{encodedPath}\n{body_hash_titanium_hex}\n{encodedQuery.lower()}
```

## Header: `x-sap-ri / x-sap-sec / af-ac-enc-sz-token`
- **Library:** `libshpssdk.so`
- **Unidbg Verified:** `False`
- **Canonical Format:**
```
Sinh động per-request cho toàn bộ API mall.shopee.vn
```
