# Workflow 07: Biên Dịch Tài Liệu Markdown Từ JSON Đã Kiểm Chứng

## 1. Mục Tiêu
Sinh trọn bộ tài liệu Markdown sạch, phân nhóm theo tính năng, **100% dữ liệu lấy từ `captured_apis.json` đã qua Validation Gate**.

---

## 2. Cấu Trúc Thư Mục Tài Liệu Đầu Ra
```text
docs_api_<app_name>/
├── 00_README_INDEX.md         # Tổng quan app, base domains, thống kê verified vs static
├── 01_auth_and_signing.md     # Cookie, token, headers bảo mật & thuật toán ký Unidbg
└── 02_<group>.md              # Mỗi nhóm nghiệp vụ (auth, cart, live, voucher...) 1 file riêng
```

---

## 3. Lệnh Biên Dịch Tự Động (JSON -> Markdown)
Sử dụng script chuẩn [json_to_md_compiler_template.py](file:///c:/Users/KAI/Desktop/ROOT_Shopee/.agents/skills/app-api-reverse-hook/references/json_to_md_compiler_template.py):
```powershell
# Bước 1: Kiểm chứng JSON trước
python .agents\skills\app-api-reverse-hook\references\json_to_md_compiler_template.py --input analysis\captured_apis.json --validate-only

# Bước 2: Biên dịch sang thư mục Markdown
python .agents\skills\app-api-reverse-hook\references\json_to_md_compiler_template.py --input analysis\captured_apis.json --out-dir dump_request_generated
```

---

## 4. Verification Gate Cuối
- [ ] Số lượng endpoint trong toàn bộ các file `.md` khớp `100%` với `len(data["endpoints"])` trong `captured_apis.json`.
- [ ] Không có endpoint nào ngoài JSON bị chèn thủ công.
- [ ] Toàn bộ đường dẫn file tham chiếu (`file:///...`) trong `00_README_INDEX.md` đều tồn tại thực tế trên ổ đĩa.

