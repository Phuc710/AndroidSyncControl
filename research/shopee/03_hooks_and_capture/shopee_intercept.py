"""
shopee_intercept.py — mitmproxy Addon v2.0
Purpose: Capture & decode Shopee MINT fingerprint vectors from live HTTPS traffic
Usage:
  mitmdump -s tools/shopee_intercept.py --listen-port 8888 --ssl-insecure
"""

import json
import os
import re
import time
import base64
from datetime import datetime
from mitmproxy import http, ctx

SHOPEE_DOMAINS = [
    "shopee.vn", "shopee.com", "shopee.sg", "deo.shopeemobile.com",
    "mall.shopee.vn", "apiv2.shopee.vn", "api.shopee.vn", "tracking.shopee.vn",
    "appsflyer.com", "app.appsflyer.com", "s3-ap-southeast-1.amazonaws.com",
    "adc.shopee.vn", "sp-dc.shopee.vn",
]

# Fingerprint headers to watch
FINGERPRINT_HEADERS = [
    "x-sap-ri",             # libshpssdk.so per-request signature
    "x-sap-sec",            # Shopee MINT / libshpssdk.so signature
    "af-ac-enc-sz-token",   # Anti-fraud token (v3.86.40+)
    "af-ac-enc-dat",        # AppsFlyer device fingerprint hash
    "x-spc-df",             # Per-app SSAID fingerprint
    "x-csrftoken",
    "x-shopee-language",
    "x-shopee-client",
    "x-shopee-client-timezone",
    "x-shopee-csrf-token",
    "x-shopee-fingerprint",
    "x-api-source",
    "if-api-source",
    "user-agent",
    "x-forwarded-for",
    "cookie",
]

OUTPUT_DIR = os.path.join(os.path.dirname(__file__), "..", "tools", "captures")
os.makedirs(OUTPUT_DIR, exist_ok=True)

LIVE_KEYS_FILE = os.path.abspath(
    os.path.join(os.path.dirname(__file__), "..", "02_analysis", "shopee_live_keys.json")
)
os.makedirs(os.path.dirname(LIVE_KEYS_FILE), exist_ok=True)

CAPTURE_FILE = os.path.join(
    OUTPUT_DIR,
    f"shopee_traffic_{datetime.now().strftime('%Y%m%d_%H%M%S')}.json"
)

captured_requests = []
request_count = 0

