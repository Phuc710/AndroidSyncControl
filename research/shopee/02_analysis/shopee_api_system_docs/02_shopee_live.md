# Group: `shopee_live` (3 endpoints)

## `GET https://live.shopee.vn/dataapi/dataweb/timestamp/calibration`
- **ID:** `ep_008` | **Verified:** `True` | **Sources:** `live_h2`

## `POST https://live.shopee.vn/api/v1/full_screen/playlist`
- **ID:** `ep_009` | **Verified:** `True` | **Sources:** `live_h2`
- **Headers:** `X-Livestreaming-Auth, time-type, X-LS-SZ-TOKEN`
- **Body Schema:**
```json
{
  "ctx_id": "string",
  "device_id": "string",
  "page_no": "int"
}
```

## `POST https://sv.shopee.vn/api/v2/user/live/info`
- **ID:** `ep_010` | **Verified:** `True` | **Sources:** `live_h2`
