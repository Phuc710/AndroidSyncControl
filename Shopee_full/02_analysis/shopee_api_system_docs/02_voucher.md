# Group: `voucher` (11 endpoints)

## `GET https://mall.shopee.vn/api/v4/homepage/get_new_user_voucher_bar`
- **ID:** `ep_011` | **Verified:** `True` | **Sources:** `live_h2`
- **Headers:** `x-sap-ri, af-ac-enc-sz-token`

## `POST https://mall.shopee.vn/api/v2/voucher_wallet/save_platform_voucher_by_voucher_code`
- **ID:** `ep_034` | **Verified:** `False` | **Sources:** `rn_bundle`
- **Headers:** `x-csrftoken, x-sap-ri, x-sap-sec, af-ac-enc-sz-token, Cookie`
- **Body Schema:**
```json
{
  "voucher_code": "string"
}
```

## `POST https://mall.shopee.vn/api/v2/voucher_wallet/save_shop_voucher_by_voucher_code`
- **ID:** `ep_035` | **Verified:** `False` | **Sources:** `rn_bundle`
- **Headers:** `x-csrftoken, x-sap-ri, x-sap-sec, af-ac-enc-sz-token, Cookie`
- **Body Schema:**
```json
{
  "voucher_code": "string"
}
```

## `POST https://mall.shopee.vn/api/v2/voucher_wallet/claim_and_validate_voucher_by_code`
- **ID:** `ep_036` | **Verified:** `False` | **Sources:** `rn_bundle`
- **Headers:** `x-csrftoken, x-sap-ri, x-sap-sec, af-ac-enc-sz-token, Cookie`
- **Body Schema:**
```json
{
  "voucher_code": "string"
}
```

## `POST https://mall.shopee.vn/api/v2/voucher_wallet/validate_platform_voucher_by_voucher_code`
- **ID:** `ep_037` | **Verified:** `False` | **Sources:** `rn_bundle`
- **Headers:** `x-csrftoken, x-sap-ri, x-sap-sec, af-ac-enc-sz-token, Cookie`
- **Body Schema:**
```json
{
  "voucher_code": "string"
}
```

## `POST https://mall.shopee.vn/api/v2/voucher_wallet/validate_shop_voucher_by_voucher_code`
- **ID:** `ep_038` | **Verified:** `False` | **Sources:** `rn_bundle`
- **Headers:** `x-csrftoken, x-sap-ri, x-sap-sec, af-ac-enc-sz-token, Cookie`
- **Body Schema:**
```json
{
  "voucher_code": "string"
}
```

## `POST https://mall.shopee.vn/api/v2/voucher_wallet/get_user_voucher_list_type`
- **ID:** `ep_039` | **Verified:** `False` | **Sources:** `rn_bundle`
- **Headers:** `x-csrftoken, x-sap-ri, x-sap-sec, af-ac-enc-sz-token, Cookie`

## `GET https://mall.shopee.vn/api/v4/voucher_wallet/get_user_voucher_list_meta`
- **ID:** `ep_040` | **Verified:** `False` | **Sources:** `rn_bundle`
- **Headers:** `x-csrftoken, x-sap-ri, x-sap-sec, af-ac-enc-sz-token, Cookie`

## `POST https://mall.shopee.vn/api/v2/voucher_wallet/get_recommend_platform_voucher`
- **ID:** `ep_041` | **Verified:** `False` | **Sources:** `rn_bundle`
- **Headers:** `x-csrftoken, x-sap-ri, x-sap-sec, af-ac-enc-sz-token, Cookie`

## `POST https://mall.shopee.vn/api/v2/voucher_wallet/get_recommend_shop_voucher`
- **ID:** `ep_042` | **Verified:** `False` | **Sources:** `rn_bundle`
- **Headers:** `x-csrftoken, x-sap-ri, x-sap-sec, af-ac-enc-sz-token, Cookie`

## `POST https://mall.shopee.vn/api/v4/voucher_wallet/validate_voucher_for_mini_cart`
- **ID:** `ep_043` | **Verified:** `False` | **Sources:** `rn_bundle`
- **Headers:** `x-csrftoken, x-sap-ri, x-sap-sec, af-ac-enc-sz-token, Cookie`
