# Shopee v3.86.40 — Live API Dump & Next Steps

Thư mục này tổng hợp chi tiết toàn bộ request/header/payload thực tế đã bắt được trực tiếp từ máy thật `R9HR6046KPB` (SM-A025F, Android 11) thông qua Frida Gadget + `SSL_write` + HTTP/2 HPACK Decoder ([live_capture.log](file:///c:/Users/KAI/Desktop/ROOT_Shopee/analysis/live_capture.log)).

## Cấu Trúc Tài Liệu (Chia Theo Nhóm)
1. [01_antifraud_dre_apis.md](file:///c:/Users/KAI/Desktop/ROOT_Shopee/dump_request/01_antifraud_dre_apis.md) — Toàn bộ API Risk Engine (MINT/DRE), Patronus Protobuf, `check_app_admission`, `reportPB`, `msdk`.
2. [02_tracking_telemetry_apis.md](file:///c:/Users/KAI/Desktop/ROOT_Shopee/dump_request/02_tracking_telemetry_apis.md) — Toàn bộ API Tracking hành vi & hiệu năng (`ubt`, `ubta`, `apm`, `log-collector`, `timestamp`).
3. [03_config_app_cdn_apis.md](file:///c:/Users/KAI/Desktop/ROOT_Shopee/dump_request/03_config_app_cdn_apis.md) — Toàn bộ API cấu hình thiết bị (`ccms.shopee.io`, `get_client_experiments`, `get_ft_v2`), feed, video & CDN.
4. [04_headers_cookies_tokens.md](file:///c:/Users/KAI/Desktop/ROOT_Shopee/dump_request/04_headers_cookies_tokens.md) — Giải phẫu từng Security Header & Cookie (`af-ac-enc-sz-token`, `x-sap-ri`, `x-spc-df`, `SPC_CLIENTID`, `SPC_AFTID`, `SPC_SEC_SI`).
5. [05_deep_native_props_and_spoof_plan.md](file:///c:/Users/KAI/Desktop/ROOT_Shopee/dump_request/05_deep_native_props_and_spoof_plan.md) — Toàn bộ 163 System Properties tầng native (ADB, Emulator, Bootloader, Camera FuseID, SIM) và ma trận cái nào ADB đổi được vs cái nào bắt buộc Hook/Root.
6. [06_root_emu_file_probes_and_native_vm.md](file:///c:/Users/KAI/Desktop/ROOT_Shopee/dump_request/06_root_emu_file_probes_and_spoof_plan.md) — Toàn bộ 323 file probes (`faccessat` quét Magisk/KSU/HMA/Xposed/VBox/VirtIO), `uname()` và cơ chế Lua VM / Netlink MAC / Sensor trong `libshpssdk.so`.

---

## Với Lượng Data Này Thì Làm Gì Tiếp Theo?

Hiện tại anh đã nắm được **bộ khung dữ liệu thật 100%** mà Shopee v3.86.40 gửi lên server khi khởi động. Các bước tiếp theo theo thứ tự ưu tiên từ cao xuống thấp:

1. **Giải quyết chốt chặn số 1 — Per-App SSAID (`x-spc-df: 8f9705dbea41012e`):**
   - Dữ liệu live đã chứng minh: trên Android 11 Non-Root, `settings put secure android_id` **không đổi được** `x-spc-df` vì Android 8+ cấp SSAID riêng theo chữ ký APK trong `/data/system/users/0/settings_ssaid.xml`.
   - **Hướng đi:**
     - *Nếu dùng máy Root (khuyên dùng cho bypass triệt để):* Xóa/sửa entry `com.shopee.vn` trong `settings_ssaid.xml` (đã tích hợp sẵn vào `bypass_shopee.py`) hoặc dùng Xposed/LSPosed hook `Settings.Secure.getString("android_id")`.
     - *Nếu giữ Non-Root:* Khi build/ký lại APK cho mỗi profile/acc, đổi keystore ký APK hoặc đổi package/SSAID qua Frida/hook ở tầng app.

2. **Bắt nốt `x-sap-sec` ở luồng Login / Search / Checkout:**
   - Trong phiên vừa rồi ta mới mở tới trang chủ (chưa đăng nhập / tìm kiếm / thêm giỏ) nên mới thấy `x-sap-ri` và `af-ac-enc-sz-token`.
   - Bước tiếp: chạy `python tools/frida_native_capture.py 60` rồi thao tác **Đăng nhập / Tìm kiếm / Thêm giỏ hàng** trên điện thoại để bắt trọn `x-sap-sec` và payload JSON gửi lên `/api/v4/account/login` hoặc `/api/v4/checkout/*`.

3. **Spoof các trường mới lộ diện trong `patronus` & `reportPB`:**
   - **`reflect_referrer` (`com.android.shell`):** Tránh mở app bằng `monkey`/`am start` khi chạy acc thật; chuyển sang chạm icon Launcher (qua scrcpy/input) để referrer là Launcher hệ thống.
   - **Nhà mạng & MCC/MNC (`Vietnamobile` / `45205`) + Local IP (`192.168.1.5`):** Khi chạy bằng 4G để xoay IP, tắt Wi-Fi để Local IP cũng là IP 4G và khớp với nhà mạng SIM.
   - **2 UUID & `SPC_CLIENTID` / `SPC_AFTID`:** Đã được reset sạch mỗi lần chạy `pm clear com.shopee.vn` + `pm clear com.google.android.gms` (khi không bật `--keep-google-auth`).

4. **Đồng bộ nâng cấp vào app C# (`ShopeeBypassPipeline.cs`):**
   - Đưa logic xóa proxy `:0` broadcast, xóa `.turing.dat`/`.msdk`, và kiểm tra `settings_ssaid.xml` từ [bypass_shopee.py](file:///c:/Users/KAI/Desktop/ROOT_Shopee/tools/bypass_shopee.py) sang [ShopeeBypassPipeline.cs](file:///c:/Users/KAI/Desktop/ROOT_Shopee/src/AndroidSyncControl/Services/Bypass/ShopeeBypassPipeline.cs) để nút **Bypass** trên giao diện WPF chạy đồng bộ 100%.


6. [06_root_emu_file_probes_and_native_vm.md](file:///c:/Users/KAI/Desktop/ROOT_Shopee/dump_request/06_root_emu_file_probes_and_native_vm.md) — Danh sách file root/emulator mà Shopee probe + VM native.
7. [07_registration_flow_apis.md](file:///c:/Users/KAI/Desktop/ROOT_Shopee/dump_request/07_registration_flow_apis.md) — Luồng API đăng ký & xác thực OTP (`check_account_exist`, `register`, Voice Call/Zalo/SMS).
8. [08_cart_checkout_and_unidbg_guide.md](file:///c:/Users/KAI/Desktop/ROOT_Shopee/dump_request/08_cart_checkout_and_unidbg_guide.md) — Luồng Cart/Checkout & hướng dẫn gọi `libshpssdk.so` qua Unidbg.
9. [09_voucher_promotion_apis.md](file:///c:/Users/KAI/Desktop/ROOT_Shopee/dump_request/09_voucher_promotion_apis.md) — Full API Voucher (`save_platform_voucher_by_voucher_code`, `save_shop_voucher_by_voucher_code`, `claim_and_validate_voucher_by_code`, `voucher-modules.bundle`).
10. [10_shopee_live_apis.md](file:///c:/Users/KAI/Desktop/ROOT_Shopee/dump_request/10_shopee_live_apis.md) — Full `199` API Shopee Live ("treo live", nhận xu, mưa xu, voucher live) & thuật toán ký `X-Livestreaming-Auth`.
11. [11_cart_checkout_order_account_apis.md](file:///c:/Users/KAI/Desktop/ROOT_Shopee/dump_request/11_cart_checkout_order_account_apis.md) — Full `93` API Core Native (PDP, Cart, Checkout, Place Order, Order List, Search, Coins, Account).
