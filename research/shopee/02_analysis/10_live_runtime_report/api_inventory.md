# Danh Sách Toàn Bộ API, Headers & Payloads Thu Được Từ Live Runtime

Nguồn dữ liệu: [live_capture.log](file:///c:/Users/KAI/Desktop/ROOT_Shopee/analysis/live_capture.log) (bắt qua `SSL_write` trên `libssl.so` + giải mã HTTP/2 HPACK).

---

## 1. Thư Viện Bảo Mật & Native Modules Đã Nạp (`54` modules app)

| Module | Vai trò quan trọng | Exports chính |
|---|---|---|
| `libshpssdk.so` | Sinh chữ ký bảo mật request (`x-sap-ri`, `x-sap-sec`, `af-ac-enc-sz-token`) | `JNI_OnLoad`, `VERS_1.0` |
| `libGXAnalyzeDREAndroid.so` | **MINT / DRE Risk Engine** (phân tích hành vi & thiết bị) | `JNI_OnLoad` |
| `libNornTarget.so` | Module native bảo vệ/kiểm tra môi trường | — |
| `libmmkv.so` | Lưu trữ key-value tốc độ cao (cache token/trạng thái) | — |
| `libbytehook.so`, `libshadowhook.so`, `libjnihook.so`, `libshook.so` | Các thư viện hook nội bộ của Shopee (anti-cheat / APM / crash) | — |

---

## 2. Toàn Bộ HTTP/2 & HTTP/1.1 Endpoints Đã Bắt Được

### A. Nhóm Anti-Fraud, Risk Engine (DRE) & Device Telemetry
| Method | Endpoint | Dữ liệu quan trọng gửi đi |
|---|---|---|
| `POST` | `https://patronus.idata.shopeemobile.com/event-receiver/api/v4/vn` | Header `x-spc-df: 8f9705dbea41012e`, `x-sap-ri`, `af-ac-enc-sz-token`. Body Protobuf chứa: `com.shopee.vn`, `3.86.40`, 2 UUID (`a8f5b570-...`, `cf4f07a6-...`), `Brand/samsung Model/sm-a025f OSVer/30`, `SPC_CLIENTID`, nhà mạng `Vietnamobile`, MCC/MNC `45205`, Local IP `192.168.1.5`, `GMT+07:00`, `VN`, `8f9705dbea41012e_unknown`, DRM/ID hex `00fd8f2183928c2eb7c1c8...`. |
| `POST` | `https://mall.shopee.vn/api/v4/dre/get_dre_modules` | Lấy cấu hình các module DRE động từ server. |
| `GET` | `https://app-vn.deo.susercontent.com/shopee/shopee-dre-live-vn/searchModule/android/90/de87f8f67f01a20335c4206de801489f` | Tải rule/script DRE cho màn hình Tìm kiếm. |
| `GET` | `https://app-vn.deo.susercontent.com/shopee/shopee-dre-live-vn/mePage/android/90/af53d618eb42df60a4542354380e0902` | Tải rule/script DRE cho tab Tôi (Me/Account). |
| `GET` | `https://app-vn.deo.susercontent.com/shopee/shopee-dre-live-vn/chatModule/android/90/38cc92930ecdf29ed4db02f2b1bcecea` | Tải rule/script DRE cho Chat. |
| `POST` | `https://mall.shopee.vn/api/v4/account/check_app_admission` | Kiểm tra điều kiện chấp nhận app / tài khoản khi khởi động. |
| `POST` | `https://apm.tracking.shopee.vn/v4/event_batch` | Gửi batch telemetry hiệu năng & hành vi (`x-spc-df`, `af-ac-enc-sz-token`, payload nén gzip). |
| `POST` | `https://data-rep.livetech.shopee.vn/dataapi/dataweb/event/reportPB` | Báo cáo sự kiện Protobuf: thời gian khởi chạy (`eStart`, `bResume`, `firstDraw`), `get_referrer: android-app://com.android.shell`, `reflect_referrer: com.android.shell`, `HomeActivity`. |

### B. Nhóm Tracking / Analytics / Log
| Method | Endpoint | Ghi chú |
|---|---|---|
| `POST` | `https://ubt.tracking.shopee.vn/v4/event_batch` | User Behavior Tracking batch |
| `POST` | `https://ubta.tracking.shopee.vn/v4/event_batch` | UBT Analytics batch |
| `POST` | `https://ubt.tracking.shopee.vn/v4/tss/affiliate/event_batch` | Tracking affiliate |
| `POST` | `https://ubta.tracking.shopee.vn/v4/tss/install/event_batch` | Tracking install attribution |
| `POST` | `https://ubt.tracking.shopee.vn/v4/tss/install/event_batch` | Tracking install attribution |
| `GET` | `https://log-collector.shopee.vn/app/get_log_config_list` | Lấy cấu hình thu thập log (`nonstr`, `user_id`, `signature`) |
| `GET` | `https://live-apm.shopee.vn/apmapi/v1/timestamp` | Đồng bộ timestamp server APM |
| `GET` | `https://live.shopee.vn/dataapi/dataweb/timestamp/calibration` | Hiệu chuẩn thời gian cho token/event |

### C. Nhóm Cấu Hình, A/B Test & Nghiệp Vụ App
| Method | Endpoint | Dữ liệu / Ghi chú |
|---|---|---|
| `POST` | `http://ccms.shopee.io/core/app/diff` & `/core/app/diff_v2` & `/core/app/nodes` | Gửi `deviceFingerprint` (Base64 của `<ssaid>_unknown`), `deviceId` (`SPC_CLIENTID`), `devices: samsung_sm-a025f`, `abi: armeabi-v7a`, `api: 30`, `brand: samsung`. |
| `POST` | `https://shopee.vn/api/v4/abtest/traffic/get_client_experiments` | Gửi `device_fingerprint`, `device_id`, `device_model`, `version_tag`. |
| `GET` | `https://mall.shopee.vn/api/v4/platform/get_ft_v2?userid=0&brand_name=samsung&model=sm-a025f&os_version=11` | Lấy feature toggles theo model & OS. |
| `POST` | `https://mall.shopee.vn/api/v4/banner/batch_list_by_spaces` | Tải banner trang chủ (`RN-VN-HOME_FLOATING`). |
| `GET` | `https://mall.shopee.vn/api/v4/itemcard/set/elements?set_ids=2,3,14` | Tải thành phần hiển thị thẻ sản phẩm. |
| `POST` | `https://sv.shopee.vn/api/v2/mix/unify/preload` & `/api/v2/preload/info` | Preload video/feed (`ctx_id` chứa `SPC_CLIENTID`). |
| `POST` | `https://msdk.shopee.vn/api/v1/algorithm/get_matched_algorithm_infos` & `/api/v1/resource/file/model/list` | Cấu hình thuật toán/model MSDK. |
| `POST` | `https://endpoint-vn.mms.susercontent.com/api/v1/configs` | Cấu hình MMS media. |

### D. Nhóm CDN / Static Assets
- `https://deo.shopeemobile.com/shopee/shopee-fe-live-sg/ccms/debug.json`
- `https://cdngarenanow-a.akamaihd.net/shopee/shopee-fe-live-sg/ccms/sentry.json`
- `https://deo.shopeemobile.com/shopee/shopee-rn-live-vn/android/bundle_configs.json`
- `https://deo.shopeemobile.com/shopee/shopee-toclivestream/download/live/ls_cg.json`
- `https://cdn.scredit.sg/vn/offline_packages/promotion/live/1711520808037.zip`
- `https://cs.deo.shopeemobile.com/shopee/shopee-cs-live-vn/static/helpcenterfe/csfe-helpcenter-client-h5-5c3478d775d3cb95eb9310cbed69755e499a59be.zip`
- `https://qdown-sp-vn.vod.susercontent.com/api/v4/11110124/mms/...mp4`
- `http://cf.shopee.vn/file/29801b6590d87aad58958b8618f20493`

---

## 3. Tất Cả Security Headers & Cookies Quan Trọng Đã Xác Thực

| Tên Header / Cookie | Giá trị mẫu thực tế | Đặc tính & Nguồn gốc |
|---|---|---|
| `af-ac-enc-sz-token` | `gu/XugKBbOaSK+oN0/AcDA==\|pfB+abag/...\|uoEG6e3bT0OqwieG\|08\|1` | Token chống gian lận mới trên v3.86.40 (thay đổi sau mỗi lần cài mới / wipe). |
| `x-sap-ri` | `32f1066bc41e7f628ed3151f015dc4380f47adfb44f312e6424a` | Request ID 52 ký tự hex do `libshpssdk.so` sinh động cho mỗi API request. |
| `x-spc-df` | `8f9705dbea41012e` | Device Fingerprint 16-hex (trùng với tiền tố trước `_unknown` trong `deviceFingerprint` Base64). |
| `SPC_CLIENTID` | `cLBMkkbhqAQ8Rwb01trXmi6RIPLu/nEKYLN8ntLRc6E=` | Định danh client do app sinh và lưu local (đổi khi `pm clear` / gỡ cài lại). |
| `SPC_AFTID` | `feda2cae-...` | Anti-Fraud Token ID gắn trong cookie. |
| `SPC_SEC_SI` | `v1-TWM3VlhlQnI0RHA5S...` | Session security cookie. |
| `x-csrftoken` | `3KMqS15FqDRYWMxdKBlmzUEwQzwsFF7y` | CSRF token đồng bộ với phiên. |

