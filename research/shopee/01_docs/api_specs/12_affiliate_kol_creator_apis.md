# 12 — API Affiliate, KOL / Content Creator & Lấy Sản Phẩm Từ Shopee App (`v3.86.40`)

Nguồn trích xuất trực tiếp từ `analysis/base_retrofit_apis.json` (`424` Retrofit endpoints trong `base.apk`), `smali_classes15/com/shopee/sz/luckyvideo/publishvideo/product/`, và `analysis/df7_clean_apis.txt`.

---

## 1. API Lấy Hoa Hồng & Thông Tin Affiliate Sản Phẩm
- **Endpoint:** `POST /api/v1/affiliate/item/list` *(domain `sv.shopee.vn`, class `com/shopee/sz/luckyvideo/publishvideo/product/service/a.smali`)*
- **Request Body** (`data/i.smali`):
```json
{
  "uid": 123456789,
  "shop_item_ids": [
    { "shop_id": 111111, "item_id": 222222 }
  ],
  "need_item_info": true
}
```
- **Response** (`data/j.smali` -> `data/l.smali` -> `data/c.smali`):
```json
{
  "items": [
    {
      "item": { "...": "chi tiết sản phẩm" },
      "affiliate": {
        "comm_rate": 1000,
        "campaign_info": { "...": "chiến dịch hoa hồng" },
        "free_sample_info": { "...": "mẫu thử miễn phí" }
      }
    }
  ]
}
```

---

## 2. API Quét KOL / Content Creator Đang Live & Video Xu Hướng
| Method & Endpoint | Nguồn / Chức Năng |
|---|---|
| `POST https://live.shopee.vn/api/v1/full_screen/playlist` | Lấy danh sách phòng Live đang phát (`session_id`, `uid`, `shop_id`, `room_id`, `username`) — **đã test sống `HTTP 200`** tại `analysis/verified_responses/03_fullscreen_playlist.json` |
| `POST /api/v1/full_screen/default_tab_playlist` | Lấy playlist tab mặc định |
| `POST /api/v2/mix/unify/foryou` | Lấy feed Video Creator + sản phẩm gắn giỏ xu hướng |
| `POST /api/v2/mix/unify/autolanding/foryou` | Lấy feed Video tự động khi vào tab |
| `GET /api/v2/user/detail` | Lấy thông tin chi tiết của KOL / Creator |
| `GET https://live.shopee.vn/api/v1/session/{session_id}/sp_items` | Lấy danh sách sản phẩm gắn trong giỏ Live của Creator |
| `GET https://live.shopee.vn/api/v1/session/{session_id}/more_items` | Phân trang thêm sản phẩm trong giỏ Live |
| `GET https://live.shopee.vn/api/v1/session/{session_id}/ranking_entry` | Lấy thông tin xếp hạng trong phiên Live |
| `POST /api/v4/unisearch/search` | Tìm kiếm sản phẩm / creator |
| `GET /api/v2/unisearch/search_item_for_clip` | Tìm kiếm sản phẩm để gắn clip Affiliate |
| `GET /api/v4/pdp/get` | Lấy giá, tồn kho, lượt bán chi tiết của sản phẩm (`mall.shopee.vn`) |

---

## 3. Các Màn Hình RN & WebView Chứa Bảng Xếp Hạng GMV / KOL
- `@shopee-rn/livestreaming/LEADER_BOARD_V2`
- `@shopee-rn/creator/STREAMER_TASK`
- `@shopee-rn/lucky-video/PRODUCT_SELECT_V2`
- WebView Creator / Affiliate (`https://creator.shopee.vn` / `https://affiliate.shopee.vn`)

*(Các API bảng xếp hạng GMV chi tiết nằm trong RN bundle động hoặc WebView H5; để bắt sống chính xác endpoint GMV cần mở trực tiếp mục Shopee Tiếp thị liên kết / Bảng xếp hạng Creator trên bản `signed_v15` có Frida Gadget hoặc giải nén `.plugin.7z` tương ứng.)*

