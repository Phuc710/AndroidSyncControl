# 08 — API Giỏ Hàng / Thanh Toán & Lộ Trình `unidbg` Cho `libshpssdk.so`

## 1. API Cart / Checkout / Order Trích Xuất Từ Shopee v3.86.40 (`v386_decoded`)
- `POST /api/v4/cart/add_to_cart`
- `POST /api/v4/cart/checkout`
- `GET  /api/v4/cart/get_item_count`
- `POST /api/v4/cart/get_shop_order`
- `POST /api/v4/checkout/place_order`
- `POST /api/v4/order/app/checkout_detail`
- `POST /api/v4/order/app/get_checkout_list_by_id_list`
- `POST /api/v4/order/app/buyer/list_type_order_list`
- `POST /api/v4/order/app/seller/list_type_order_list`

---

## 2. Tổng Hợp Toàn Bộ Kiến Trúc Chống Phát Hiện & Hướng Chạy Tool Auto Reg

### A. Tại sao APK patch Frida bị chặn `90309999`, còn APK gốc vượt qua?
- Trên bản patch (`inject_v15_splits.py`), `libshpssdk.so` phát hiện:
  1. Chữ ký APK khác chứng chỉ chính chủ Shopee + Play Integrity fail,
  2. `libfrida-gadget.so` nằm trong `/proc/self/maps`,
  3. Các cờ `init.svc.adbd=running` & `sys.usb.state=mtp,adb`.
- Khi chuyển về **bộ 3 APK gốc chính chủ (`splits_orig/`)**, tài khoản `zl59fcefcc` (`0583991783`) đã:
  - Qua `check_account_exist`,
  - Giải CAPTCHA -> chọn **Cuộc gọi tự động** -> nhận OTP 6 số -> **Đăng nhập thành công** (`Thành viên`, Giỏ hàng, Voucher hoạt động bình thường).

### B. Cách chạy Tool Auto Reg / Request API trực tiếp trên PC (dùng `tools/unidbg`)
Để gọi thẳng các API trên (`check_account_exist`, `otp/send_vcode`, `otp/verify_vcode`, `cart/checkout`, `place_order`) từ Python/C# trên PC mà **không bị `90309999`**:
1. Dùng `tools/unidbg` (`zhkl0228/unidbg` đã clone sẵn) load `tools/gadget_patch/splits_orig/base.apk` + `libshpssdk.so` (`armeabi-v7a`).
2. Kế thừa `AbstractJni` trong `unidbg` để cung cấp môi trường giả lập sạch (fake `ro.build.*`, `android_id`, `ASensorManager`, `Netlink MAC`, loại bỏ `adbd`/`frida` khỏi `/proc/self/maps`).
3. Gọi hàm native sinh chữ ký trong `com.shopee.shpssdk.SHPSSDK` để lấy:
   - `x-sap-ri` (52 hex)
   - 4 header đa hình `x-sap-sec` (3 token 28 ký tự + 1 payload ~1.4 KB)
   - `af-ac-enc-sz-token`
4. Bọc thành Local HTTP RPC server (`127.0.0.1:xxxx`) để tool Python/C# gọi ký header trước khi gửi request bằng `impersonator` / TLS chuẩn.

