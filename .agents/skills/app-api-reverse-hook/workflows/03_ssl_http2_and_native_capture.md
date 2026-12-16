# Workflow 03: Hook Pure-Native `libssl.so` & Giải Mã HTTP/2 HPACK

## 1. Mục Tiêu
Bắt toàn bộ HTTP/2 & HTTP/1.1 request/response đã giải mã (headers, query, JSON/Protobuf body) mà không cần MITM proxy và **không dùng `Java.perform`** (tránh `SIGSEGV` trên Android 11 ARMv7).

---

## 2. Kiến Trúc Hook Pure-Native

### Tại sao hook `SSL_write` & `SSL_read`?
- Hầu hết app lớn dùng **Cronet**, **OkHttp + Conscrypt**, hoặc **BoringSSL** với SSL Pinning riêng.
- Hook ở tầng `libssl.so` (hoặc `libcronet*.so` / `libflutter.so`) chặn dữ liệu **ngay trước khi mã hóa TLS (`SSL_write`)** và **ngay sau khi giải mã TLS (`SSL_read`)**.
- Chỉ dùng `Module.findExportByName("libssl.so", "SSL_write")` và `Interceptor.attach` — hoàn toàn không đụng ART/Java bridge.

### Xử lý Edge Cases Quan Trọng
1. **Con trỏ `ssl` (`arg0`) làm Session Key:** Mỗi kết nối TLS có một con trỏ `ssl` (`ptr`) riêng. Phải duy trì `hpack.Decoder()` riêng cho từng cặp `(ssl_ptr, direction)` để không bị hỏng bảng động HPACK (`HPACK dynamic table desync`).
2. **HTTP/2 Preface & Frame Splitting:**
   - Bỏ qua 24 byte preface `PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n`.
   - Buffer dữ liệu theo từng `(ssl_ptr, direction)` vì một gói `SSL_write`/`SSL_read` có thể chỉ chứa nửa frame hoặc nhiều frame nối tiếp nhau.
   - Đọc 9 byte header: `length (3 bytes big-endian)`, `type (1 byte)`, `flags (1 byte)`, `stream_id (4 bytes & 0x7FFFFFFF)`.
3. **Nén Body (`Content-Encoding`):**
   - Nếu header response có `content-encoding: gzip`, giải nén bằng `zlib.decompress(data, 16 + zlib.MAX_WBITS)`.
   - Nếu `br` (Brotli), dùng `brotli.decompress(data)`.
4. **Protobuf / Binary Body:**
   - Nếu `content-type` là `application/x-protobuf` hoặc `application/octet-stream`, lưu dưới dạng hex/base64 hoặc trích các chuỗi ASCII/UTF-8 có nghĩa để không làm vỡ file JSON.

---

## 3. Chạy Capture & Xuất Raw JSON
Sử dụng template [frida_ssl_h2_template.py](file:///c:/Users/KAI/Desktop/ROOT_Shopee/.agents/skills/app-api-reverse-hook/references/frida_ssl_h2_template.py):
```powershell
pip install frida hpack
python .agents\skills\app-api-reverse-hook\references\frida_ssl_h2_template.py --host 127.0.0.1:27042 --out analysis\raw_capture.jsonl
```
**Verification Gate:** File `analysis/raw_capture.jsonl` ghi nhận các bản ghi JSON hợp lệ với `method`, `authority`, `path`, `headers`, `body` (và `status` từ `SSL_read`), tiến trình app không bị crash.

