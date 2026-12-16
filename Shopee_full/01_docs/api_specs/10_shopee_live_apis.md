# Shopee Live ("Treo Live") — Full API & Auth Signing (`com.shopee.vn` v3.86.40)

Nguồn trích xuất trực tiếp từ:
- Dynamic Feature APK đã kéo từ máy `R9HR6046KPB`: `tools/gadget_patch/splits_orig/split_dfpluginshopee7.apk` (`classes.dex` -> `analysis/df7_clean_apis.txt`, `199` endpoints)
- Smali `livewrapper` trong `base.apk`: `smali_classes6/com/shopee/live/livewrapper/network/interceptor/b.smali`, `encrypt/a.smali`, `utils/w.smali`, `feature/cdndowngrade/c.smali`
- Live runtime capture: `analysis/live_capture.log`, `analysis/full_feature_capture.log`

---

## 1. Base Domain & Thuật Toán Ký Header `X-Livestreaming-Auth`

- **Base URL chính:** `https://live.shopee.vn/`
- **Video/Feed bổ trợ:** `https://sv.shopee.vn/`
- **CDN Config & Downgrade:** `https://deo.shopeemobile.com/shopee/shopee-toclivestream/download/live/`

### Cách sinh chữ ký `X-Livestreaming-Auth` (từ `b.smali` & `encrypt/a.smali`)
Mọi request gọi vào `live.shopee.vn` đi qua `OkHttp` interceptor `com.shopee.live.livewrapper.network.interceptor.b`:

1. Hiệu chỉnh timestamp từ `szntp` (`GET https://live.shopee.vn/dataapi/dataweb/timestamp/calibration`):
   - `ts_sec = calibrated_ms / 1000`
   - `time-type = "{ts_sec}_{calibration_type}"`
2. Tạo `nonce`:
   - `nonce = "ls_android_v1_10001_{ts_sec}_{UUID.randomUUID()}"`
3. Tạo canonical string trong `encrypt/a.a(request)`:
   - `body_hash`: nếu request có body không rỗng -> hash qua `w.a(body_str)` (hex lowercase dùng `MessageDigest` `com.shopee.messagedigestwrapper.a.TITANIUM`); nếu rỗng -> `""`.
   - `canonical = "{nonce}\n{METHOD}\n{encodedPath}\n{body_hash}\n{encodedQuery.toLowerCase()}"`
4. Ký HMAC-SHA256 Base64 qua native `Aegis`:
   - `sig = Aegis.fire(AEGIS_HMAC_SHA256_BASE64, canonical, "")`
5. Gắn headers:
   - `X-Livestreaming-Auth: {nonce}|{sig}`
   - `time-type: {ts_sec}_{calibration_type}`
   - Các headers/context liên quan trong `livewrapper`: `X-LS-SZ-TOKEN`, `X-LS-IS-NEW-USER`, `X-Livestreaming-Source`, `X-Livestreaming-Moderator`, `X-CSRFToken`, `X-SAP-Type`, Cookie phiên (`SPC_EC`, `shopee_token`, `userid`).

---

## 2. Nhóm API Khởi Tạo & Lấy Danh Sách Phòng Live

| Endpoint | Chức năng |
|---|---|
| `GET /dataapi/dataweb/timestamp/calibration` | Hiệu chỉnh đồng hồ client-server cho chữ ký `X-Livestreaming-Auth` (đã bắt live) |
| `POST /api/v1/full_screen/playlist` | Lấy playlist các phòng live toàn màn hình (đã bắt live) |
| `api/v1/full_screen/session` | Lấy chi tiết session đang phát full screen |
| `api/v1/full_screen/default_tab_config` | Lấy cấu hình tab mặc định |
| `api/v1/full_screen/default_tab_playlist` | Lấy playlist tab mặc định |
| `api/v1/popular_play_list/session` | Lấy danh sách phòng live phổ biến |
| `api/v1/following_host/session_list` | Lấy danh sách shop/host đang follow có live |
| `api/v1/following_host/session_count` | Đếm số host đang follow phát live |
| `api/v1/session_list/refresh_online_session` | Làm mới trạng thái các phòng live đang online |
| `api/v1/lptab/item` | Lấy item trong tab Landing Page Live |
| `api/v1/topscroll` | Lấy danh sách trên thanh cuộn top |