class ShopeeInterceptAddon:

    def __init__(self):
        ctx.log.info("╔══════════════════════════════════════════════════╗")
        ctx.log.info("║  Shopee MINT Intercept v2.0 — ENI for Tris      ║")
        ctx.log.info(f"║  Saving to: {os.path.basename(CAPTURE_FILE):<36}║")
        ctx.log.info("╚══════════════════════════════════════════════════╝")

    def _is_shopee(self, flow: http.HTTPFlow) -> bool:
        host = flow.request.pretty_host
        return any(d in host for d in SHOPEE_DOMAINS)

    def _extract_fingerprint_headers(self, flow: http.HTTPFlow) -> dict:
        headers = {}
        for key in FINGERPRINT_HEADERS:
            val = flow.request.headers.get(key)
            if val:
                headers[key] = val
        # Also capture any x-* headers not in list
        for name, val in flow.request.headers.items():
            name_lower = name.lower()
            if name_lower.startswith("x-") and name_lower not in headers:
                headers[name_lower] = val
        return headers

    def _decode_sap_sec(self, sap_sec: str) -> dict:
        """
        x-sap-sec is a base64-encoded protobuf/custom binary blob
        containing device telemetry. We try to decode and find printable strings.
        """
        result = {"raw": sap_sec, "length": len(sap_sec), "printable_strings": []}
        try:
            # Try base64 decode
            decoded = base64.b64decode(sap_sec + "==", validate=False)
            # Extract printable ASCII strings >= 4 chars
            printable = re.findall(b'[ -~]{4,}', decoded)
            result["decoded_strings"] = [s.decode('ascii', errors='replace') for s in printable]
            result["hex_prefix"] = decoded[:32].hex()
        except Exception as e:
            result["decode_error"] = str(e)
        return result

    def _extract_body_fields(self, flow: http.HTTPFlow) -> dict | None:
        """Extract JSON/form body for fingerprint fields."""
        body = flow.request.get_text(strict=False)
        if not body:
            return None

        result = {"raw_length": len(body)}
        
        # Try JSON
        try:
            parsed = json.loads(body)
            # Flatten top-level for quick read
            result["json"] = parsed
            # Look for device/fingerprint fields
            fp_fields = {}
            def extract_nested(obj, prefix=""):
                if isinstance(obj, dict):
                    for k, v in obj.items():
                        full_key = f"{prefix}.{k}" if prefix else k
                        lower_k = k.lower()
                        if any(kw in lower_k for kw in [
                            "device", "imei", "serial", "android", "fingerprint",
                            "mac", "ip", "gps", "lat", "lon", "location",
                            "build", "model", "brand", "platform", "sdk", "user_agent",
                            "gaid", "idfa", "adid", "token", "id"
                        ]):
                            fp_fields[full_key] = v
                        if isinstance(v, (dict, list)):
                            extract_nested(v, full_key)
                elif isinstance(obj, list):
                    for i, item in enumerate(obj[:5]):  # First 5 items
                        extract_nested(item, f"{prefix}[{i}]")
            
            extract_nested(parsed)
            result["fingerprint_fields"] = fp_fields
        except json.JSONDecodeError:
            # Try form data
            if "=" in body and len(body) < 10000:
                result["form_data"] = dict(pair.split("=", 1) for pair in body.split("&") if "=" in pair)
        
        return result

    def request(self, flow: http.HTTPFlow):
        global request_count
        
        if not self._is_shopee(flow):
            return

        request_count += 1
        url = flow.request.pretty_url
        method = flow.request.method
        
        # Extract fingerprint data
        fp_headers = self._extract_fingerprint_headers(flow)
        body_data = self._extract_body_fields(flow)
        
        # Special decode for x-sap-sec
        sap_analysis = None
        if "x-sap-sec" in fp_headers:
            sap_analysis = self._decode_sap_sec(fp_headers["x-sap-sec"])

        capture = {
            "id": request_count,
            "timestamp": datetime.now().isoformat(),
            "url": url,
            "method": method,
            "host": flow.request.pretty_host,
            "path": flow.request.path,
            "fingerprint_headers": fp_headers,
            "sap_sec_analysis": sap_analysis,
            "body": body_data,
            "response": None,
        }

        flow.metadata["shopee_capture"] = capture
        captured_requests.append(capture)
        self._flush_captures()
        self._update_live_keys(flow, fp_headers)

        # Console output — highlight important ones
        ctx.log.info(f"\n{'═'*60}")
        ctx.log.info(f"[#{request_count}] {method} {url}")
        
        for hdr in ["x-sap-sec", "af-ac-enc-dat", "user-agent"]:
            if hdr in fp_headers:
                val = fp_headers[hdr]
                display = val[:80] + "..." if len(val) > 80 else val
                ctx.log.info(f"  [{hdr}]: {display}")
        
        if sap_analysis and "decoded_strings" in sap_analysis:
            ctx.log.info(f"  [x-sap-sec decoded] {sap_analysis['decoded_strings'][:5]}")
        
        if body_data and body_data.get("fingerprint_fields"):
            ctx.log.info(f"  [FP FIELDS] {list(body_data['fingerprint_fields'].keys())}")

    def _flush_captures(self):
        with open(CAPTURE_FILE, "w", encoding="utf-8") as f:
            json.dump({"total": request_count, "requests": captured_requests}, f, indent=2, ensure_ascii=False)

    def _update_live_keys(self, flow: http.HTTPFlow, fp_headers: dict):
        key_names = ("x-sap-ri", "x-sap-sec", "af-ac-enc-sz-token", "af-ac-enc-dat", "x-csrftoken", "x-spc-df", "cookie", "user-agent")
        found = {k: fp_headers[k] for k in key_names if k in fp_headers}
        if not any(k in found for k in ("x-sap-ri", "x-sap-sec", "af-ac-enc-sz-token")):
            return
        existing = {}
        if os.path.exists(LIVE_KEYS_FILE):
            try:
                with open(LIVE_KEYS_FILE, "r", encoding="utf-8") as f:
                    existing = json.load(f)
            except Exception:
                existing = {}
        merged_headers = existing.get("headers", {})
        merged_headers.update(found)
        payload = {
            "updated_at": datetime.now().isoformat(),
            "last_url": flow.request.pretty_url,
            "headers": merged_headers,
        }
        with open(LIVE_KEYS_FILE, "w", encoding="utf-8") as f:
            json.dump(payload, f, indent=2, ensure_ascii=False)

    def response(self, flow: http.HTTPFlow):
        if not self._is_shopee(flow):
            return
        
        status = flow.response.status_code
        content_type = flow.response.headers.get("content-type", "")
        raw_text = flow.response.get_text(strict=False)
        parsed_body = raw_text
        if raw_text:
            try:
                parsed_body = json.loads(raw_text)
            except Exception:
                if len(raw_text) > 50000:
                    parsed_body = raw_text[:50000] + f"... [truncated {len(raw_text)} chars]"

        capture = flow.metadata.get("shopee_capture")
        if capture is not None:
            capture["response"] = {
                "timestamp": datetime.now().isoformat(),
                "status_code": status,
                "headers": [[k, v] for k, v in flow.response.headers.items(multi=True)],
                "body": parsed_body,
            }
            self._flush_captures()
        
        # Log error responses — often contain risk codes (M02 etc)
        if status >= 400 or "application/json" in content_type:
            if isinstance(parsed_body, dict):
                for key in ["error", "error_code", "risk_code", "msg", "message", "detail"]:
                    if key in parsed_body:
                        ctx.log.warn(f"  [RESPONSE {status}] {key}: {parsed_body[key]}")


addons = [ShopeeInterceptAddon()]

