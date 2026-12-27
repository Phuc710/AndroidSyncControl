"""Build unified analysis/shopee_full_apis.json from all verified Shopee captures, DEX, and RN bundles."""
import json
import re
from datetime import datetime, timezone

endpoints = []
seen = set()

def add_ep(group, method, base_url, path, headers=None, query_params=None, body_schema=None, sample_req=None, sample_res=None, sources=None, verified=False, notes=""):
    key = (method.upper(), base_url.rstrip("/"), path)
    if key in seen:
        for ep in endpoints:
            if (ep["method"], ep["base_url"], ep["path"]) == key:
                for s in (sources or []):
                    if s not in ep["evidence_sources"]:
                        ep["evidence_sources"].append(s)
                if verified:
                    ep["verified"] = True
                if notes and notes not in ep.get("notes", ""):
                    ep["notes"] = (ep.get("notes", "") + " | " + notes).strip(" |")
        return
    seen.add(key)
    endpoints.append({
        "id": f"ep_{len(endpoints)+1:03d}",
        "group": group,
        "method": method.upper(),
        "base_url": base_url.rstrip("/"),
        "path": path,
        "headers": headers or [],
        "query_params": query_params or {},
        "body_schema": body_schema,
        "sample_request": sample_req,
        "sample_response": sample_res,
        "evidence_sources": sources or ["smali_string"],
        "verified": verified,
        "notes": notes,
    })

# 1. Verified Live H2 Captures (from analysis/live_capture.log & reg_flow_capture.log)
live_verified = [
    ("antifraud_dre", "POST", "https://patronus.idata.shopeemobile.com", "/event-receiver/api/v4/vn",
     ["x-spc-df", "x-sap-ri", "af-ac-enc-sz-token"], {}, {"protobuf": "device_telemetry"}, None, None,
     "Gửi Protobuf device fingerprint, Brand/Model/OSVer, SPC_CLIENTID, nhà mạng, IP local"),
    ("antifraud_dre", "POST", "https://mall.shopee.vn", "/api/v4/dre/get_dre_modules",
     ["x-sap-ri", "x-sap-sec", "af-ac-enc-sz-token", "x-csrftoken"], {}, {}, None, None,
     "Lấy danh sách module DRE dynamic chống gian lận theo màn hình"),
    ("antifraud_dre", "POST", "https://mall.shopee.vn", "/api/v4/account/check_app_admission",
     ["x-sap-ri", "x-sap-sec", "af-ac-enc-sz-token"], {}, {}, None, None,
     "Kiểm tra điều kiện chấp nhận thiết bị/app khi khởi động"),
    ("antifraud_dre", "POST", "https://mall.shopee.vn", "/api/v4/account/basic/check_account_exist",
     ["x-sap-ri", "x-sap-sec", "af-ac-enc-sz-token"], {}, {"phone": "string"}, None, {"error": 90309999},
     "Kiểm tra SĐT đã đăng ký chưa; trả 90309999 nếu APK không phải chữ ký Google Play gốc"),
    ("tracking", "POST", "https://apm.tracking.shopee.vn", "/v4/event_batch",
     ["x-spc-df", "af-ac-enc-sz-token"], {}, {"gzip": "apm_events"}, None, None, "Batch telemetry hiệu năng"),
    ("tracking", "POST", "https://ubt.tracking.shopee.vn", "/v4/event_batch",
     ["x-spc-df"], {}, {"gzip": "ubt_events"}, None, None, "User Behavior Tracking"),
    ("tracking", "POST", "https://data-rep.livetech.shopee.vn", "/dataapi/dataweb/event/reportPB",
     [], {}, {"protobuf": "launch_and_referrer"}, None, None, "Báo cáo APM & install referrer"),
    ("shopee_live", "GET", "https://live.shopee.vn", "/dataapi/dataweb/timestamp/calibration",
     [], {}, None, None, None, "Hiệu chỉnh đồng hồ server-client cho header time-type & X-Livestreaming-Auth"),
    ("shopee_live", "POST", "https://live.shopee.vn", "/api/v1/full_screen/playlist",
     ["X-Livestreaming-Auth", "time-type", "X-LS-SZ-TOKEN"], {}, {"ctx_id": "string", "device_id": "string", "page_no": "int"}, None, None,
     "Lấy playlist phòng Shopee Live toàn màn hình"),
    ("shopee_live", "POST", "https://sv.shopee.vn", "/api/v2/user/live/info",
     [], {}, {}, None, None, "Kiểm tra trạng thái live của user"),
    ("voucher", "GET", "https://mall.shopee.vn", "/api/v4/homepage/get_new_user_voucher_bar",
     ["x-sap-ri", "af-ac-enc-sz-token"], {}, None, None, None, "Lấy thanh voucher người dùng mới"),
]
for g, m, b, p, h, q, bs, sr, sres, n in live_verified:
    add_ep(g, m, b, p, h, q, bs, sr, sres, ["live_h2"], True, n)

