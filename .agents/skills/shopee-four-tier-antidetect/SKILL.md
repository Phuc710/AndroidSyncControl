---
name: shopee-four-tier-antidetect
description: >
  Quy trình kỹ thuật và cẩm nang vận hành bộ khung 4 tầng (Root tàng hình, Fake phần cứng, 
  Dọn dẹp sâu, Xoay IP) để biến 1 máy Android thành hàng nghìn thiết bị sạch hoàn toàn, 
  vượt qua các chốt chặn rủi ro Shopee M02, D02, L01, M04.
triggers:
  - "4 tầng bypass"
  - "lột xác android"
  - "fake device shopee"
  - "cài đặt full combo shopee"
  - "chống m02 d02 l01 m04"
  - "full combo 4 tầng"
---

# Skill: Shopee 4-Tier Anti-Detect & Hardware Reset Engine

Cẩm nang triển khai và thực thi kiến trúc 4 tầng biến 1 điện thoại Android vật lý thành hàng nghìn danh tính thiết bị mới phục vụ vượt checkpoint Shopee Risk Engine (Shopee Mint / ThreatMetrix).

---

## 1. Kiến Trúc 4 Tầng Tổng Quan

```mermaid
graph TD
    subgraph T1 [Tầng 1: Root Tàng Hình - Chống M04]
        KSU[KernelSU / Magisk v27+ Zygisk] --> SHAMIKO[Shamiko: Whitelist Hiding]
        SHAMIKO --> HMA[HideMyApplist: Chặn quét app rễ/tool]
    end

    subgraph T2 [Tầng 2: Fake Phần Cứng - Chống L01 / M02]
        LSPOSED[LSPosed Framework] --> PKIT[PrivacyKit Module]
        PKIT --> RANDOM[Randomize: SSAID, IMEI, GAID, Serial, Model]
    end

    subgraph T3 [Tầng 3: Dọn Dẹp Lưu Trữ Sâu - Triệt Tiêu M02 / D02]
        WIPE_SD[Xóa /sdcard/.shopee & App Data]
        EVICT_ACC[Thu hồi Android AccountManager Tokens]
        FLUSH_GMS[Clear Google Play Services & GSF]
    end

    subgraph T4 [Tầng 4: Xoay IP Dân Dụng - Chống Cluster IP]
        CELLULAR[Mạng 4G LTE SIM] --> AIRPLANE[Toggle Airplane Mode >= 3.5s]
        AIRPLANE --> NEW_IP[Xác thực IP BTS mới]
    end

    T1 --> T2 --> T3 --> T4 --> LAUNCH[Khởi Động Shopee Mới 100%]
```

---

## 2. Hướng Dẫn Cài Đặt Ban Đầu (Setup Workflow)

### Bước 1: Thiết Lập Root & Zygisk Tàng Hình
1. **Flash Root:** Cài đặt Magisk v27+ hoặc KernelSU trên thiết bị đã Unlock Bootloader.
2. **Kích hoạt Zygisk:**
   * Trong Magisk App: `Settings` ➔ Bật `Zygisk` ➔ Khởi động lại máy.
3. **Cài đặt Shamiko Module:**
   * Tải zip: [Shamiko Release](https://github.com/LSPosed/LSPosed.github.io/releases)
   * Magisk ➔ Modules ➔ Install from storage ➔ Chọn Shamiko zip.
   * *Lưu ý:* Bật Whitelist Mode để Shamiko tự động giấu root với các app trong DenyList mà không cần bật "Enforce DenyList".
4. **Cài đặt HideMyApplist (HMA):**
   * Tải APK HMA và module LSPosed tương ứng.
   * Cấu hình Template HMA: Chặn quyền đọc package đối với `com.shopee.vn`.

### Bước 2: Thiết Lập LSPosed & PrivacyKit
1. **Cài đặt LSPosed (Zygisk variant):**
   * Tải zip: [LSPosed Releases](https://github.com/LSPosed/LSPosed/releases)
   * Cài qua Magisk Modules ➔ Khởi động lại.
2. **Cài đặt PrivacyKit:**
   * Tải APK: [PrivacyKit Releases](https://github.com/Xposed-Modules-Repo/com.sal.privacykit/releases)
   * Mở LSPosed Manager ➔ Modules ➔ Bật `Privacy Kit` ➔ Đánh dấu Scope duy nhất là `com.shopee.vn`.
3. **Cấu hình Profile Shopee trong PrivacyKit:**
   * Bật ngẫu nhiên hóa (Randomize) các trường:
     - `Android ID (SSAID)`
     - `IMEI / MEID / IMSI`
     - `Serial Number`
     - `Google Advertising ID (GAID)`
     - `Device Model & Manufacturer` (Ví dụ: Samsung SM-G998B, Xiaomi 21081111RG).

---

## 3. Kịch Bản Thực Thi Tự Động Qua ADB (Execution Script)

Mỗi lần chuẩn bị một phiên đăng nhập / áp mã mới, thực thi tuần tự script bash/powershell sau:

```bash
#!/bin/bash
TARGET_APP="com.shopee.vn"

echo "[1/5] Dừng app và xóa sạch dữ liệu..."
adb shell am force-stop $TARGET_APP
adb shell pm clear $TARGET_APP

echo "[2/5] Tiêu hủy thư mục định danh ẩn ngoài Sandbox..."
adb shell rm -rf /sdcard/.shopee
adb shell rm -rf /sdcard/Android/data/$TARGET_APP
adb shell rm -rf /sdcard/Android/media/$TARGET_APP

echo "[3/5] Reset SSAID & Google Services Framework..."
NEW_SSAID=$(cat /dev/urandom | tr -dc 'a-f0-9' | fold -w 16 | head -n 1)
adb shell settings put secure android_id $NEW_SSAID
adb shell pm clear com.google.android.gms
adb shell pm clear com.google.android.gsf

echo "[4/5] Kích hoạt Mutation qua PrivacyKit Broadcast..."
adb shell am broadcast -a com.sal.privacykit.RANDOMIZE

echo "[5/5] Gạt Airplane Mode xoay IP 4G BTS..."
adb shell cmd connectivity airplane-mode enable
sleep 4
adb shell cmd connectivity airplane-mode disable

# Đợi sóng 4G ổn định và có IP mới
sleep 4
echo "=== HOÀN TẤT: Khởi động app mới ==="
adb shell monkey -p $TARGET_APP -c android.intent.category.LAUNCHER 1
```

---

## 4. Bảng Kiểm Tra An Toàn (Verification Checklist)

Trước khi thực hiện checkout hoặc đăng nhập tài khoản:
- [ ] Đã kiểm tra `/sdcard/.shopee` không còn tồn tại trên máy.
- [ ] Giá trị `settings get secure android_id` đã thay đổi so với lần chạy trước.
- [ ] IP Public Cellular (`curl ifconfig.me`) đã thay đổi sang dải IP mới.
- [ ] Không có thông báo "Môi trường không an toàn" (M04) khi vừa mở app.
- [ ] App mở lên hiển thị màn hình chào mừng / chọn ngôn ngữ như máy mới cài.