---

## 3. Nhóm API Vào Phòng, Treo Giữ Kết Nối & Rời Phòng

| Endpoint | Chức năng |
|---|---|
| `api/v1/session/{session_id}/pre_join` | Tiền kiểm tra trước khi vào phòng live |
| `api/v1/session/{session_id}/joinv2` | **Vào phòng live chính thức** (lấy metadata phòng, cấu hình coin/voucher/chatroom) |
| `api/v1/session/{session_id}/join_from_source` | Ghi nhận nguồn dẫn vào phòng live |
| `api/v1/session/{session_id}/join_buy_in_live` | Vào luồng mua hàng trong live |
| `api/v1/session/{session_id}/play_url_list` | Lấy danh sách URL luồng phát video (`play-ws`, `play-tx`, `play-spe`, `slice-ws`) |
| `api/v1/play_param/session` | Lấy tham số player của session |
| `api/v1/session/{session_id}/h` | Heartbeat / ping giữ session phòng live |
| `api/v1/session/{session_id}/viewer_report` | Báo cáo trạng thái người xem |
| `api/v1/session/{session_id}/report_quality` | Báo cáo chất lượng luồng xem |
| `api/v1/session/{session_id}/exit` | Rời phòng live |
| `api/v1/fetch/chatroom/{chatroom_id}/message` | Lấy tin nhắn chatroom trong phòng live |

---

## 4. Nhóm API Treo Xem Nhận Xu & Nhiệm Vụ Live (Coin / Reward)

### A. Luồng Xu theo Session (`v1/session/{sid}/coin/*`)
| Endpoint | Chức năng |
|---|---|
| `api/v1/session/{sid}/coin/user_config` | Lấy cấu hình xu của user trong phòng live |
| `api/v1/session/{sid}/coin/rewardinfo` | Lấy thông tin phần thưởng xu đang mở |
| `api/v1/session/{sid}/coin/start` | Bắt đầu đếm ngược nhận xu khi vào phòng |
| `api/v1/session/{sid}/coin/checkin` | Check-in tiến độ xem live |
| `api/v1/session/{sid}/coin/lock` | Khóa lượt nhận xu trước khi claim |
| `api/v1/session/{sid}/coin/can_claim` | Kiểm tra đủ điều kiện nhận xu chưa |
| `api/v1/session/{sid}/coin/claim` | **Nhận (claim) xu** khi hết thời gian đếm ngược |
| `api/v1/coin/session/{sid}/record` | Lịch sử nhận xu trong session |
| `api/v1/session/{sid}/coin/reset` | Reset chu kỳ đếm ngược xu |

### B. Luồng Nhiệm Vụ & Báo Cáo Thời Gian Xem (`v2/reward/live/*`)
| Endpoint | Chức năng |
|---|---|
| `api/v2/reward/live/task/list` | Lấy danh sách nhiệm vụ xem live nhận thưởng |
| `api/v2/reward/live/resd/status` | Kiểm tra trạng thái nhiệm vụ/phần thưởng live |
| `api/v2/biz/reward/live/report/time/round` | **Báo cáo vòng thời gian đang treo xem live** |
| `api/v2/biz/reward/live/report/threshold` | Báo cáo đạt mốc thời gian xem live |
| `api/v2/biz/reward/live/claim` | **Claim phần thưởng** nhiệm vụ xem live |

*(Các endpoint phụ phía host/hệ thống reward: `api/v1/reward/session/{sid}/check`, `detail`, `start`, `give_out`, `terminate`)*

---

## 5. Nhóm API Săn Voucher, Mưa Lì Xì & Quay Thưởng Trong Live

