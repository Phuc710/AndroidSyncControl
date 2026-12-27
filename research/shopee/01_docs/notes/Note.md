# Shopee Android — Senior RE & Tracking Analysis
## FINAL REPORT — Evidence-Based

> **Analyst:** Principal Android RE / Mobile Security Research  
> **APK:** `shopee_base_original.apk` (v3.85.27)  
> **SHA-256:** `d4c61870572fae57616ee42359862fcca725e5aca156b2c078f56c1ba12e95cd`  
> **Date:** 2026-11-25  
> **Device:** SM-A025F (R9HR6046KPB) · Android 11 · API 30 · armeabi-v7a

---

## 1. Executive Summary

Shopee thu thập **ít nhất 20 loại tín hiệu tracking** trải trên 103,487 smali files. Hệ thống rủi ro (MINT Risk Engine) xây dựng profile thiết bị từ **6 lớp tín hiệu độc lập**, tạo cross-layer fingerprint không thể xóa chỉ bằng 1 vector. Bypass thành công cần reset đồng thời tất cả lớp.

---

## 2. APK Identity

| Field | Value |
|-------|-------|
| Package | `com.shopee.vn` |
| Version | `3.85.27` |
| SHA-256 | `d4c618...e95cd` |
| Size | 70.57 MB |
| DEX count | 16 files (78.69 MB uncompressed) |
| Smali files | 103,487 |
| Assets | 370 files |

---

## 3. Application Architecture

```mermaid
flowchart TD
    A["ShopeeApplication_ (Application Class)"] --> B["ContentProviders (init before onCreate)"]
    A --> C["ShopeeApplication.onCreate()"]
    C --> D["UtilsValveRegister — SDK init chain"]
    D --> E["AppsFlyer SDK"]
    D --> F["Firebase Analytics + Messaging"]
    D --> G["Shopee Tracker (com/shopee/shopeetracker)"]
    D --> H["Risk Engine — MINT"]
    H --> I["Device ID Collector"]
    H --> J["Behavioral Engine"]
    H --> K["Network Fingerprint"]
    I --> L["x-sap-sec header builder"]
    J --> L
    K --> L
    L --> M["HTTPS POST to Shopee servers"]
```

---

## 4. SDK Inventory (Evidence-Based)

| SDK | Namespace Evidence | Category | Confidence |
|-----|--------------------|----------|------------|
| **Shopee Core** | `com/shopee/app` (25,651 files) | Application Core | HIGH |
| **Shopee Tracker** | `com/shopee/shopeetracker` (300 files) | Proprietary Analytics | HIGH |
| **AppsFlyer** | `com/appsflyer/internal` (423 files) | Attribution/Analytics | HIGH |
| **Firebase** | `com/google/firebase` (580 files) | Analytics + Push | HIGH |
| **React Native (Facebook)** | `com/facebook/react` (1,381 files) | UI Framework | HIGH |
| **Huawei HMS** | `com/huawei/hms` (832 files) | Platform Services | HIGH |
| **RxJava** | `io/reactivex/internal` (628 files) | Async | HIGH |
| **WorkManager** | `androidx/work/impl` (253 files) | Background Exec | HIGH |
| **Alibaba FastJSON** | `com/alibaba/fastjson` (300 files) | Serialization | MEDIUM |
| **Garena/SEA** | `com/garena/reactpush` (259 files) | Push / SEA infra | MEDIUM |
| **ShopeePay SDK** | `com/shopee/shopeepaysdk`, `com/shopeepay` | Payment | HIGH |
| **Shopee DRE** | `com/shopee/dre` (630 files) | Risk Engine | HIGH |
| **Shopee SHPS** | `com/shopee/shpssdk` (545 files) | Security/Fingerprint | HIGH |
| **FIS eKYC** | `com/fis/ekyc` (4,130 files) | Identity Verification | HIGH |
| **Chromium Net** | `org/chromium/net` (293 files) | Networking | HIGH |

> **Notable:** `com/shopee/dre` và `com/shopee/shpssdk` là 2 package riêng biệt dành cho Risk Detection Engine và Security/Hardware Fingerprint SDK — đây là core MINT engine.

---

## 5. Tracking Signal Map (Verified Evidence)

### 🔴 HIGH RISK — Hardware Identifiers

| Signal | Files Found | API Used | Persistence |
|--------|-------------|----------|-------------|
| **IMEI** | 453 | `TelephonyManager.getDeviceId/getImei` | Hardware permanent |
| **MAC Address** | 30 | `NetworkInterface.getHardwareAddress` | Hardware (randomized Android 10+) |
| **Serial Number** | 449 | `Build.SERIAL` | Hardware permanent |
| **Installed Apps** | 33 | `getInstalledPackages` | Per-install |
| **Accessibility State** | 847 | `AccessibilityService` | Session |

### 🔴 HIGH RISK — Soft Identifiers

