# Rule 02: An Toàn Phiên Đăng Nhập & Phân Nhánh Root / Non-Root

1. **Bảo toàn phiên đăng nhập trên thiết bị thật:**
   - Trên Android chưa root, thay thế app Google Play gốc bằng bản APK vá Frida Gadget (khác chữ ký) bắt buộc phải gỡ bản gốc -> **mất toàn bộ session/cookie đang đăng nhập**.
   - Trước khi gỡ/cài đè APK, **BẮT BUỘC** hỏi hoặc kiểm tra xem người dùng có cần giữ tài khoản đang đăng nhập hay không.
   - Nếu cần giữ phiên -> ưu tiên chạy `workflows/04_static_dex_and_bundle_extractor.md` (kéo `split_*.apk` qua `adb pull` không làm mất session) + tải RN bundles từ CDN.

2. **Cảnh báo Anti-Tamper theo chữ ký APK:**
   - Nhiều app (ngân hàng, ví điện tử, TMĐT lớn) kiểm tra chữ ký APK hoặc integrity ở các API nhạy cảm (login, OTP, thanh toán) và trả mã lỗi anti-tamper nếu chạy trên bản vá debug.
   - Luôn giữ bản sao sạch `splits_orig/` trước khi vá để có thể khôi phục nguyên trạng bất cứ lúc nào.

3. **Zero Hardcoding (KR-06):**
   - Không hardcode đường dẫn `/data/app/...` cố định; luôn truy vấn động qua `adb shell pm path <package>`.
   - Không hardcode ABI (`armeabi-v7a` hay `arm64-v8a`); luôn kiểm tra `getprop ro.product.cpu.abi` trước khi chọn `frida-server` hoặc `libfrida-gadget.so`.

