# `Shopee_full` — Shopee Reverse Engineering, Hooking, Signing & Automation Workspace

Thư mục gom toàn bộ tài nguyên nghiên cứu, bắt API, ký native Unidbg, vá APK và công cụ tự động hóa Shopee (`com.shopee.vn` v3.86.40), tách biệt hoàn toàn khỏi source code chính `src/AndroidSyncControl/`.

---

## Cấu Trúc Thư Mục Chuẩn Senior

```text
Shopee_full/
├── README.md                          # Tổng quan & bản đồ thư mục
├── 01_docs/                           # Tài liệu kỹ thuật API & ghi chú
│   ├── api_specs/                     # Bộ tài liệu API chi tiết (00 -> 12: DRE, Tracking, Auth, Voucher, Live VCam, Affiliate/KOL)
│   └── notes/                         # Ghi chú & roadmap (Note.md, a.md, docs.md, roadmap.md, dump.txt)
├── 02_analysis/                       # Dữ liệu trích xuất, JSON schema, logs, response thật & binary .so
│   ├── shopee_full_apis.json          # Nguồn JSON chuẩn hóa (54 unified endpoints, đã pass schema validation)
│   ├── base_retrofit_apis.json        # 424 Retrofit endpoints trích trực tiếp từ base.apk
│   ├── verified_responses/            # Full JSON response test thật từ live.shopee.vn (HTTP 200)
│   ├── shopee_api_system_docs/        # Bộ Markdown biên dịch tự động từ shopee_full_apis.json
│   └── native_bins/                   # Thư viện native đã tách (libshopeeaegis.so, libshpssdk.so)
├── 03_hooks_and_capture/              # Toàn bộ script Frida pure-native SSL/HTTP2, deep probe & intercept
│   ├── frida/                         # Tài nguyên Frida
│   ├── frida_agent/                   # Agent JS/TS
│   └── frida_*.py / shopee_intercept.py / auto_tour_capture.py / shopee_ssl_bypass.js
├── 04_automation_tools/               # Công cụ tự động hóa thực chiến
│   ├── shopee_qr_login.py             # Tool QR Login lấy full Cookie phiên không cần root
│   ├── bypass_shopee.py               # Tool làm sạch telemetry, proxy :0, .turing.dat, xoay IP di động
│   ├── auto_auth_engine.py            # Engine tự động hóa auth
│   ├── auto_control_phone.ps1         # Script điều khiển thiết bị qua ADB
│   └── launchers/                     # Các file .bat khởi chạy nhanh
├── 05_signing_unidbg/                 # Môi trường Unidbg (đã build & test pass AegisSignerTest ký X-Livestreaming-Auth)
├── 06_apk_and_patching/               # Bộ APK gốc (splits_orig), APK vá Frida Gadget (signed_v15), smali decoded & apk_tools
└── 07_flash_and_root/                 # Công cụ root/flash (Magisk-v27.0.zip, Odin3)
```

---

## Liên Kết Skill Liên Quan (Trong `.agents/skills/`)
- Bộ skill chuyên Shopee: [.agents/skills/shopee-api-exploit/SKILL.md](file:///c:/Users/KAI/Desktop/ROOT_Shopee/.agents/skills/shopee-api-exploit/SKILL.md)
- Bộ skill tổng quát cho mọi app (`Hook -> JSON -> Markdown`): [.agents/skills/app-api-reverse-hook/SKILL.md](file:///c:/Users/KAI/Desktop/ROOT_Shopee/.agents/skills/app-api-reverse-hook/SKILL.md)

