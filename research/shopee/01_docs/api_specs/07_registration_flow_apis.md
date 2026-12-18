# 07 — Luồng API Đăng Ký Tài Khoản Shopee (`0583991783`) & Chốt Chặn `90309999`

Nguồn dữ liệu thực nghiệm: [reg_flow_capture.log](file:///c:/Users/KAI/Desktop/ROOT_Shopee/analysis/reg_flow_capture.log) + `SSL_read` live capture trên máy `R9HR6046KPB`.

---

## 1. API Kiểm Tra Số Điện Thoại Đăng Ký
- **Endpoint:** `POST https://mall.shopee.vn/api/v4/account/basic/check_account_exist`
- **Request Body:**
```json
{
  "phone": "84583991783",
  "input": "phone",
  "scenario": 3
}
```
  *(Trong đó `scenario: 3` là luồng Đăng ký mới bằng số điện thoại).*

- **Headers Bắt Buộc:**
  - `x-api-source`: `rn`
  - `referer`: `https://mall.shopee.vn`
  - `x-csrftoken`: `MnZuqtX3s3ADTaCs0joHQQ6oWbWyczWX`
  - `af-ac-enc-sz-token`: `5GY6RjElJjTmZbhuSmoGiw==|...|InS08apcAgNdl9Qx|08|1`
  - `x-sap-ri`: `05fa066b73e20ad24ccc191f010d212f6e5ff0a3ede2f8c36805`
  - **4 Header đa hình (Polymorphic `x-sap-sec`) sinh động bởi `libshpssdk.so` cho riêng request này:**
    - `4e7959f1`: `vhHhE0Zo5Yo/skIBUy+RMrkIwTb=`
    - `2204e231`: `iZS3ibg+...` (~1.4 KB payload mã hóa chứa toàn bộ dấu vân tay máy & kiểm tra toàn vẹn)
    - `ca45c744`: `lUP/VDU9zvjWI0soOpE05ZlVhSU=`
    - `23a60e72`: `wrCYQ2eRkp0kyz2LuRpKRBC0wmb=`

---

## 2. Kết Quả Server Trả Về (`SSL_read`)
```json
{
  "5": false,
  "2": false,
  "0": 2,
  "3": 90309999,
  "error": 90309999,
  "1": "422f173c317-e4cf-45e9-aa3f-e5568cc62068",
  "9": true
}
```
- **Giải mã lỗi `90309999`:** Giao diện hiển thị `"Uiiii, có lỗi rồi! Bạn vui lòng thử lại nhé."` và chặn ngay trước bước chọn phương thức OTP (**Zalo / Call / SMS**).
- **Nguyên nhân:** `libshpssdk.so` đã phát hiện bản APK hiện tại bị **ký lại bằng debug key** (lệch chữ ký gốc + lỗi Play Integrity) và có **`libfrida-gadget.so` trong `/proc/self/maps`**, từ đó gắn cờ vào header mã hóa `2204e231` khiến backend Shopee từ chối bằng mã `90309999`.

---

## 3. Ghi Chú Cho Tool Auto Reg
- Muốn đi qua được `check_account_exist` để tới bước chọn **Zalo / Call / SMS** và nhập OTP 6 số trên máy thật, **không thể dùng APK patch Frida/re-sign** (sẽ dính `90309999`).
- Phải dùng **APK gốc chữ ký chính chủ Shopee** (đang được backup nguyên vẹn 3 file trong `tools/gadget_patch/splits_orig/`).

---

## 4. Toàn Bộ Endpoint OTP / Zalo / Voice Call / SMS Trích Xuất Từ `v3.86.40`
- `POST https://mall.shopee.vn/api/v4/account/basic/check_account_exist` — Kiểm tra SĐT đã có tài khoản hay chưa (`scenario: 3`).
- `POST https://mall.shopee.vn/api/v4/account/get_login_nonce` — Lấy nonce phiên đăng nhập/đăng ký.
- `POST https://mall.shopee.vn/api/v4/account/get_user_login_methods` — Lấy các phương thức đăng nhập khả dụng của tài khoản.
- `POST https://mall.shopee.vn/api/v4/otp/get_settings_v2` — Lấy danh sách kênh nhận OTP khả dụng (Zalo, Tin nhắn SMS, Cuộc gọi tự động, WhatsApp).
- `POST https://mall.shopee.vn/api/v4/otp/send_vcode` — Gửi mã OTP 6 số theo kênh đã chọn (Zalo / SMS / Voice Call).
- `POST https://mall.shopee.vn/api/v4/otp/verify_vcode` — Xác minh 6 số OTP người dùng nhập.
- `POST https://mall.shopee.vn/api/v2/authentication/check_captcha` & `/api/v0/captcha` — Xác thực mảnh ghép CAPTCHA (`NEW_CAPTCHA`).

1. Base Domain & Thuật Toán Ký X-Livestreaming-Auth
Base URL: https://live.shopee.vn/
Interceptor ký request: b.smali + a.smali:
Lấy timestamp hiệu chuẩn từ GET https://live.shopee.vn/dataapi/dataweb/timestamp/calibration -> time-type: {ts_sec}_{calibration_type}.
Tạo nonce = "ls_android_v1_10001_{ts_sec}_{UUID}".
Canonical string: "{nonce}\n{METHOD}\n{encodedPath}\n{body_hash}\n{encodedQuery.toLowerCase()}" (nếu có body thì hash qua w.a() dùng MessageDigest TITANIUM trong w.smali).
Ký bằng Aegis.fire(AEGIS_HMAC_SHA256_BASE64, canonical, "") -> gắn header X-Livestreaming-Auth: {nonce}|{sig} cùng X-LS-SZ-TOKEN, X-CSRFToken, X-Livestreaming-Source, SPC_EC, shopee_token, userid.
2. Luồng API Treo Live & Nhận Xu / Nhiệm Vụ
Lấy danh sách phòng live:
POST https://live.shopee.vn/api/v1/full_screen/playlist (đã bắt live)
api/v1/full_screen/session, api/v1/popular_play_list/session, api/v1/following_host/session_list
Vào phòng & Giữ session:
api/v1/session/{session_id}/pre_join -> api/v1/session/{session_id}/joinv2
api/v1/session/{session_id}/play_url_list & api/v1/play_param/session
api/v1/session/{session_id}/h (ping/heartbeat session), api/v1/session/{session_id}/viewer_report, api/v1/session/{session_id}/exit
Treo xem nhận Xu (v1/session/{sid}/coin/*):
coin/user_config -> coin/rewardinfo -> coin/start -> coin/checkin -> coin/lock -> coin/can_claim -> coin/claim -> coin/record
Nhiệm vụ & Báo cáo thời gian xem (v2/reward/live/*):
api/v2/reward/live/task/list & api/v2/reward/live/resd/status
api/v2/biz/reward/live/report/time/round (báo cáo vòng thời gian xem)
api/v2/biz/reward/live/report/threshold (báo cáo đạt mốc)
api/v2/biz/reward/live/claim (nhận thưởng)
Săn Voucher, Mưa Xu & Tương tác trong Live:
Voucher: api/v1/session/{session_id}/voucher/init, voucher, voucher/show, voucher/detail, api/v1/voucher/claim
Mưa xu & Lucky Draw: lucky_rain, super_rain, api/v1/draw/session/{session_id}/list, draw/session/{session_id}/play, draw/claim_status/{draw_id}
Tương tác: like, follow/{shop_id}, follow/{shop_id}/claim, message, msg/share, atc, item_buy_now