# 2. Exact Retrofit Endpoints from split_dfpluginshopee7.apk (analysis/df7_bodies_exact.txt)
df7_retrofit = [
    ("shopee_live_host", "GET", "https://live.shopee.vn", "/api/v1/host_config",
     ["X-Livestreaming-Auth", "time-type", "ls_net_unicodeId"], {"live_type": "int"}, None, "Lấy cấu hình host trước khi tạo live"),
    ("shopee_live_host", "GET", "https://live.shopee.vn", "/api/v2/session/preview",
     ["X-Livestreaming-Auth", "time-type"], {"uuid": "string", "product_type": "int", "facebook_page_id": "string"}, None,
     "Tạo phiên preview, trả session_id, push_url_list, chatroom_id, usersig"),
    ("shopee_live_host", "GET", "https://live.shopee.vn", "/api/v1/session/{session_id}/push_url_list",
     ["X-Livestreaming-Auth", "time-type", "ls_net_unicodeId", "live-push-sdk-type"], {"ver": "int", "push_records": "string"}, None,
     "Lấy danh sách URL RTMP/SRT đẩy video từ OBS/FFmpeg"),
    ("shopee_live_host", "GET", "https://live.shopee.vn", "/api/v1/session/{session_id}/push_param",
     ["X-Livestreaming-Auth", "time-type", "ls_net_unicodeId"], {"live_type": "int", "version": "int"}, None,
     "Lấy cấu hình bitrate/resolution/transmission_config"),
    ("shopee_live_host", "PUT", "https://live.shopee.vn", "/api/v1/session/{session_id}",
     ["X-Livestreaming-Auth", "time-type"], {}, {"title": "string", "just_update_title": "boolean"},
     "Cập nhật tiêu đề phòng live"),
    ("shopee_live_host", "PUT", "https://live.shopee.vn", "/api/v1/session/{session_id}/add_items",
     ["X-Livestreaming-Auth", "time-type"], {}, {"items": "array"}, "Gắn sản phẩm vào giỏ live"),
    ("shopee_live_host", "POST", "https://live.shopee.vn", "/api/v2/session/{session_id}/live",
     ["X-Livestreaming-Auth", "time-type", "ls_net_unicodeId", "Content-type"], {},
     {"title": "string", "subtitle": "string", "description": "string", "cover_pic": "string", "device_id": "string", "domain_id": "int", "product_type": "int", "costmode": "int", "is_test": "boolean", "notify_followers": "boolean", "rcmd_auth": "boolean", "facebook_page_id": "string"},
     "Kích hoạt Go Live công khai sau khi đẩy luồng RTMP/OBS"),
    ("shopee_live_host", "POST", "https://live.shopee.vn", "/api/v1/session/{session_id}/h",
     ["X-Livestreaming-Auth", "time-type"], {}, None, "Heartbeat giữ phòng live mỗi 10 giây (không cần body)"),
    ("shopee_live_host", "POST", "https://live.shopee.vn", "/api/v1/session/{session_id}/no_host_verification/confirm",
     ["X-Livestreaming-Auth", "time-type"], {}, {"popup_id": "string", "client_timestamp": "long"},
     "Xác nhận vượt cảnh báo AFK / không thấy host (NoHostVerificationMsg)"),
    ("shopee_live_host", "GET", "https://live.shopee.vn", "/api/v1/session/{session_id}/dashboard_polling_data",
     ["X-Livestreaming-Auth", "time-type"], {}, None, "Polling thông số phòng live realtime"),
    ("shopee_live_host", "POST", "https://live.shopee.vn", "/api/v1/session/{session_id}/end",
     ["X-Livestreaming-Auth", "time-type", "live-push-sdk-type"], {}, None, "Kết thúc phiên live"),
    ("shopee_live_viewer", "POST", "https://live.shopee.vn", "/api/v1/session/{session_id}/pre_join",
     ["X-Livestreaming-Auth", "time-type", "ls_watch_it", "ls_net_unicodeId"], {}, {"session_id": "long"}, "Tiền kiểm tra trước khi vào phòng"),
    ("shopee_live_viewer", "POST", "https://live.shopee.vn", "/api/v1/session/{session_id}/joinv2",
     ["X-Livestreaming-Auth", "time-type", "ls_watch_it", "ls_net_unicodeId"], {}, {"session_id": "long"}, "Vào phòng xem live chính thức"),
    ("shopee_live_viewer", "GET", "https://live.shopee.vn", "/api/v1/session/{session_id}/play_url_list",
     ["X-Livestreaming-Auth", "time-type", "ls_net_unicodeId"], {"quality_level_id": "int", "is_origin_stream": "bool", "ver": "int"}, None, "Lấy URL phát video"),
    ("shopee_live_viewer", "POST", "https://live.shopee.vn", "/api/v1/session/{sid}/coin/start",
     ["X-Livestreaming-Auth", "time-type"], {}, {"sid": "long"}, "Bắt đầu đếm ngược xu xem live"),
    ("shopee_live_viewer", "PUT", "https://live.shopee.vn", "/api/v1/session/{sid}/coin/checkin",
     ["X-Livestreaming-Auth", "time-type"], {}, {"sid": "long"}, "Check-in tiến độ xem live"),
    ("shopee_live_viewer", "POST", "https://live.shopee.vn", "/api/v1/session/{sid}/coin/lock",
     ["X-Livestreaming-Auth", "time-type"], {}, {"sid": "long"}, "Khóa lượt nhận xu"),
    ("shopee_live_viewer", "POST", "https://live.shopee.vn", "/api/v1/session/{sid}/coin/can_claim",
     ["X-Livestreaming-Auth", "time-type"], {}, {"sid": "long"}, "Kiểm tra điều kiện claim xu"),
    ("shopee_live_viewer", "POST", "https://live.shopee.vn", "/api/v1/session/{sid}/coin/claim",
     ["X-Livestreaming-Auth", "time-type"], {}, {"sid": "long"}, "Nhận xu xem live"),
    ("shopee_live_viewer", "POST", "https://live.shopee.vn", "/api/v1/voucher/claim",
     ["X-Livestreaming-Auth", "time-type"], {}, {"promotion_id": "long"}, "Claim voucher trong phòng live"),
    ("shopee_live_viewer", "POST", "https://live.shopee.vn", "/api/v1/session/{session_id}/like",
     ["X-Livestreaming-Auth", "time-type"], {}, {"count": "int"}, "Thả tim phòng live"),
    ("shopee_live_viewer", "POST", "https://live.shopee.vn", "/api/v1/session/{session_id}/exit",
     ["X-Livestreaming-Auth", "time-type"], {}, {}, "Rời phòng live"),
]
for g, m, b, p, h, q, bs, n in df7_retrofit:
    add_ep(g, m, b, p, h, q, bs, None, None, ["dex_retrofit"], False, n)

