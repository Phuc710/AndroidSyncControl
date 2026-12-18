# Group: `shopee_live_host` (11 endpoints)

## `GET https://live.shopee.vn/api/v1/host_config`
- **ID:** `ep_012` | **Verified:** `False` | **Sources:** `dex_retrofit`
- **Headers:** `X-Livestreaming-Auth, time-type, ls_net_unicodeId`
- **Query Params:** `{"live_type": "int"}`

## `GET https://live.shopee.vn/api/v2/session/preview`
- **ID:** `ep_013` | **Verified:** `False` | **Sources:** `dex_retrofit`
- **Headers:** `X-Livestreaming-Auth, time-type`
- **Query Params:** `{"uuid": "string", "product_type": "int", "facebook_page_id": "string"}`

## `GET https://live.shopee.vn/api/v1/session/{session_id}/push_url_list`
- **ID:** `ep_014` | **Verified:** `False` | **Sources:** `dex_retrofit`
- **Headers:** `X-Livestreaming-Auth, time-type, ls_net_unicodeId, live-push-sdk-type`
- **Query Params:** `{"ver": "int", "push_records": "string"}`

## `GET https://live.shopee.vn/api/v1/session/{session_id}/push_param`
- **ID:** `ep_015` | **Verified:** `False` | **Sources:** `dex_retrofit`
- **Headers:** `X-Livestreaming-Auth, time-type, ls_net_unicodeId`
- **Query Params:** `{"live_type": "int", "version": "int"}`

## `PUT https://live.shopee.vn/api/v1/session/{session_id}`
- **ID:** `ep_016` | **Verified:** `False` | **Sources:** `dex_retrofit`
- **Headers:** `X-Livestreaming-Auth, time-type`
- **Body Schema:**
```json
{
  "title": "string",
  "just_update_title": "boolean"
}
```

## `PUT https://live.shopee.vn/api/v1/session/{session_id}/add_items`
- **ID:** `ep_017` | **Verified:** `False` | **Sources:** `dex_retrofit`
- **Headers:** `X-Livestreaming-Auth, time-type`
- **Body Schema:**
```json
{
  "items": "array"
}
```

## `POST https://live.shopee.vn/api/v2/session/{session_id}/live`
- **ID:** `ep_018` | **Verified:** `False` | **Sources:** `dex_retrofit`
- **Headers:** `X-Livestreaming-Auth, time-type, ls_net_unicodeId, Content-type`
- **Body Schema:**
```json
{
  "title": "string",
  "subtitle": "string",
  "description": "string",
  "cover_pic": "string",
  "device_id": "string",
  "domain_id": "int",
  "product_type": "int",
  "costmode": "int",
  "is_test": "boolean",
  "notify_followers": "boolean",
  "rcmd_auth": "boolean",
  "facebook_page_id": "string"
}
```

## `POST https://live.shopee.vn/api/v1/session/{session_id}/h`
- **ID:** `ep_019` | **Verified:** `False` | **Sources:** `dex_retrofit`
- **Headers:** `X-Livestreaming-Auth, time-type`

## `POST https://live.shopee.vn/api/v1/session/{session_id}/no_host_verification/confirm`
- **ID:** `ep_020` | **Verified:** `False` | **Sources:** `dex_retrofit`
- **Headers:** `X-Livestreaming-Auth, time-type`
- **Body Schema:**
```json
{
  "popup_id": "string",
  "client_timestamp": "long"
}
```

## `GET https://live.shopee.vn/api/v1/session/{session_id}/dashboard_polling_data`
- **ID:** `ep_021` | **Verified:** `False` | **Sources:** `dex_retrofit`
- **Headers:** `X-Livestreaming-Auth, time-type`

## `POST https://live.shopee.vn/api/v1/session/{session_id}/end`
- **ID:** `ep_022` | **Verified:** `False` | **Sources:** `dex_retrofit`
- **Headers:** `X-Livestreaming-Auth, time-type, live-push-sdk-type`