| Endpoint | Chức năng |
|---|---|
| `api/v1/session/{session_id}/voucher/init` | Khởi tạo danh sách voucher trong phòng live |
| `api/v1/session/{session_id}/voucher` | Lấy danh sách voucher của phòng |
| `api/v1/session/{session_id}/voucher/show` | Lấy voucher đang ghim/hiển thị |
| `/api/v1/session/{session_id}/voucher/show/config` | Cấu hình hiển thị voucher |
| `api/v1/session/{session_id}/voucher/detail` | Chi tiết voucher trong live |
| `api/v1/session/{session_id}/voucher/resident` | Voucher thường trực trong phòng |
| `api/v1/session/{session_id}/voucher/auto_show` | Tự động hiện voucher |
| `api/v1/session/{session_id}/voucher/smart_voucher` | Smart voucher trong live |
| `api/v1/voucher/claim` | **Lưu/Claim voucher trong phòng live** |
| `api/v1/session/{session_id}/lucky_rain` | Tham gia / lấy thông tin Mưa Xu (`lucky_rain`) |
| `api/v1/session/{session_id}/super_rain` | Tham gia / lấy thông tin Siêu Mưa Xu (`super_rain`) |
| `api/v1/draw/session/{session_id}/list` | Danh sách vòng quay / lucky draw |
| `api/v1/draw/session/{session_id}/play` | Tham gia quay thưởng |
| `api/v1/draw/claim_status/{draw_id}` | Kiểm tra trạng thái nhận thưởng draw |

---

## 6. Nhóm API Tương Tác & Mua Hàng Trong Live

| Endpoint | Chức năng |
|---|---|
| `api/v1/session/{session_id}/like` | Thả tim phòng live |
| `api/v1/session/{session_id}/follow/{shop_id}` | Follow shop đang live |
| `api/v1/session/{session_id}/follow/{shop_id}/campaign` | Kiểm tra chiến dịch quà follow shop |
| `api/v1/session/{session_id}/follow/{shop_id}/claim` | Nhận thưởng khi follow shop trong live |
| `api/v1/session/{session_id}/message` | Gửi bình luận trong phòng live |
| `api/v1/session/{session_id}/msg/share` | Gửi thông báo chia sẻ phòng live |
| `api/v1/session/{session_id}/share_link` | Tạo link chia sẻ phòng live |
| `api/v1/session/{session_id}/atc` | Thêm sản phẩm từ live vào giỏ hàng |
| `api/v1/session/{session_id}/item_buy_now` | Mua ngay sản phẩm trong live |
| `api/v1/session/{session_id}/sp_items` & `more_items` | Lấy danh sách sản phẩm trong giỏ live |

---

## 7. CDN Downgrade Fallback (từ `cdndowngrade/c.smali`)

Khi server live quá tải, app fallback sang JSON tĩnh trên CDN:
- `/livestream-degrade-{env}-{cid}/fullscreen_playlist.json`
- `/livestream-degrade-{env}-{cid}/fullscreen_session.json`
- `/livestream-degrade-{env}-{cid}/popular_play_list_session.json`
- `/livestream-degrade-{env}-{cid}/session_{session_id}_join.json`
- `/livestream-degrade-{env}-{cid}/session_{session_id}_play_param.json`
- `/livestream-degrade-{env}-{cid}/session_{session_id}_play_url_list.json`


---

## 8. Luồng Host Treo Live Auto & Đẩy Luồng OBS / RTMP / SRT (Decoded từ `split_dfpluginshopee7.apk`)

