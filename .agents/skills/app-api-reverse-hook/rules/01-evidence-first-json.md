# Rule 01: Evidence-First & JSON-Before-Markdown (SC-12.11)

1. **Không bịa dữ liệu (No Fake Success):**
   - Tuyệt đối không đoán tên endpoint, HTTP method, header, hay response JSON từ trí nhớ.
   - Mọi endpoint đưa vào tài liệu cuối cùng phải có ít nhất 1 `evidence_source` hợp lệ:
     - `live_h2`: bắt trực tiếp từ `SSL_write` / `SSL_read` HTTP/2 HPACK.
     - `live_h1`: bắt trực tiếp từ HTTP/1.1 plaintext.
     - `dex_retrofit`: giải mã trực tiếp từ `annotations_directory_item` của `classes.dex`.
     - `rn_bundle`: trích từ Hermes `.bundle` / `.hbc` đã giải nén.
     - `smali_string`: trích từ file `.smali` cụ thể (ghi rõ tên file).
     - `unidbg_verified`: chữ ký/thuật toán đã chạy test thực tế ra output trên Unidbg.

2. **Thứ tự bắt buộc:**
   - Thu thập raw log / DEX / bundle -> Chuẩn hóa thành `captured_apis.json` -> Chạy Validator kiểm tra schema & trùng lặp -> Mới được sinh Markdown.

3. **Phân biệt rõ `verified: true` vs `verified: false`:**
   - `verified: true`: đã quan sát request/response thật khi app chạy, hoặc đã test gọi/ký thành công.
   - `verified: false`: mới trích được từ static DEX / RN bundle nhưng chưa bắt được payload chạy thật. Không được gắn `sample_response` giả cho endpoint `verified: false`.

