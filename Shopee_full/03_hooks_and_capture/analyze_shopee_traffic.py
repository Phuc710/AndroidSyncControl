"""
analyze_shopee_traffic.py — Traffic Analysis Tool
Phân tích JSON captures từ shopee_intercept.py
Xuất báo cáo các vectors fingerprint được Shopee thu thập

Usage: python tools/analyze_shopee_traffic.py [capture_file.json]
"""

import json
import sys
import os
import glob
from collections import Counter, defaultdict


def load_capture(path):
    with open(path, "r", encoding="utf-8") as f:
        return json.load(f)


def analyze(data):
    requests = data.get("requests", [])
    total = data.get("total", len(requests))

    print(f"\n╔══════════════════════════════════════════════════════════╗")
    print(f"║  Shopee MINT Traffic Analysis — {total} requests captured  ")
    print(f"╚══════════════════════════════════════════════════════════╝\n")

    # 1. Endpoint frequency
    endpoint_counts = Counter(r["path"].split("?")[0] for r in requests)
    print("── TOP ENDPOINTS ──────────────────────────────────────────")
    for endpoint, count in endpoint_counts.most_common(15):
        print(f"  {count:3}x  {endpoint}")

    # 2. x-sap-sec analysis
    sap_requests = [r for r in requests if "x-sap-sec" in r.get("fingerprint_headers", {})]
    print(f"\n── x-sap-sec HEADER ANALYSIS ({len(sap_requests)} requests) ────────────")
    sap_lengths = set()
    sap_strings = set()
    for r in sap_requests:
        analysis = r.get("sap_sec_analysis", {})
        if analysis:
            sap_lengths.add(analysis.get("length", 0))
            for s in analysis.get("decoded_strings", []):
                if len(s) > 5:
                    sap_strings.add(s)

    print(f"  Token lengths observed: {sorted(sap_lengths)}")
    if sap_strings:
        print(f"  Decoded strings found in x-sap-sec:")
        for s in sorted(sap_strings)[:20]:
            print(f"    → '{s}'")

    # 3. AppsFlyer headers
    af_requests = [r for r in requests if "af-ac-enc-dat" in r.get("fingerprint_headers", {})]
    print(f"\n── APPSFLYER FINGERPRINT ({len(af_requests)} requests) ─────────────────")
    for r in af_requests[:3]:
        val = r["fingerprint_headers"]["af-ac-enc-dat"]
        print(f"  Endpoint: {r['path'][:60]}")
        print(f"  af-ac-enc-dat: {val[:100]}...")

    # 4. Fingerprint fields in body
    all_fp_fields = defaultdict(list)
    for r in requests:
        body = r.get("body", {})
        if body:
            fp = body.get("fingerprint_fields", {})
            for k, v in fp.items():
                if v and str(v) not in ["null", "None", ""]:
                    all_fp_fields[k].append(str(v)[:100])

    print(f"\n── BODY FINGERPRINT FIELDS ({len(all_fp_fields)} unique keys) ──────────")
    for field, values in sorted(all_fp_fields.items()):
        unique_vals = list(set(values))[:2]
        print(f"  [{field}] = {unique_vals}")

    # 5. User-Agent
    uas = set(
        r["fingerprint_headers"]["user-agent"]
        for r in requests
        if "user-agent" in r.get("fingerprint_headers", {})
    )
    print(f"\n── USER AGENTS ────────────────────────────────────────────")
    for ua in uas:
        print(f"  {ua[:120]}")

    # 6. Cookies
    cookie_requests = [r for r in requests if "cookie" in r.get("fingerprint_headers", {})]
    print(f"\n── COOKIES ({len(cookie_requests)} requests with cookies) ────────────────")
    if cookie_requests:
        cookie = cookie_requests[0]["fingerprint_headers"]["cookie"]
        # Parse and show keys
        cookie_keys = [part.split("=")[0].strip() for part in cookie.split(";")]
        print(f"  Cookie keys: {cookie_keys}")

    # 7. Summary of vectors
    print(f"\n╔══════════════════════════════════════════════════════════╗")
    print(f"║  DETECTION VECTORS SUMMARY                               ║")
    print(f"╠══════════════════════════════════════════════════════════╣")
    vectors = [
        ("x-sap-sec (MINT signature)", len(sap_requests) > 0),
        ("af-ac-enc-dat (AppsFlyer FP)", len(af_requests) > 0),
        ("Cookie tracking", len(cookie_requests) > 0),
        ("User-Agent fingerprint", len(uas) > 0),
        ("Body device fields", len(all_fp_fields) > 0),
    ]
    for name, present in vectors:
        status = "✅ DETECTED" if present else "⬜ Not found"
        print(f"║  {status}  {name:<40}║")
    print(f"╚══════════════════════════════════════════════════════════╝\n")


def main():
    if len(sys.argv) > 1:
        path = sys.argv[1]
    else:
        # Find latest capture
        captures = glob.glob(os.path.join(os.path.dirname(__file__), "..", "tools", "captures", "*.json"))
        if not captures:
            print("No capture files found in tools/captures/")
            print("Run intercept_shopee.bat first!")
            sys.exit(1)
        path = max(captures, key=os.path.getmtime)
        print(f"[Auto] Using latest capture: {os.path.basename(path)}")

    data = load_capture(path)
    analyze(data)


if __name__ == "__main__":
    main()

