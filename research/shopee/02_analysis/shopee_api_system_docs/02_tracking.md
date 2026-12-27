# Group: `tracking` (3 endpoints)

## `POST https://apm.tracking.shopee.vn/v4/event_batch`
- **ID:** `ep_005` | **Verified:** `True` | **Sources:** `live_h2`
- **Headers:** `x-spc-df, af-ac-enc-sz-token`
- **Body Schema:**
```json
{
  "gzip": "apm_events"
}
```

## `POST https://ubt.tracking.shopee.vn/v4/event_batch`
- **ID:** `ep_006` | **Verified:** `True` | **Sources:** `live_h2`
- **Headers:** `x-spc-df`
- **Body Schema:**
```json
{
  "gzip": "ubt_events"
}
```

## `POST https://data-rep.livetech.shopee.vn/dataapi/dataweb/event/reportPB`
- **ID:** `ep_007` | **Verified:** `True` | **Sources:** `live_h2`
- **Body Schema:**
```json
{
  "protobuf": "launch_and_referrer"
}
```
