# 09 — API Voucher & Promotion (Shopee v3.86.40)

## 1. Các Endpoint Voucher Đã Xác Thực Trong Smali & Live Capture
- `POST https://mall.shopee.vn/api/v4/homepage/save_vouchers` — Lưu danh sách voucher trên trang chủ / banner.
- `GET  https://mall.shopee.vn/api/v4/homepage/get_new_user_voucher_bar` — Lấy thanh voucher người dùng mới *(đã bắt live trong `live_capture.log`)*.
- `POST https://mall.shopee.vn/api/v4/chat/claim_voucher` — Nhận/claim voucher qua luồng Chat.
- `POST https://mall.shopee.vn/api/v4/chat/get_voucher` — Lấy thông tin voucher trong Chat.
- `GET  https://mall.shopee.vn/api/v4/chat/get_insurance_voucher` — Lấy voucher bảo hiểm trong Chat.

## 2. Kiến Trúc Trang Ví Voucher & Add Voucher Khi Checkout (`@shopee-rn/voucher-pages`)
- Các màn hình **Thêm / Lưu / Áp dụng Voucher** trong giỏ hàng và thanh toán được Shopee chạy bằng **React Native** (không nằm cứng trong DEX smali):
  - `@shopee-rn/voucher-pages/VOUCHER_WALLET_CHECKOUT_PAGE`
  - `@shopee-rn/voucher-pages/VOUCHER_WALLET_HOME_PAGE`
  - `@shopee-rn/voucher-pages/VOUCHER_WALLET_LANDING_PAGE?voucherCode=`
  - `/rn/@shopee-rn/seller-voucher/VOUCHER_SELECTION`
- Các bundle RN này được tải động từ `https://app-vn.deo.susercontent.com/shopee/shopee-rn-live-vn/android/` (danh sách hash khai báo trong `bundle_configs.json`).

## 3. Lưu Ý Khi Gọi API Add/Save Voucher
- Mọi request gọi vào `mall.shopee.vn/api/v4/...` đều bắt buộc đi kèm:
  - Cookie phiên đã đăng nhập (`SPC_EC`, `SPC_U`, `SPC_ST`, `SPC_CLIENTID`, `SPC_F`),
  - `x-csrftoken`, `af-ac-enc-sz-token`, `x-sap-ri`, và 4 header đa hình `x-sap-sec` do `libshpssdk.so` ký (xem [08_cart_checkout_and_unidbg_guide.md](file:///c:/Users/KAI/Desktop/ROOT_Shopee/dump_request/08_cart_checkout_and_unidbg_guide.md)).


## 4. Full API Ví Voucher, Nhập Mã & Áp Mã (Bóc từ `voucher-modules.bundle`)
Trích xuất từ `analysis/rn_unpacked2/voucher-modules.bundle` & `voucher-modules--rn-voucher-sdk.bundle`:

### A. Nhập mã & Lưu / Claim Voucher theo Code (`save_*_by_voucher_code`)
| Endpoint | Chức năng |
|---|---|
| `POST /api/v2/voucher_wallet/save_platform_voucher_by_voucher_code` | Lưu voucher toàn sàn bằng mã code |
| `POST /api/v2/voucher_wallet/save_shop_voucher_by_voucher_code` | Lưu voucher của shop bằng mã code |
| `POST /api/v2/voucher_wallet/claim_and_validate_voucher_by_code` | Claim và kiểm tra hợp lệ voucher theo code |
| `POST /api/v2/voucher_wallet/validate_platform_voucher_by_voucher_code` | Kiểm tra điều kiện áp dụng voucher sàn theo code |
| `POST /api/v2/voucher_wallet/validate_shop_voucher_by_voucher_code` | Kiểm tra điều kiện áp dụng voucher shop theo code |
| `POST /api/v2/voucher_wallet/save_voucher_market_type` | Lưu voucher theo loại market |
| `POST /api/v2/voucher_wallet/batch_get_vouchers_by_promotion_id` | Lấy hàng loạt voucher theo `promotion_id` |

### B. Lấy Danh Sách, Gợi Ý & Kiểm Tra Voucher trong Giỏ / Checkout
| Endpoint | Chức năng |
|---|---|
| `POST /api/v2/voucher_wallet/get_user_voucher_list_type` | Lấy danh sách voucher trong ví user |
| `GET /api/v4/voucher_wallet/get_user_voucher_list_meta` | Lấy metadata danh sách voucher của user |
| `POST /api/v2/voucher_wallet/get_recommend_platform_voucher` | Gợi ý voucher sàn tốt nhất cho đơn hàng |
| `POST /api/v2/voucher_wallet/get_recommend_shop_voucher` | Gợi ý voucher shop cho đơn hàng |
| `POST /api/v2/voucher_wallet/get_shop_vouchers_by_shopid` | Lấy danh sách voucher theo `shopid` |
| `POST /api/v4/voucher_wallet/validate_voucher_for_mini_cart` | Kiểm tra voucher hợp lệ cho mini cart |
| `POST /api/v4/voucher_wallet/list_valid_and_used_shopee_plus_user_vouchers` | Liệt kê voucher Shopee+ còn hạn / đã dùng |
| `POST /api/v4/voucher_wallet/validate_voucher_draw` | Kiểm tra voucher quay thưởng |
| `POST /api/v2/voucher_wallet/validate_and_update_vouchers_for_voucher_draw` | Validate & cập nhật voucher cho lượt quay |
| `GET /api/v4/mpi/rcmd/get_recommended_vouchers_by_model_id` | Gợi ý voucher theo `model_id` |
| `POST /api/v4/promotion/get_cart_upsell_voucher_counter_and_items` | Lấy bộ đếm và sản phẩm upsell voucher trong giỏ |
| `POST /api/v2/voucher_wallet/create_voucher_share_link` | Tạo link chia sẻ voucher |
| `POST /api/v2/voucher_wallet/mark_partner_voucher` | Đánh dấu partner voucher |
