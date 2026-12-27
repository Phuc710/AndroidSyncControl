# Group: `antifraud_dre` (4 endpoints)

## `POST https://patronus.idata.shopeemobile.com/event-receiver/api/v4/vn`
- **ID:** `ep_001` | **Verified:** `True` | **Sources:** `live_h2`
- **Headers:** `x-spc-df, x-sap-ri, af-ac-enc-sz-token`
- **Body Schema:**
```json
{
  "protobuf": "device_telemetry"
}
```

## `POST https://mall.shopee.vn/api/v4/dre/get_dre_modules`
- **ID:** `ep_002` | **Verified:** `True` | **Sources:** `live_h2`
- **Headers:** `x-sap-ri, x-sap-sec, af-ac-enc-sz-token, x-csrftoken`

## `POST https://mall.shopee.vn/api/v4/account/check_app_admission`
- **ID:** `ep_003` | **Verified:** `True` | **Sources:** `live_h2`
- **Headers:** `x-sap-ri, x-sap-sec, af-ac-enc-sz-token`

## `POST https://mall.shopee.vn/api/v4/account/basic/check_account_exist`
- **ID:** `ep_004` | **Verified:** `True` | **Sources:** `live_h2`
- **Headers:** `x-sap-ri, x-sap-sec, af-ac-enc-sz-token`
- **Body Schema:**
```json
{
  "phone": "string"
}
```
- **Sample Response:**
```json
{
  "error": 90309999
}
```
