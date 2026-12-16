# Group: `shopee_live_viewer` (11 endpoints)

## `POST https://live.shopee.vn/api/v1/session/{session_id}/pre_join`
- **ID:** `ep_023` | **Verified:** `False` | **Sources:** `dex_retrofit`
- **Headers:** `X-Livestreaming-Auth, time-type, ls_watch_it, ls_net_unicodeId`
- **Body Schema:**
```json
{
  "session_id": "long"
}
```

## `POST https://live.shopee.vn/api/v1/session/{session_id}/joinv2`
- **ID:** `ep_024` | **Verified:** `False` | **Sources:** `dex_retrofit`
- **Headers:** `X-Livestreaming-Auth, time-type, ls_watch_it, ls_net_unicodeId`
- **Body Schema:**
```json
{
  "session_id": "long"
}
```

## `GET https://live.shopee.vn/api/v1/session/{session_id}/play_url_list`
- **ID:** `ep_025` | **Verified:** `False` | **Sources:** `dex_retrofit`
- **Headers:** `X-Livestreaming-Auth, time-type, ls_net_unicodeId`
- **Query Params:** `{"quality_level_id": "int", "is_origin_stream": "bool", "ver": "int"}`

## `POST https://live.shopee.vn/api/v1/session/{sid}/coin/start`
- **ID:** `ep_026` | **Verified:** `False` | **Sources:** `dex_retrofit`
- **Headers:** `X-Livestreaming-Auth, time-type`
- **Body Schema:**
```json
{
  "sid": "long"
}
```

## `PUT https://live.shopee.vn/api/v1/session/{sid}/coin/checkin`
- **ID:** `ep_027` | **Verified:** `False` | **Sources:** `dex_retrofit`
- **Headers:** `X-Livestreaming-Auth, time-type`
- **Body Schema:**
```json
{
  "sid": "long"
}
```

## `POST https://live.shopee.vn/api/v1/session/{sid}/coin/lock`
- **ID:** `ep_028` | **Verified:** `False` | **Sources:** `dex_retrofit`
- **Headers:** `X-Livestreaming-Auth, time-type`
- **Body Schema:**
```json
{
  "sid": "long"
}
```

## `POST https://live.shopee.vn/api/v1/session/{sid}/coin/can_claim`
- **ID:** `ep_029` | **Verified:** `False` | **Sources:** `dex_retrofit`
- **Headers:** `X-Livestreaming-Auth, time-type`
- **Body Schema:**
```json
{
  "sid": "long"
}
```

## `POST https://live.shopee.vn/api/v1/session/{sid}/coin/claim`
- **ID:** `ep_030` | **Verified:** `False` | **Sources:** `dex_retrofit`
- **Headers:** `X-Livestreaming-Auth, time-type`
- **Body Schema:**
```json
{
  "sid": "long"
}
```

## `POST https://live.shopee.vn/api/v1/voucher/claim`
- **ID:** `ep_031` | **Verified:** `False` | **Sources:** `dex_retrofit`
- **Headers:** `X-Livestreaming-Auth, time-type`
- **Body Schema:**
```json
{
  "promotion_id": "long"
}
```

## `POST https://live.shopee.vn/api/v1/session/{session_id}/like`
- **ID:** `ep_032` | **Verified:** `False` | **Sources:** `dex_retrofit`
- **Headers:** `X-Livestreaming-Auth, time-type`
- **Body Schema:**
```json
{
  "count": "int"
}
```

## `POST https://live.shopee.vn/api/v1/session/{session_id}/exit`
- **ID:** `ep_033` | **Verified:** `False` | **Sources:** `dex_retrofit`
- **Headers:** `X-Livestreaming-Auth, time-type`
