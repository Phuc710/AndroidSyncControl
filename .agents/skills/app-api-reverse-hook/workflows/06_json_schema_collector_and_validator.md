# Workflow 06: Chuẩn Hóa Dữ Liệu API Thành JSON & Kiểm Chứng Schema

## 1. Mục Tiêu
Gộp toàn bộ dữ liệu thu được từ:
- Live Capture (`analysis/raw_capture.jsonl` từ Workflow 03)
- Static DEX & RN Bundles (`static_apis.json` từ Workflow 04)
- Native Signing (`auth_mechanisms` từ Workflow 05)

vào **một file JSON chuẩn duy nhất** (`captured_apis.json`) tuân thủ [captured_apis.schema.json](file:///c:/Users/KAI/Desktop/ROOT_Shopee/.agents/skills/app-api-reverse-hook/references/captured_apis.schema.json).

---

## 2. Quy Tắc Chuẩn Hóa & Gộp Trùng (Deduplication)
1. **Khóa định danh duy nhất:** `(method.upper(), base_url.rstrip('/'), normalized_path)`.
2. **Merge thông minh khi trùng endpoint:**
   - Nếu cùng 1 endpoint vừa có trong `dex_retrofit` (chứa đủ tên `@Query`/`@Path`) vừa có trong `live_h2` (chứa `sample_request` + `sample_response` thật), **gộp cả 2 `evidence_source`** vào mảng `evidence_sources` và giữ `verified: true`.
3. **Phân nhóm tự động (`group`):**
   - Dựa theo prefix path (`/auth/`, `/account/`, `/cart/`, `/checkout/`, `/voucher/`, `/session/`, `/tracking/`) hoặc tên package/class chứa endpoint.
4. **Không bịa dữ liệu (Rule 01):**
   - Endpoint chỉ có từ static DEX/RN mà chưa bắt live thì `sample_request` và `sample_response` để `null`, `verified: false`.

---

## 3. Validation Gate (Bắt Buộc Trước Khi Sang Workflow 07)
Chạy kiểm tra tự động (tích hợp sẵn trong `references/json_to_md_compiler_template.py --validate-only`):
- [ ] `captured_apis.json` parse JSON hợp lệ, đủ root keys (`app_package`, `app_version`, `captured_at`, `auth_mechanisms`, `endpoints`).
- [ ] Không có 2 endpoint trùng `(method, base_url, path)`.
- [ ] `100%` endpoint có `evidence_sources` không rỗng và thuộc tập hợp lệ (`live_h2`, `live_h1`, `dex_retrofit`, `rn_bundle`, `smali_string`).
- [ ] `100%` endpoint `verified: true` có ít nhất `sample_request` hoặc `sample_response` thật hoặc xác nhận Unidbg.

Nếu **FAIL** bất kỳ mục nào -> **DỪNG**, sửa lại bước thu thập/chuẩn hóa JSON trước khi sinh Markdown.