# 3. Voucher Wallet APIs from RN bundle (voucher-modules.bundle)
rn_vouchers = [
    ("voucher", "POST", "https://mall.shopee.vn", "/api/v2/voucher_wallet/save_platform_voucher_by_voucher_code", "Lưu voucher toàn sàn bằng mã code"),
    ("voucher", "POST", "https://mall.shopee.vn", "/api/v2/voucher_wallet/save_shop_voucher_by_voucher_code", "Lưu voucher shop bằng mã code"),
    ("voucher", "POST", "https://mall.shopee.vn", "/api/v2/voucher_wallet/claim_and_validate_voucher_by_code", "Claim và validate voucher theo code"),
    ("voucher", "POST", "https://mall.shopee.vn", "/api/v2/voucher_wallet/validate_platform_voucher_by_voucher_code", "Kiểm tra áp dụng voucher sàn theo code"),
    ("voucher", "POST", "https://mall.shopee.vn", "/api/v2/voucher_wallet/validate_shop_voucher_by_voucher_code", "Kiểm tra áp dụng voucher shop theo code"),
    ("voucher", "POST", "https://mall.shopee.vn", "/api/v2/voucher_wallet/get_user_voucher_list_type", "Lấy danh sách voucher trong ví user"),
    ("voucher", "GET", "https://mall.shopee.vn", "/api/v4/voucher_wallet/get_user_voucher_list_meta", "Lấy metadata ví voucher"),
    ("voucher", "POST", "https://mall.shopee.vn", "/api/v2/voucher_wallet/get_recommend_platform_voucher", "Gợi ý voucher sàn cho đơn hàng"),
    ("voucher", "POST", "https://mall.shopee.vn", "/api/v2/voucher_wallet/get_recommend_shop_voucher", "Gợi ý voucher shop cho đơn hàng"),
    ("voucher", "POST", "https://mall.shopee.vn", "/api/v4/voucher_wallet/validate_voucher_for_mini_cart", "Validate voucher cho mini cart"),
]
for g, m, b, p, n in rn_vouchers:
    add_ep(g, m, b, p, ["x-csrftoken", "x-sap-ri", "x-sap-sec", "af-ac-enc-sz-token", "Cookie"], {}, {"voucher_code": "string"} if "code" in p else {}, None, None, ["rn_bundle"], False, n)