Nguồn xác thực Retrofit HTTP method & params: `analysis/inspect_df7_obs_deep.py` -> [df7_obs_deep.txt](file:///c:/Users/KAI/Desktop/ROOT_Shopee/analysis/df7_obs_deep.txt) (`classes.dex` trong `split_dfpluginshopee7.apk`).

### A. Quy trình 6 bước Tạo Phiên Live & Lấy Link RTMP/SRT đẩy từ OBS / FFmpeg
Tất cả request gọi vào `https://live.shopee.vn/`, bắt buộc ký `X-Livestreaming-Auth` + `time-type` + Cookie phiên (`SPC_EC`, `shopee_token`, `userid`).

1. **Kiểm tra cấu hình Host (`host_config`):**
   - `GET api/v1/host_config`
   - Header: `ls_net_unicodeId`
   - Query: `live_type`
2. **Tạo / lấy phiên Preview (`session_id`, `push_url_list`, `push_addr_list`, `usersig`, `chatroom_id`):**
   - `GET api/v2/session/preview?uuid=<uuid>&product_type=<type>&facebook_page_id=<id>`
   - Hoặc `GET api/v1/session/{session_id}/preview` (Header: `ls_net_unicodeId`, QueryMap)
   - Trả về `LiveStreamingPreviewEntity`: chứa `session` (`session_id`, `room_id`, `chatroom_id`, `push_url`, `play_url`, `status`, `is_test`), `push_url_list`, `push_addr_list`, `usersig`, `agoraParams`, `rtcParams`.
3. **Cập nhật thông tin phòng & giỏ hàng Live (tùy chọn):**
   - `PUT api/v1/session/{session_id}` (JSON body: title, cover_pic, description...)
   - `PUT api/v1/session/{session_id}/add_items` (JSON body: danh sách sản phẩm gắn giỏ live)
   - `POST api/v1/session/{session_id}/update_live_type` (JSON body: đổi `live_type`)
4. **Lấy / làm mới URL đẩy luồng RTMP / SRT (`push_url_list` & `push_param`):**
   - `GET api/v1/session/{session_id}/push_url_list`
     - Headers: `ls_net_unicodeId`, `live-push-sdk-type`
     - Query: `ver`, `push_records`
     - Trả về `PushUrlListEntity`:
       - `push_url_list`: danh sách URL đẩy luồng (RTMP / SRT của Tencent Cloud `TXLivePusher` — tách `rtmp://domain/app/` làm **Server** và `<stream_id>?txSecret=...&txTime=...` làm **Stream Key** trong OBS / FFmpeg!)
       - `push_addr_list`: danh sách địa chỉ push chi tiết
       - `push_control`: `{ sdk, push_retry_times, push_retry_interval }`
   - `GET api/v1/session/{session_id}/push_param?live_type=...&version=...`
     - Trả về `PushParamEntity`: `push_addr_list`, `push_quality_level_list`, `quality_policy`, `transmission_config`, `push_control`.
5. **Đẩy luồng Video từ OBS / FFmpeg & Kích hoạt Go Live:**
   - Đẩy video vào `push_url_list[0]` bằng **OBS Studio** (Settings -> Stream -> Custom -> Server + Stream Key) hoặc **FFmpeg** (`ffmpeg -re -stream_loop -1 -i video.mp4 -c copy -f flv "<push_url>"`).
   - Gọi `POST api/v2/session/{session_id}/live` (hoặc `POST api/v1/session/{session_id}/live`) với `Content-type:application/json;charset=UTF-8`, Header `ls_net_unicodeId` (và `live-push-sdk-type` ở v1) để mở phòng live công khai.
   - Nếu phòng đang ở test phase: gọi `POST api/v1/session/{session_id}/normal_phase` để chuyển sang live chính thức.
6. **Kết thúc phiên Live:**
   - `POST api/v1/session/{session_id}/end` (Header `live-push-sdk-type` nếu cần).

### B. Cơ Chế Treo Live Auto 24/7: Heartbeat & Vượt Cảnh Báo Không Có Host (`NoHostVerification`)
Để phiên live **không bị Shopee tự động ngắt** khi treo video lặp bằng OBS/FFmpeg:

1. **Heartbeat định kỳ của Host (`HeartbeatRepository`):**
   - `POST https://live.shopee.vn/api/v1/session/{session_id}/h`
   - Không cần body (`@POST("api/v1/session/{session_id}/h")`, chỉ truyền `@Path("session_id")` + header `X-Livestreaming-Auth`, `time-type`).
2. **Polling trạng thái Dashboard:**
   - `GET api/v1/session/{session_id}/dashboard_polling_data`
3. **Xử lý cảnh báo "Không có người dẫn / AFK" (`NoHostVerificationMsg`):**
   - Khi hệ thống phát hiện không có tương tác/chuyển động host, IM đẩy `NoHostVerificationMsg` (`popup_id`, `severity`, `title`, `description`, `violation_cnt`).
   - App xác nhận còn người trực qua:
     `POST api/v1/session/{session_id}/no_host_verification/confirm` (JSON body).
4. **Cập nhật chất lượng & giữ tương tác phụ:**
   - `POST api/v1/session/{session_id}/report_quality` (Header `live-push-sdk-type`, JSON body)
   - `POST api/v1/session/{session_id}/show` (ghim sản phẩm nổi bật)
   - `POST api/v1/session/{session_id}/message` (gửi bình luận giữ tương tác)

---

## 9. Chi Tiết Tham Số Query / Header / JSON Body Từng Endpoint & Kiến Trúc VCam (Video Input Không Dùng Camera)

Nguồn xác thực trực tiếp từ `tools/gadget_patch/df7_decoded/smali/` (`analysis/df7_bodies_exact.txt`, `analysis/df7_json_keys.txt`, `LiveAnchorPreviewPageRepository.smali`, `qcverification/e.smali`, `teststream/l.smali`, `heartbeat/h.smali`).

### A. Bảng Tham Số Đầy Đủ Cho Từng Endpoint Host / VCam

#### 1) `GET api/v1/host_config`
- **Headers:** `X-Livestreaming-Auth`, `time-type`, `ls_net_unicodeId` (`long`)
- **Query:** `live_type` (`int`)

#### 2) `GET api/v2/session/preview` (Tạo phiên & lấy `session_id` + `push_url_list`)
- **Query:**
  - `uuid` (`string`)
  - `product_type` (`int`, optional)
  - `facebook_page_id` (`string`, optional)
- **Hoặc `GET api/v1/session/{session_id}/preview`:**
  - **Header:** `ls_net_unicodeId` (`long`)
  - **Path:** `session_id` (`long`)
  - **QueryMap:** `uuid`, `ver`, `facebook_page_id`...

#### 3) `GET api/v1/session/{session_id}/push_url_list` (Lấy link RTMP / SRT đẩy video)
- **Headers:** `ls_net_unicodeId` (`long`), `live-push-sdk-type` (`int`)
- **Path:** `session_id` (`long`)
- **Query:**
  - `ver` (`int`)
  - `push_records` (`string`)
- **Response (`PushUrlListEntity`):** `push_url_list` (`List<String>` — link `rtmp://...` hoặc `srt://...`), `push_addr_list`, `push_control` (`sdk`, `push_retry_times`, `push_retry_interval`).

#### 4) `GET api/v1/session/{session_id}/push_param`
- **Headers:** `ls_net_unicodeId` (`long`)
- **Path:** `session_id` (`long`)
- **Query:** `live_type` (`int`), `version` (`int`)
- **Response (`PushParamEntity`):** `push_addr_list`, `push_quality_level_list`, `quality_policy`, `transmission_config`, `push_control`.

#### 5) `PUT api/v1/session/{session_id}` (Cập nhật tiêu đề phòng live)
- **Path:** `session_id` (`long`)
- **JSON Body** (`LiveAnchorPreviewPageRepository.smali`):
```json
{
  "title": "Tên phòng live",
  "just_update_title": true
}
```

#### 6) `PUT api/v1/session/{session_id}/add_items` (Gắn sản phẩm vào giỏ live)
- **Path:** `session_id` (`long`)
- **Body:** `RequestBody` JSON danh sách item gắn vào phiên live.

#### 7) `POST api/v1/session/{session_id}/update_live_type` (Đổi loại live)
- **Path:** `session_id` (`long`)
- **JSON Body** (`LiveAnchorPreviewPageRepository.smali`):
```json
{
  "product_type": 0
}
```

#### 8) `POST api/v2/session/{session_id}/live` (Kích hoạt Go Live chính thức)
- **Headers:** `Content-type: application/json;charset=UTF-8`, `ls_net_unicodeId` (`long`), `X-Livestreaming-Auth`, `time-type`
- **Path:** `session_id` (`long`)
- **JSON Body** (`LiveAnchorPreviewPageRepository.smali` L152–L417):
```json
{
  "title": "Tiêu đề live",
  "subtitle": "",
  "description": "",
  "cover_pic": "hash_anh_bia",
  "device_id": "<SPC_CLIENTID / device_id>",
  "domain_id": 0,
  "product_type": 0,
  "costmode": 0,
  "is_test": false,
  "notify_followers": true,
  "rcmd_auth": true,
  "facebook_page_id": ""
}
```
*(Nếu dùng `POST api/v1/session/{session_id}/live` thì thêm header `live-push-sdk-type` (`int`). Nếu mở test phase rồi chuyển sang live thật thì gọi `POST api/v1/session/{session_id}/normal_phase` với `domain_id`, `facebook_page_id`, `notify_followers`.)*

#### 9) `POST api/v1/session/{session_id}/h` (Heartbeat giữ phòng live)
- **Headers:** `X-Livestreaming-Auth`, `time-type`
- **Path:** `session_id` (`long`)
- **Body:** **Không có body** (`@POST("api/v1/session/{session_id}/h")`)
- **Chu kỳ:** Mặc định `10` giây/lần (`h.smali`: `const/16 p1, 0xa` -> `h = 10`).

#### 10) `POST api/v1/session/{session_id}/no_host_verification/confirm` (Vượt cảnh báo treo máy / AFK)
- **Path:** `session_id` (`long`)
- **JSON Body** (`qcverification/e.smali` L112–L141):
```json
{
  "popup_id": "<popup_id từ NoHostVerificationMsg>",
  "client_timestamp": 1795618500000
}
```

#### 11) `POST api/v1/session/{session_id}/report_quality` & `POST api/v1/session/{session_id}/end`
- `report_quality`: Header `live-push-sdk-type` (`int`), Path `session_id`, Body JSON thông số chất lượng luồng.
- `end`: Header `live-push-sdk-type` (`int`, ở `core/network/a`), Path `session_id`, không body.

---

### B. Hai Kiến Trúc Làm VCam (Đưa Video MP4 Vào Live Không Dùng Camera Điện Thoại)

1. **Hướng 1 — VCam Headless qua API + FFmpeg / OBS (Tối ưu nhất, không cần điện thoại):**
   - Tool Python/C# giữ cookie + ký `X-Livestreaming-Auth` (gọi `libshpssdk` / `Aegis` qua **Unidbg** giống guide ở [08_cart_checkout_and_unidbg_guide.md](file:///c:/Users/KAI/Desktop/ROOT_Shopee/dump_request/08_cart_checkout_and_unidbg_guide.md)).
   - Luồng chạy tự động:
     1. `GET api/v2/session/preview` -> lấy `session_id` và `push_url_list[0]` (link `rtmp://...` / `srt://...`).
     2. (Nếu cần làm mới URL) `GET api/v1/session/{session_id}/push_url_list`.
     3. Bật **FFmpeg** (hoặc **OBS Studio**) đẩy file video lặp vô tận thẳng vào `push_url_list[0]`:
        `ffmpeg -re -stream_loop -1 -i input.mp4 -c:v libx264 -preset veryfast -b:v 2500k -c:a aac -f flv "<push_url>"`
     4. Gọi `POST api/v2/session/{session_id}/live` với JSON body ở trên để mở phòng live.
     5. Vòng lặp ngầm mỗi **10 giây**: gọi `POST api/v1/session/{session_id}/h` (kèm xử lý `no_host_verification/confirm` nếu nhận `NoHostVerificationMsg`).
   - **Ưu điểm:** 1 PC/VPS có thể treo nhiều luồng live video MP4 cùng lúc mà không cần camera hay màn hình điện thoại.

2. **Hướng 2 — VCam Trên Thiết Bị Android Thật (Dành cho máy Root + LSPosed):**
   - Nếu muốn mở trực tiếp app Shopee trên Android nhưng phát từ video MP4 thay camera:
     - Dùng module Xposed/LSPosed VCam (hook `Camera2` / `SurfaceTexture` / `MediaCodec` của `com.shopee.vn`) để feed frame từ `/sdcard/Movies/virtual.mp4` vào camera pipeline của `TXLivePusher`.
     - Khi đó app Shopee tự xử lý toàn bộ chữ ký `Aegis` / `libshpssdk.so`, `HeartbeatRepository` và `push_url_list` như người dùng thật.
