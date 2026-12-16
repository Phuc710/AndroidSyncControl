# Tổng Hợp Thực Chiến Reverse Engineering & Bypass Shopee v3.86.40

**Thiết bị thực nghiệm:** Samsung Galaxy A02s (`SM-A025F`, Serial `R9HR6046KPB`), Android 11 (API 30), `armeabi-v7a`, Non-Root  
**Phiên bản mục tiêu:** `com.shopee.vn` v3.86.40 (`versionCode=38640`, Split APK: `base.apk` + `split_config.armeabi_v7a.apk` + `split_config.xhdpi.apk`)  
**Công cụ:** `apktool` 2.9.3, `uber-apk-signer` 1.3.0, Frida Gadget 17.27.5 (`armeabi-v7a`), `frida_native_capture.py` (HTTP/2 HPACK Decoder)

---

## 1. Chuỗi Kỹ Thuật Đã Thực Hiện & Các Lỗi Đã Khắc Phục

| Giai đoạn | Vấn đề thực tế gặp phải | Nguyên nhân gốc rễ | Giải pháp đã áp dụng & Xác thực |
|---|---|---|---|
| **Patch Smali `v13` -> `v14`** | `VerifyError [0x78]: invalid use of move-result*` | Hàm strip cũ để sót bytecode `v10` trong `ShopeeApplication_.onCreate()` và `Files.copy()` trả về `J` (long) cần `move-result-wide`. | Viết lại hoàn chỉnh method trong `inject_v14.py` và dùng `move-result-wide v0`. |
| **Hook Lifecycle `onCreate()` -> `attachBaseContext()`** | `FINJT` không xuất hiện khi hook `ShopeeApplication_.onCreate()` | `ShopeeApplication.attachBaseContext()` chạy đến `UtilsValveRegister` rồi xử lý nặng trước khi tới `onCreate()`. | Tạo static helper `ShopeeApplication_.loadFrida(Context)` và chèn 1 dòng `invoke-static {p0}` ngay sau `super.attachBaseContext(p1)` trong `ShopeeApplication.smali`. |
| **Split APK Missing `.so` (Màn hình đen)** | Bản `shopee_base_original.apk` đơn lẻ chỉ có `0` file `.so`, dẫn đến màn hình đen & 0 request. | Shopee phân phối dạng Split APK; toàn bộ 168 file `.so` (`libshpssdk.so`, `libGXAnalyzeDREAndroid.so`, `libcronet...`) nằm trong `split_config.armeabi_v7a.apk`. | Pull đủ 3 split APK từ máy (`inject_v15_splits.py`), patch `base.apk`, ký đồng bộ cả 3 APK cùng 1 key bằng `uber-apk-signer` và cài bằng `adb install-multiple`. |
| **Frida 17 `Java.perform()` Crash** | `ReferenceError: 'Java' is not defined` rồi `SIGSEGV` (`fault addr 0x37`) khi dùng `frida-java-bridge` 7.1.0 trên Android 11 32-bit ARMv7. | Lỗi tương thích `frida-java-bridge` 7.1.0 với ART 32-bit trên thiết bị thực nghiệm. | Chuyển sang **Pure Native Frida** (`tools/frida_native_capture.py`): hook thẳng `SSL_write` trong `libssl.so` + giải mã khung HTTP/2 bằng `hpack.Decoder` trong Python. Ổn định 100%, không crash. |
| **Lỗi mạng Chrome `ERR_TIMED_OUT`** | Chrome báo `Không có kết nối Internet` / `ERR_TIMED_OUT` dù `ping` vẫn thông. | `/proc/net/tcp` cho thấy Chrome (`uid 10190`) vẫn mở socket `SYN_SENT` tới `192.168.1.6:8888` do `settings delete global http_proxy` không phát broadcast `PROXY_CHANGE`. | Chạy `settings put global http_proxy :0` để ép Android phát broadcast xóa proxy khỏi RAM, sau đó xóa 5 khóa proxy trong `settings global`. Đã kiểm chứng Chrome tải Google bình thường. |

---

## 2. Cấu Trúc Thư Mục & Script Liên Quan

- [inject_v15_splits.py](file:///c:/Users/KAI/Desktop/ROOT_Shopee/tools/gadget_patch/inject_v15_splits.py) — Script patch Split APK (`base.apk` + `split_config.armeabi_v7a.apk` + `split_config.xhdpi.apk`), ký đồng bộ và cài đặt qua `adb install-multiple`.
- [frida_native_capture.py](file:///c:/Users/KAI/Desktop/ROOT_Shopee/tools/frida_native_capture.py) — Script Frida native bắt `SSL_write` + giải mã HTTP/2 HPACK + liệt kê export của `libshpssdk.so`, `libGXAnalyzeDREAndroid.so`.
- [live_capture.log](file:///c:/Users/KAI/Desktop/ROOT_Shopee/analysis/live_capture.log) — Log raw đầy đủ toàn bộ các gói HTTP/1.1 & HTTP/2 bắt được trực tiếp từ máy thật.
- [bypass_shopee.py](file:///c:/Users/KAI/Desktop/ROOT_Shopee/tools/bypass_shopee.py) — Công cụ bypass đã được nâng cấp dựa trên các vector xác thực từ live capture.
- [api_inventory.md](file:///c:/Users/KAI/Desktop/ROOT_Shopee/analysis/10_live_runtime_report/api_inventory.md) — Bảng tổng hợp toàn bộ API, Header, Cookie và Payload đã thu được.
- [tracking_and_bypass_cases.md](file:///c:/Users/KAI/Desktop/ROOT_Shopee/analysis/10_live_runtime_report/tracking_and_bypass_cases.md) — Phân tích chi tiết từng vector tracking & các case xử lý.

