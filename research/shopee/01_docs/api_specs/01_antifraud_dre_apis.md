# 01 — Anti-Fraud, Risk Engine (DRE/MINT) & Patronus APIs

## 1. `POST https://patronus.idata.shopeemobile.com/event-receiver/api/v4/vn`
Kênh thu thập **Device Telemetry & Fingerprint chính** (Protobuf nhị phân).

- **Headers thực tế bắt được:**
  - `x-spc-df`: `8f9705dbea41012e`
  - `x-sap-ri`: `d3f1066be451a1d01c69871701f106c2ede312801f29a343b8a4`
  - `af-ac-enc-sz-token`: `gu/XugKBbOaSK+oN0/AcDA==|...|uoEG6e3bT0OqwieG|08|1`
  - `x-csrftoken`: `3KMqS15FqDRYWMxdKBlmzUEwQzwsFF7y`
  - `x-shopee-client-timezone`: `Asia/Ho_Chi_Minh`
  - `user-agent`: `okhttp/3.12.4 app_type=1 platform=native_android os_ver=30 appver=38640`
- **Các trường giải mã được trong Protobuf Body:**
  - Package & Version: `com.shopee.vn`, `3.86.40`
  - Bundle/RN commit: `@0.0.260529-80f32d2bcdd4ab39571a8e6722cf27e3b57ab646-80f32d2-beta`
  - UUID 1 (Session/GAID): `a8f5b570-f45a-4ec4-8c19-fbec1f688c95`
  - UUID 2 (Install/Instance): `cf4f07a6-9865-421c-8e47-857787a6429e`
  - Thiết bị: `Brand/samsung Model/sm-a025f OSVer/30 Manufacturer/samsung`
  - Client ID: `cLBMkkbhqAQ8Rwb01trXmi6RIPLu/nEKYLN8ntLRc6E=`
  - SIM / Nhà mạng: `Vietnamobile`, MCC/MNC: `45205`
  - Local IP: `192.168.1.5`
  - Timezone & Region: `GMT+07:00`, `VN`
  - Device Fingerprint: `8f9705dbea41012e_unknown`
  - Hardware/DRM Hex ID: `00fd8f2183928c2eb7c1c8...`

---

## 2. `POST https://mall.shopee.vn/api/v4/dre/get_dre_modules`
Lấy danh sách các module **DRE (Dynamic Risk Engine)** cần tải về máy.
- **Headers:** `af-ac-enc-sz-token`, `x-sap-ri`, `x-csrftoken`, `cookie` (`SPC_CLIENTID`, `UA`, `shopee_app_version=38640`), `x-shopee-client-timezone`.

### Các DRE Module được tải ngay sau đó:
- `GET https://app-vn.deo.susercontent.com/shopee/shopee-dre-live-vn/searchModule/android/90/de87f8f67f01a20335c4206de801489f`
- `GET https://app-vn.deo.susercontent.com/shopee/shopee-dre-live-vn/mePage/android/90/af53d618eb42df60a4542354380e0902`
- `GET https://app-vn.deo.susercontent.com/shopee/shopee-dre-live-vn/chatModule/android/90/38cc92930ecdf29ed4db02f2b1bcecea`

---

## 3. `POST https://mall.shopee.vn/api/v4/account/check_app_admission`
Kiểm tra điều kiện chấp nhận ứng dụng / thiết bị khi khởi động.
- **Headers:** `shopee_http_dns_mode: 1`, `x-sap-ri`, `af-ac-enc-sz-token`, `x-csrftoken`, `cookie`.

---

## 4. `POST https://data-rep.livetech.shopee.vn/dataapi/dataweb/event/reportPB`
Gửi báo cáo hiệu năng khởi chạy & **nguồn kích hoạt app (Referrer)** dạng Protobuf:
- Chứa các mốc thời gian: `eStart`, `bResume`, `eResume`, `firstDraw`, `enterAnimationComplete`, `onFocusWindowChange`.
- **Dấu vết ADB:** `"get_referrer":"android-app://com.android.shell"`, `"reflect_referrer":"com.android.shell"`, `"activity_name":"HomeActivity"`, `"page_id":"Homepage"`.

---

## 5. `POST https://msdk.shopee.vn/api/v1/...`
- `POST https://msdk.shopee.vn/api/v1/algorithm/get_matched_algorithm_infos` (gọi 3 lần khi khởi động)
- `POST https://msdk.shopee.vn/api/v1/resource/file/model/list`
- Dùng để đồng bộ model/thuật toán cho MSDK (`libNornTarget.so` / `libGXAnalyzeDREAndroid.so`).