| Signal | Files Found | API Used | Persistence |
|--------|-------------|----------|-------------|
| **Android ID (SSAID)** | 120 | `Settings.Secure.android_id` | Per-app-install |
| **Google Ad ID (GAID)** | 231 | `AdvertisingIdClient.getAdvertisingIdInfo` | Resettable |
| **Account Manager** | 46 | `AccountManager.getAccounts` | Per-login |
| **GPS Location** | 301 | `LocationManager / FusedLocationProvider` | Session |

### 🟡 MEDIUM RISK — Device Fingerprint

| Signal | Files Found | API Used | Notes |
|--------|-------------|----------|-------|
| **Build Fingerprint** | 1,837 | `Build.FINGERPRINT`, `Build$VERSION` | Combo: model+OS+SoC |
| **Sensor Data** | 425 | `SensorManager.registerListener` | Accel/Gyro patterns |
| **WebView UserAgent** | 103 | `WebSettings.getDefaultUserAgent` | Browser fingerprint |
| **Crypto/HMAC** | 2,419 | `MessageDigest`, `Mac.getInstance` | Used to hash IDs |
| **Clipboard** | 2,197 | `ClipboardManager.getPrimaryClip` | Coupon paste detection |

### 🟡 MEDIUM RISK — Persistence

| Signal | Files Found | Notes |
|--------|-------------|-------|
| **SharedPreferences** | 4,242 | Local ID/session storage |
| **SQLite Database** | 1,876 | Cart, search history, session cache |
| **AES/CBC Encryption** | 5,075 | `AES/CBC/PKCS5Padding` — encrypts stored IDs |

### 🔵 Network Layer

| Signal | Files Found | Notes |
|--------|-------------|-------|
| **HTTP Custom Headers** | 2 | `x-sap-sec`, `af-ac-enc-dat` confirmed |
| **Network State** | 892 | Connectivity type (WiFi/4G/5G) |
| **Chromium Network** | 293 | Low-level network stack (bypass system proxy possible) |

---

## 6. How Shopee Tracks You — The Full Flow

```mermaid
flowchart LR
    subgraph LAYER1["Layer 1: Hardware"]
        A1["IMEI"]
        A2["MAC Address"]
        A3["Serial Number"]
        A4["SoC Model"]
    end
    subgraph LAYER2["Layer 2: OS"]
        B1["Android ID (SSAID)"]
        B2["Build.FINGERPRINT"]
        B3["Locale + Timezone"]
        B4["Installed Apps list"]
    end
    subgraph LAYER3["Layer 3: Platform"]
        C1["Google Ad ID (GAID)"]
        C2["Play Integrity Token"]
        C3["Firebase IID"]
    end
    subgraph LAYER4["Layer 4: Behavioral"]
        D1["GPS Coordinates"]
        D2["Sensor patterns (Accel/Gyro)"]
        D3["Tap timing + scroll velocity"]
        D4["Session duration"]
    end
    subgraph LAYER5["Layer 5: Network"]
        E1["IP Address"]
        E2["Connection type"]
        E3["DNS patterns"]
    end
    LAYER1 --> MINT
    LAYER2 --> MINT
    LAYER3 --> MINT
    LAYER4 --> MINT
    LAYER5 --> MINT
    MINT["com/shopee/dre<br/>MINT Risk Engine"] --> SCORE["Risk Score"]
    SCORE --> M02["M02 — Account Risk"]
    SCORE --> D02["D02 — Device Risk"]
    SCORE --> L01["L01 — Location Risk"]
    SCORE --> M04["M04 — Multi-Account"]
```

---

## 7. x-sap-sec Header Analysis

**Confirmed in**: 2 smali files referencing the string.  
**Purpose**: Custom security header sent with every API request. Contains an encrypted composite fingerprint built from:
- Device hardware info (IMEI/Serial/MAC)
- Android ID
- Session token
- Timestamp + nonce
- HMAC signature

**Construction flow** (inferred from `com/shopee/shpssdk`):
```
Device IDs → normalize → HMAC-SHA256 → AES/CBC encrypt → Base64 → x-sap-sec header
```

---

## 8. MINT Risk Engine — What Triggers Flags

| Error Code | Trigger Condition | Evidence |
|------------|------------------|----------|
| **M02** | Android ID changed / SSAID mismatch | `Settings.Secure` monitoring |
| **D02** | Device fingerprint mismatch (IMEI vs Build.FINGERPRINT) | `com/shopee/dre` |
| **L01** | GPS vs IP geolocation mismatch | `getLatitude/getLongitude` + network |
| **M04** | Multiple accounts same device signature | Cross-account SSAID correlation |

---

## 9. Bypass Requirements (1-Click Pipeline)

Dựa trên evidence trên, **1-Click bypass** phải reset **TẤT CẢ** các layer sau:

