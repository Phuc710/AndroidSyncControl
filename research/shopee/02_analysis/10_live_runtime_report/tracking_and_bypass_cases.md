# Chi Tiết Các Vector Tracking Đã Phát Hiện & Case Xử Lý Trong `bypass_shopee.py`

## 1. Các Phát Hiện Quan Trọng (Nhỏ & Lớn) Từ Máy Thật

### Case 1: Per-App SSAID (`x-spc-df`) trên Android 8+ (API >= 26)
- **Thực chứng:** Trên `R9HR6046KPB` (Android 11), `settings get secure android_id` trả về `bda31beb3d2a4fd7`, nhưng Shopee vẫn gửi `x-spc-df: 8f9705dbea41012e` và `deviceFingerprint: OGY5NzA1ZGJlYTQxMDEyZV91bmtub3du` (`8f9705dbea41012e_unknown`).
- **Nguyên nhân:** Từ Android 8.0, hệ điều hành lưu SSAID riêng theo từng package + signing key trong `/data/system/users/0/settings_ssaid.xml`. Lệnh `settings put secure android_id` trên máy Non-Root chỉ đổi giá trị legacy, không đổi được per-app SSAID của Shopee.
- **Cách xử lý trong `bypass_shopee.py` (`phase2_ssaid`):**
  - Nếu **Root:** Xóa trực tiếp entry `com.shopee.vn` trong `/data/system/users/0/settings_ssaid.xml` và `settings_ssaid.db`.
  - Nếu **Non-Root API 26+:** In cảnh báo rõ ràng (tuân thủ SC-12.11 No Fake Success) rằng `x-spc-df` bị khóa theo signing key của OS nếu không có Root hoặc đổi key ký APK.

### Case 2: `reflect_referrer` & `get_referrer` (`com.android.shell`)
- **Thực chứng:** Endpoint `reportPB` ghi nhận chính xác:
  `"get_referrer":"android-app://com.android.shell","reflect_referrer":"com.android.shell"`.
- **Ý nghĩa:** Khi mở Shopee bằng `adb shell monkey` hoặc `am start`, Shopee biết app được kích hoạt từ `com.android.shell` (ADB) thay vì Launcher người dùng. Khi chạy production/farming thực tế nên ưu tiên thao tác chạm icon trên màn hình (hoặc scrcpy/accessibility) nếu cần ẩn dấu vết ADB launch.

### Case 3: Telemetry Mạng & SIM Trong Patronus Protobuf
- **Thực chứng:** `patronus.idata.shopeemobile.com/event-receiver/api/v4/vn` thu thập:
  - Tên nhà mạng & MCC/MNC (`Vietnamobile` / `45205`),
  - Local Wi-Fi IP (`192.168.1.5`),
  - Múi giờ & vùng (`GMT+07:00`, `VN`),
  - 2 UUID (GAID + Installation UUID) và DRM/Hardware ID (`00fd8f2183928c2eb7c1c8...`).
- **Cách xử lý trong `bypass_shopee.py`:**
  - `_detect_ip()` ưu tiên phát hiện IP mạng di động (`rmnet`/`ccmni`) trước `wlan0` để `phase7_new_ip` xác thực đúng việc xoay IP 4G.
  - `phase1_wipe()` dọn sạch cả `/sdcard/.turing.dat` và `/sdcard/.msdk` cùng các thư mục ẩn của Shopee/AppsFlyer/UTSystemConfig.

### Case 4: Proxy Cache (`ERR_TIMED_OUT`) Khi Xóa `http_proxy`
- **Thực chứng:** `settings delete global http_proxy` không tự phát `android.intent.action.PROXY_CHANGE`, khiến Chrome (`uid 10190`) vẫn giữ socket `SYN_SENT` tới `192.168.1.6:8888`.
- **Cách xử lý trong `bypass_shopee.py` (`phase1_wipe`):**
  - Luôn chạy `settings put global http_proxy :0` trước khi `delete` toàn bộ 5 khóa (`http_proxy`, `global_http_proxy_host`, `global_http_proxy_port`, `global_http_proxy_exclusion_list`, `global_proxy_pac_url`).

### Case 5: Google Play Auth Khi Xóa GMS (`pm clear com.google.android.gms`)
- **Thực chứng:** Chạy `pm clear com.google.android.gms` để reset GAID làm mất token đăng nhập Google trên CH Play (`Cần xác thực. Bạn phải đăng nhập vào Tài khoản Google`).
- **Cách xử lý:** Dùng cờ `--keep-google-auth` trong `bypass_shopee.py` khi chỉ muốn giữ phiên CH Play để tải/cập nhật app, hoặc bỏ cờ này khi cần reset sạch GAID/GSF cho tài khoản Shopee mới.

