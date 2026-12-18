# 04 — Giải Phẫu Security Headers, Cookies & Định Danh

## 1. Bảng Tổng Hợp Security Headers
| Header | Tần suất | Giá trị thực tế | Cơ chế & Hành vi quan sát được |
|---|---|---|---|
| `af-ac-enc-sz-token` | 35/35 H2 | `gu/XugKBbOaSK+oN0/AcDA==\|pfB+abag/...\|uoEG6e3bT0OqwieG\|08\|1` | Token chống gian lận mới trên v3.86.40. Thay đổi hoàn toàn giữa 2 lần cài đặt/wipe sạch (`W6duu7UM...` -> `gu/XugKB...`). |
| `x-sap-ri` | 19/35 H2 | `bbf1066baa4bea93c47e4d170111fc474627070fc2fe1448e219` | Chuỗi 52 hex sinh mới cho từng request gọi vào API Shopee (`libshpssdk.so`). |
| `x-spc-df` | 8/35 H2 | `8f9705dbea41012e` | Per-app SSAID (16-hex). Khớp chính xác với `deviceFingerprint` (`8f9705dbea41012e_unknown`). Trên Android 8+ Non-Root, giá trị này được OS gắn theo signing key và không đổi khi chỉ sửa `settings put secure android_id`. |
| `x-csrftoken` | 17/35 H2 | `3KMqS15FqDRYWMxdKBlmzUEwQzwsFF7y` | Token CSRF phiên hiện tại. |
| `x-shopee-client-timezone` | 35/35 H2 | `Asia/Ho_Chi_Minh` | Múi giờ hệ thống. |
| `shopee_http_dns_mode` | 6/35 H2 | `1` | Cờ bật HTTP DNS nội bộ của Shopee. |
| `user-agent` | 35/35 H2 | `okhttp/3.12.4 app_type=1 platform=native_android os_ver=30 appver=38640` | Chứa `os_ver`, `appver`, `platform`, hoặc `Dalvik/2.1.0 (... SM-A025F Build/RP1A.200720.012)`. |

## 2. Cookies Định Danh
- `SPC_CLIENTID`: Đổi từ `MBQVCqDA7bcNXExQznHZCCv8C5mhMZUGfJQFVzHsFfY=` sang `cLBMkkbhqAQ8Rwb01trXmi6RIPLu/nEKYLN8ntLRc6E=` sau khi gỡ cài lại.
- `SPC_AFTID`: `feda2cae-...` (Anti-Fraud Token ID).
- `SPC_SEC_SI`: `v1-TWM3VlhlQnI0RHA5S...` (Session Security Token).
- `UA`: `Shopee%20Android%20Beeshop%20locale%2Fvi%20version%3D38640%20appver%3D38640`.