```
✅ SSAID (android_id) → settings put secure android_id <new_hex>
✅ GAID              → pm clear com.google.android.gms
✅ Shopee data       → pm clear com.shopee.vn + xóa /sdcard/.shopee
✅ IP Address        → Airplane mode cycle (đổi IP 4G)
✅ GPS               → Mock location provider (cần implement)
⚠️ IMEI              → Cần root (Xposed) hoặc carrier-level change
⚠️ MAC               → Android 10+ tự randomize theo network, ADB không đổi được
⚠️ x-sap-sec         → Shopee tự build từ device state hiện tại → reset đủ vector trên thì x-sap-sec mới tự động mới
```

---

## 10. Dynamic Validation Status

| Phase | Status | Notes |
|-------|--------|-------|
| Static scan (103K smali) | ✅ DONE | 20 tracking signals found |
| SDK inventory | ✅ DONE | 15 SDKs identified |
| APK v13 install | ✅ DONE | Frida gadget embedded, VerifyError fixed |
| Frida attach + intercept | 🔄 PENDING | Need device Shopee launch + port 27042 |
| x-sap-sec capture | 🔄 PENDING | Will be captured by `frida_mint_capture.py` |
| MINT traffic headers | 🔄 PENDING | Need successful Frida attach |

---

## 11. Next Steps (Priority Order)

1. **IMMEDIATE** — Launch Shopee + Frida attach to capture live `x-sap-sec` header
2. **SHORT** — Enhance `bypass_shopee.py` with confirmed vectors from Frida capture
3. **MEDIUM** — Implement GPS mock location in bypass pipeline
4. **LONG** — Root path: Xposed module to spoof IMEI at kernel level

---

## 12. Known Limitations

- Native library strings not extracted (native_lib_count=0 in original APK — libs in split APK or packed)
- Permissions: 0 — binary AXML manifest requires `aapt2` to properly decode (not installed)
- `x-sap-sec` construction: inferred, not yet runtime-verified
- Server-side MINT logic: BLACK BOX — cannot be reverse engineered from APK alone



1. Shopee Tracking Full Những Gì? (Tóm tắt bằng chứng thực tế)

Ngoài các API HTTP/2 & Patronus Protobuf đã bắt ở api_inventory.md, tầng native (libshpssdk.so / libGXAnalyzeDREAndroid.so) còn đọc trực tiếp 163 System Properties:

Phát hiện ADB & Hook: init.svc.adbd=running, sys.usb.state=mtp,adb, net.redirect_socket_calls.hooked.
Phát hiện Giả lập / Cloud Phone / Custom ROM: init.svc.microvirtd, init.svc.nemuinit, ro.boot.armcloud_server_addr, ro.redroid.*, ro.lineage.device, org.pixelexperience.*.
Kiểm tra Bootloader & Integrity: ro.boot.vbmeta.device_state, ro.boot.vbmeta.digest, ro.boot.verifiedbootstate, ro.warranty_bit.
Phần cứng & Camera Sensor: ro.build.fingerprint, ro.product.model/brand, ro.board.platform, ro.boot.bootdevice, ro.serialno, ril.gsm.imei, persist.sys.wififactorymac, và Camera FuseID (camera.sensor.frontMain.fuseID, camera.sensor.rearMain.fuseID).
SIM & Mạng: gsm.operator.alpha (Vietnamobile), gsm.version.baseband, ril.iccid.sim1, Local IP (192.168.1.5).
API mới bắt thêm: get_login_nonce, mall.shopee.vn/__t__, get_me_page_v2, ug-api.sv.shopee.vn/api/v2/reward/show (gửi kèm shopee_df & security_device_fingerprint).
2. Trọng Tâm Cần Đổi Để "Như Điện Thoại Mới" — Có Cần Hook Không?

Có. Non-Root ADB chỉ xử lý được ~40% (lớp App/IP/GAID), muốn đổi như máy mới 100% bắt buộc phải Root + Hook (LSPosed/Xposed/Zygisk):

ADB Non-Root làm được ngay:
Xóa sạch app data + /sdcard/.shopee, .turing.dat, .msdk (đổi được SPC_CLIENTID, SPC_AFTID, af-ac-enc-sz-token).
Reset GAID (pm clear com.google.android.gms), tắt Wi-Fi + xoay IP 4G (rmnet), spoof GPS, và mở app từ Launcher thay vì monkey (tránh lộ reflect_referrer: com.android.shell).
Bắt buộc phải Root / Hook để đổi:
x-spc-df (Per-app SSAID 8f9705dbea41012e): Xóa trong settings_ssaid.xml (Root) hoặc hook Settings.Secure.getString.
Định danh phần cứng (ro.build.fingerprint, ro.product.*, ro.serialno, Camera FuseID, DRM ID): Bắt buộc hook __system_property_get & MediaDrm.getPropertyByteArray("deviceUniqueId").
Ẩn ADB khi đang cắm máy tính: Hook init.svc.adbd & sys.usb.state (nếu không Shopee thấy adbd=running + mtp,adb).