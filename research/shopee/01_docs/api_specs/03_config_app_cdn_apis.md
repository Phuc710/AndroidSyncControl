# 03 — Config, A/B Test, App Feed & CDN APIs

## 1. Cấu Hình Thiết Bị & A/B Testing (Gửi Rõ Thông Tin Máy)
- `POST http://ccms.shopee.io/core/app/diff` & `/core/app/diff_v2` & `/core/app/nodes` (HTTP/1.1)
  - **Headers:** `CCMS-APP-appkey: e0WxlNsI`, `CCMS-APP-timestamp`, `CCMS-APP-auth-param`, `CCMS-APP-auth-signature`.
  - **Body JSON:**
    - `meta`: `userId: 0`, `APP Version: "38640"`, `RN Version: "7.24.8"`, `region: "VN"`, `deviceFingerprint: "OGY5NzA1ZGJlYTQxMDEyZV91bmtub3du"` (Base64 của `8f9705dbea41012e_unknown`), `deviceId: "MBQVCqDA7bcNXExQznHZCCv8C5mhMZUGfJQFVzHsFfY="`.
    - `tag`: `devices: "samsung_sm-a025f"`, `abi: "armeabi-v7a"`, `api: "30"`, `brand: "samsung"`.
- `POST https://shopee.vn/api/v4/abtest/traffic/get_client_experiments`
  - **Headers:** `x-sap-ri`, `af-ac-enc-sz-token`, `x-csrftoken`, `cookie` (`SPC_SEC_SI`).
  - **Body JSON:** `device_fingerprint`, `device_id`, `device_model: "samsung SM-A025F"`, `app_language: "vi_VN"`, `version_tag`.
- `GET https://mall.shopee.vn/api/v4/platform/get_ft_v2?userid=0&brand_name=samsung&model=sm-a025f&os_version=11`
  - Lấy feature flags theo model & OS.

## 2. Nghiệp Vụ Trang Chủ & Media
- `POST https://mall.shopee.vn/api/v4/banner/batch_list_by_spaces` (`{"spaces":[{"space_key":"RN-VN-HOME_FLOATING"}]}`)
- `GET https://mall.shopee.vn/api/v4/itemcard/set/elements?set_ids=2,3,14`
- `POST https://sv.shopee.vn/api/v2/mix/unify/preload?os_type=2&system_version=30&sdk_version=1.104.1.20261106183922780&model=samsung%20SM-A025F&android_performance=312`
  - Body chứa `ctx_id` ghép từ `SPC_CLIENTID` + timestamp.
- `POST https://sv.shopee.vn/api/v2/preload/info`
- `POST https://sv.shopee.vn/api/v2/mix/unify/foryou` (Shopee Video For You)
- `POST https://live.shopee.vn/api/v1/full_screen/playlist` (Shopee Live)
- `POST https://sv.shopee.vn/api/v2/drama/tab/bubble`
- `POST https://sv.shopee.vn/api/v2/check_banner_tag_relation`
- `GET https://sv.shopee.vn/api/v2/post/control_info/list`
- `POST https://endpoint-vn.mms.susercontent.com/api/v1/configs`
- `GET https://deo.shopeemobile.com/shopee/shopee-android-live-vn/in-app-update-config/vn/play/config.json`

## 3. CDN & Tài Nguyên Tĩnh
- `https://deo.shopeemobile.com/shopee/shopee-fe-live-sg/ccms/debug.json`
- `https://cdngarenanow-a.akamaihd.net/shopee/shopee-fe-live-sg/ccms/sentry.json`
- `https://deo.shopeemobile.com/shopee/shopee-rn-live-vn/android/bundle_configs.json`
- `https://deo.shopeemobile.com/shopee/shopee-toclivestream/download/live/ls_cg.json`
- `https://cdn.scredit.sg/vn/offline_packages/promotion/live/1711520808037.zip`
- `https://cs.deo.shopeemobile.com/shopee/shopee-cs-live-vn/static/helpcenterfe/csfe-helpcenter-client-h5-5c3478d775d3cb95eb9310cbed69755e499a59be.zip`
- `https://qdown-sp-vn.vod.susercontent.com/api/v4/11110124/mms/vn-11110124-6vas9-mt4zjpqf6ghx59.16004151789458558.mp4`
- `http://cf.shopee.vn/file/29801b6590d87aad58958b8618f20493`

