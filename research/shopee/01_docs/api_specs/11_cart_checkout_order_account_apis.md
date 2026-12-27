# Shopee Core APIs — Cart, Checkout, PDP, Order, Search, Coins & Account (`com.shopee.vn` v3.86.40)

Nguồn trích xuất trực tiếp từ `v386_decoded` smali (`analysis/extract_core_apis.py` -> `analysis/core_native_apis.txt`, `93` endpoints):

## 1. Giỏ Hàng, Sản Phẩm (PDP) & Thanh Toán (Checkout / Order)
| Endpoint | Chức năng |
|---|---|
| `/api/v4/pdp/get` | Lấy chi tiết sản phẩm (Product Detail Page) |
| `/api/v4/pdp/cart_panel/get` | Lấy bảng chọn phân loại hàng để thêm vào giỏ |
| `/api/v4/cart/add_to_cart` | Thêm sản phẩm vào giỏ hàng |
| `/api/v4/cart/get_item_count` | Đếm số lượng item trong giỏ |
| `/api/v4/cart/get_shop_order` | Lấy danh sách sản phẩm theo shop trong giỏ |
| `/api/v4/cart/checkout` | Chuyển từ Giỏ hàng sang màn Thanh toán |
| `/api/v4/checkout/place_order` | **Đặt hàng (Place Order)** |
| `/api/v4/order/app/buyer/list_type_order_list` | Danh sách đơn hàng người mua |
| `/api/v4/order/app/seller/list_type_order_list` | Danh sách đơn hàng người bán |
| `/api/v4/order/app/checkout_detail` | Chi tiết checkout |
| `/api/v4/order/app/get_checkout_list_by_id_list` | Lấy danh sách checkout theo ID |

## 2. Tìm Kiếm, Shop & Xu
| Endpoint | Chức năng |
|---|---|
| `/api/v4/search/search_page_common` | Tìm kiếm sản phẩm |
| `api/v4/search/search_suggestion` | Gợi ý từ khóa tìm kiếm |
| `api/v2/search/mention` & `mention/default` | Gợi ý mention |
| `api/v4/shop/basic/get_shop_info` | Lấy thông tin cơ bản của Shop |
| `api/v2/coin/get_user_coins` | Lấy số dư Shopee Xu của tài khoản |

## 3. Tài Khoản, Bảo Mật & Thông Tin Thanh Toán
| Endpoint | Chức năng |
|---|---|
| `/api/v2/user/detail` | Lấy thông tin user chi tiết |
| `/api/v2/user/access_token/get/` | Lấy access token |
| `api/v4/account/check_app_admission` | Kiểm tra admission thiết bị/tài khoản |
| `api/v4/account/basic/check_account_exist` | Kiểm tra SĐT đã đăng ký chưa |
| `api/v4/account/basic/get_payment_info` | Lấy thông tin thanh toán của tài khoản |
| `api/v4/account/basic/get_phone_validation_list` | Lấy danh sách phương thức xác thực SĐT |
| `api/v4/account/get_user_login_methods` | Lấy các phương thức đăng nhập |
| `api/v4/account/get_login_nonce` | Lấy nonce đăng nhập |
| `api/v4/account/drawer/get_drawer_data` | Lấy dữ liệu drawer tài khoản |
| `api/v4/account/update_profile` | Cập nhật hồ sơ tài khoản |
| `api/v4/account/management/change_username` | Đổi username |
| `api/v4/account/management/change_password` | Đổi mật khẩu |
| `api/v4/account/management/reset_password_init` & `commit` | Đặt lại mật khẩu |
| `api/v4/account/pre_logout` | Tiền xử lý đăng xuất |

