# Rule 03: Chống Crash Java Bridge & Vượt SSL Pinning

1. **Luật Pure-Native trên thiết bị ARMv7 / Android 11+:**
   - Khi dùng Frida Gadget thế hệ mới (16.x/17.x) trên Android 11 ARMv7 (`armeabi-v7a`), `frida-java-bridge` (`Java.perform`) có thể gây `SIGSEGV` làm văng app ngay lúc khởi động.
   - **Giải pháp chuẩn:** Tách hoàn toàn phần bắt mạng sang Pure-Native C hook (`Interceptor.attach` trên `SSL_write` và `SSL_read` trong `libssl.so` / `libcronet.so` / `libflutter.so`), không đụng ART/Java runtime.

2. **Xử lý SSL Pinning:**
   - Hook `SSL_write` / `SSL_read` lấy dữ liệu **trước khi mã hóa** và **sau khi giải mã** ngay trong tiến trình app nên không phụ thuộc proxy MITM và tự động vượt qua hầu hết SSL Pinning phía client.
   - Nếu cần dùng thêm proxy (mitmproxy/Charles) trên app có pinning cứng, mới bổ sung hook `SSL_CTX_set_custom_verify` / `X509TrustManager` (trên Root/x86_64/ARM64 ổn định).

3. **Dọn dẹp Port & Process:**
   - Luôn chạy `adb forward --remove-all` hoặc `adb forward tcp:27042 tcp:27042` sạch sẽ, kiểm tra không để tiến trình `frida` hoặc `adb` zombie treo port.

