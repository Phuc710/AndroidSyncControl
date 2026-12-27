---
name: app-api-reverse-hook
description: >
  Bộ kỹ năng chuẩn Senior để hook, reverse-engineer và bắt FULL API của BẤT KỲ ứng dụng Android nào
  (Native OkHttp/Cronet, React Native Hermes, Flutter, Dynamic Feature Splits, Native .so signing).
  Bắt buộc thu thập và chuẩn hóa dữ liệu thành JSON có cấu trúc trước, kiểm chứng schema xong mới sinh tài liệu Markdown.
triggers:
  - "hook app"
  - "bắt full api"
  - "reverse api app"
  - "app-api-reverse-hook"
  - "hook bắt json"
  - "export api json markdown"
---

# `app-api-reverse-hook` — Universal Android API Reverse & Hook Suite (v1.0.0)

Bộ skill chuẩn kỹ sư Senior dùng cho **mọi ứng dụng Android** (Zero Hardcoding, SRP: **mỗi file 1 chức năng**, tuân thủ **SC-11 Verified Knowledge** & **SC-12 Real State Only**).

---

## 1. Cấu Trúc Thư Mục Chuẩn

```text
app-api-reverse-hook/
├── SKILL.md                  # Orchestrator & cây quyết định tổng thể
├── VERSION                   # Phiên bản bộ skill (1.0.0)
├── rules/                    # Các quy tắc bất biến (Safety, Evidence, Anti-Crash)
├── workflows/                # 7 bước thực thi độc lập (mỗi file 1 chức năng)
└── references/               # JSON Schema & Python templates chạy thực tế
```

---

## 2. Quy Trình Thực Thi Bắt Buộc (Strict Pipeline)

```text
[01 Recon & Strategy]
        │
        ├── (Runtime Hook) ──> [02 Frida Root/Non-Root] ──> [03 Native SSL/H2 Capture]
        │                                                             │
        ├── (Static RE)    ──> [04 DEX Retrofit & RN/DF Extractor] ───┼──> [06 JSON Collector & Validator]
        │                                                             │            │
        └── (Signing .so)  ──> [05 Unidbg Native Signer Harness] ─────┘            ▼ (Gate PASS)
                                                                           [07 JSON -> Markdown]
```

**Gate Cốt Tử:** Tuyệt đối **KHÔNG** viết tài liệu Markdown từ trí nhớ hoặc đoán endpoint/field. Mọi endpoint phải đi qua bước xuất **`captured_apis.json`** (vượt qua Validation Gate ở `workflows/06` theo schema `references/captured_apis.schema.json`) rồi mới chạy `workflows/07` để sinh Markdown.

---

## 3. Danh Mục Rules, Workflows & References

### A. Rules (Bắt buộc tuân thủ trước mọi thao tác)
- [01-evidence-first-json.md](file:///c:/Users/KAI/Desktop/ROOT_Shopee/.agents/skills/app-api-reverse-hook/rules/01-evidence-first-json.md) — Luật Evidence-First: mọi API phải có nguồn xác thực trong JSON trước khi xuất Markdown.
- [02-nonroot-vs-root-safety.md](file:///c:/Users/KAI/Desktop/ROOT_Shopee/.agents/skills/app-api-reverse-hook/rules/02-nonroot-vs-root-safety.md) — Luật bảo toàn phiên đăng nhập & phân nhánh Root vs Non-Root.
- [03-anti-crash-and-ssl-bypass.md](file:///c:/Users/KAI/Desktop/ROOT_Shopee/.agents/skills/app-api-reverse-hook/rules/03-anti-crash-and-ssl-bypass.md) — Luật tránh `SIGSEGV` Java Bridge trên ARMv7/Android 11+ & xử lý SSL Pinning.

### B. Workflows (1 File = 1 Chức Năng)
1. [01_target_recon_and_strategy.md](file:///c:/Users/KAI/Desktop/ROOT_Shopee/.agents/skills/app-api-reverse-hook/workflows/01_target_recon_and_strategy.md) — Khảo sát thiết bị, APK splits, framework & chọn chiến lược.
2. [02_frida_injection_root_and_nonroot.md](file:///c:/Users/KAI/Desktop/ROOT_Shopee/.agents/skills/app-api-reverse-hook/workflows/02_frida_injection_root_and_nonroot.md) — Gắn Frida Server (Root) hoặc vá Split APK nhúng Frida Gadget (Non-Root).
3. [03_ssl_http2_and_native_capture.md](file:///c:/Users/KAI/Desktop/ROOT_Shopee/.agents/skills/app-api-reverse-hook/workflows/03_ssl_http2_and_native_capture.md) — Hook `SSL_write`/`SSL_read`, giải mã HTTP/2 HPACK & HTTP/1.1.
4. [04_static_dex_and_bundle_extractor.md](file:///c:/Users/KAI/Desktop/ROOT_Shopee/.agents/skills/app-api-reverse-hook/workflows/04_static_dex_and_bundle_extractor.md) — Giải mã Retrofit DEX annotations, Hermes RN `.plugin.7z` & Dynamic Feature APK.
5. [05_native_signing_unidbg_harness.md](file:///c:/Users/KAI/Desktop/ROOT_Shopee/.agents/skills/app-api-reverse-hook/workflows/05_native_signing_unidbg_harness.md) — Tìm hàm ký trong `.so` và dựng Unidbg harness chạy thật trên PC/Server.
6. [06_json_schema_collector_and_validator.md](file:///c:/Users/KAI/Desktop/ROOT_Shopee/.agents/skills/app-api-reverse-hook/workflows/06_json_schema_collector_and_validator.md) — Chuẩn hóa, gộp trùng và kiểm tra hợp lệ `captured_apis.json`.
7. [07_json_to_markdown_docgen.md](file:///c:/Users/KAI/Desktop/ROOT_Shopee/.agents/skills/app-api-reverse-hook/workflows/07_json_to_markdown_docgen.md) — Biên dịch bộ tài liệu Markdown từ `captured_apis.json` đã kiểm chứng.

### C. References (Schema & Code Mẫu Thực Chiến)
- [captured_apis.schema.json](file:///c:/Users/KAI/Desktop/ROOT_Shopee/.agents/skills/app-api-reverse-hook/references/captured_apis.schema.json) — JSON Schema chuẩn cho toàn bộ API & Auth signing.
- [frida_ssl_h2_template.py](file:///c:/Users/KAI/Desktop/ROOT_Shopee/.agents/skills/app-api-reverse-hook/references/frida_ssl_h2_template.py) — Script mẫu pure-native `SSL_write`/`SSL_read` + HTTP/2 HPACK parser xuất thẳng JSON.
- [dex_retrofit_extractor_template.py](file:///c:/Users/KAI/Desktop/ROOT_Shopee/.agents/skills/app-api-reverse-hook/references/dex_retrofit_extractor_template.py) — Script mẫu đọc binary `classes.dex` bóc Retrofit `@GET`/`@POST`/`@Path`/`@Query`/`@Header`/`@Body` xuất JSON.
- [json_to_md_compiler_template.py](file:///c:/Users/KAI/Desktop/ROOT_Shopee/.agents/skills/app-api-reverse-hook/references/json_to_md_compiler_template.py) — Script mẫu validate `captured_apis.json` và render bộ Markdown hoàn chỉnh.