# 4. Core Native APIs from analysis/core_native_apis.txt
core_eps = [
    ("cart_checkout", "GET", "https://mall.shopee.vn", "/api/v4/pdp/get", "Lấy chi tiết sản phẩm"),
    ("cart_checkout", "POST", "https://mall.shopee.vn", "/api/v4/cart/add_to_cart", "Thêm sản phẩm vào giỏ hàng"),
    ("cart_checkout", "POST", "https://mall.shopee.vn", "/api/v4/cart/get_shop_order", "Đọc danh sách sản phẩm trong giỏ"),
    ("cart_checkout", "POST", "https://mall.shopee.vn", "/api/v4/cart/checkout", "Chuyển từ Giỏ sang Thanh toán"),
    ("cart_checkout", "POST", "https://mall.shopee.vn", "/api/v4/checkout/place_order", "Đặt hàng (Place Order)"),
    ("cart_checkout", "POST", "https://mall.shopee.vn", "/api/v4/order/app/buyer/list_type_order_list", "Lấy danh sách đơn hàng người mua"),
    ("search_shop", "GET", "https://mall.shopee.vn", "/api/v4/search/search_page_common", "Tìm kiếm sản phẩm"),
    ("search_shop", "GET", "https://mall.shopee.vn", "/api/v4/shop/basic/get_shop_info", "Lấy thông tin Shop"),
    ("account_auth", "GET", "https://mall.shopee.vn", "/api/v2/user/detail", "Lấy thông tin tài khoản"),
    ("account_auth", "GET", "https://mall.shopee.vn", "/api/v4/account/basic/get_phone_validation_list", "Lấy phương thức xác thực SĐT (Voice Call/SMS/Zalo)"),
    ("account_auth", "GET", "https://mall.shopee.vn", "/api/v4/account/get_user_login_methods", "Lấy phương thức đăng nhập khả dụng"),
]
for g, m, b, p, n in core_eps:
    add_ep(g, m, b, p, ["x-csrftoken", "x-sap-ri", "x-sap-sec", "af-ac-enc-sz-token", "Cookie"], {}, {} if m == "POST" else None, None, None, ["smali_string"], False, n)

out = {
    "app_package": "com.shopee.vn",
    "app_version": "3.86.40",
    "captured_at": datetime.now(timezone.utc).astimezone().isoformat(),
    "auth_mechanisms": [
        {
            "header_name": "X-Livestreaming-Auth",
            "library": "libshopeeaegis.so",
            "jni_method": "com/shopee/sz/reinforce/Aegis->fire(I[B[B)[B (mode=7 AEGIS_HMAC_SHA256_BASE64)",
            "canonical_format": "ls_android_v1_10001_{ts_sec}_{UUID}\\n{METHOD}\\n{encodedPath}\\n{body_hash_titanium_hex}\\n{encodedQuery.lower()}",
            "unidbg_verified": True,
            "sample_signature": "RYsLwUJvZV7sOmrnU7QnXL2SSbY3OBlp/tDyBa7zqsI="
        },
        {
            "header_name": "x-sap-ri / x-sap-sec / af-ac-enc-sz-token",
            "library": "libshpssdk.so",
            "jni_method": "JNI_OnLoad (VERS_1.0)",
            "canonical_format": "Sinh động per-request cho toàn bộ API mall.shopee.vn",
            "unidbg_verified": False,
            "sample_signature": None
        }
    ],
    "endpoints": endpoints,
}

with open("analysis/shopee_full_apis.json", "w", encoding="utf-8") as f:
    json.dump(out, f, indent=2, ensure_ascii=False)

print(f"[+] Wrote analysis/shopee_full_apis.json: {len(endpoints)} unified endpoints")

