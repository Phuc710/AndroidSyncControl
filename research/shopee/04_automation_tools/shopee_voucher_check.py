"""Shopee Voucher Checker & Phone Control Helper (ADB Proxy + Scrcpy + Live Keys)."""
import argparse
import json
import os
import re
import socket
import subprocess
import time
import urllib.error
import urllib.request
import xml.etree.ElementTree as ET

REPO_ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", "..", ".."))
ADB_EXE = os.path.join(REPO_ROOT, "tools", "android", "adb", "adb.exe")
SCRCPY_EXE = os.path.join(REPO_ROOT, "tools", "android", "scrcpy", "scrcpy.exe")
DEFAULT_COOKIES = os.path.join(REPO_ROOT, "research", "shopee", "02_analysis", "shopee_cookies.json")
DEFAULT_LIVE_KEYS = os.path.join(REPO_ROOT, "research", "shopee", "02_analysis", "shopee_live_keys.json")
DEFAULT_OUT = os.path.join(REPO_ROOT, "research", "shopee", "02_analysis", "voucher_check_results.json")


def get_pc_ip() -> str:
    s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    try:
        s.connect(("8.8.8.8", 80))
        return s.getsockname()[0]
    finally:
        s.close()


def get_connected_serial() -> str | None:
    out = subprocess.check_output([ADB_EXE, "devices"], text=True, encoding="utf-8", errors="replace")
    for line in out.splitlines()[1:]:
        parts = line.strip().split()
        if len(parts) >= 2 and parts[1] == "device":
            return parts[0]
    return None


def set_device_proxy(serial: str, proxy: str):
    subprocess.run([ADB_EXE, "-s", serial, "shell", "settings", "put", "global", "http_proxy", proxy], check=True)
    subprocess.run([ADB_EXE, "-s", serial, "shell", "settings", "put", "global", "https_proxy", proxy], check=True)


def launch_scrcpy(serial: str):
    env = os.environ.copy()
    env["ADB"] = ADB_EXE
    subprocess.Popen([SCRCPY_EXE, "-s", serial, "--stay-awake", "--window-title", f"ROOT_Shopee - {serial}"], env=env)


def _dump_ui_xml(serial: str) -> ET.Element:
    subprocess.run([ADB_EXE, "-s", serial, "shell", "uiautomator dump /sdcard/ui.xml"], check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    xml_str = subprocess.check_output([ADB_EXE, "-s", serial, "shell", "cat /sdcard/ui.xml"], text=True, encoding="utf-8", errors="replace")
    return ET.fromstring(xml_str)


def _center(bounds: str) -> tuple[int, int]:
    m = re.findall(r"\d+", bounds)
    return (int(m[0]) + int(m[2])) // 2, (int(m[1]) + int(m[3])) // 2


def adb_check_codes(serial: str, codes: list[str], out_dir: str) -> list[dict]:
    os.makedirs(out_dir, exist_ok=True)
    results = []
    for idx, code in enumerate(codes, start=1):
        root = _dump_ui_xml(serial)
        edit_pt = apply_pt = None
        for n in root.iter("node"):
            if "EditText" in n.attrib.get("class", ""):
                edit_pt = _center(n.attrib["bounds"])
            if n.attrib.get("text") == "Áp dụng":
                apply_pt = _center(n.attrib["bounds"])
        if not edit_pt or not apply_pt:
            raise RuntimeError("Không tìm thấy ô nhập mã hoặc nút 'Áp dụng' trên màn hình Shopee (hãy mở màn hình Mã Giảm Giá).")

        # Tap clear (x) near right edge of EditText, or backspace fallback
        subprocess.run([ADB_EXE, "-s", serial, "shell", f"input tap {edit_pt[0] + 240} {edit_pt[1]}"], check=True)
        time.sleep(0.25)
        subprocess.run([ADB_EXE, "-s", serial, "shell", "input keyevent " + " ".join(["67"] * 30)], check=True)
        time.sleep(0.2)
        subprocess.run([ADB_EXE, "-s", serial, "shell", f"input text {code}"], check=True)
        time.sleep(0.3)
        subprocess.run([ADB_EXE, "-s", serial, "shell", f"input tap {apply_pt[0]} {apply_pt[1]}"], check=True)
        time.sleep(1.5)

        shot_path = os.path.join(out_dir, f"voucher_{idx}_{code}.png")
        subprocess.run([ADB_EXE, "-s", serial, "shell", f"screencap -p /sdcard/vc_{idx}.png"], check=True)
        subprocess.run([ADB_EXE, "-s", serial, "pull", f"/sdcard/vc_{idx}.png", shot_path], check=True, stdout=subprocess.DEVNULL)
        after_root = _dump_ui_xml(serial)
        texts = [n.attrib.get("text", "") for n in after_root.iter("node") if n.attrib.get("text", "").strip()]
        results.append({"code": code, "screenshot": shot_path, "ui_texts_sample": texts[:20]})
        print(f"[ADB][{code}] screenshot -> {shot_path}")
    return results


def load_headers(cookies_path: str, live_keys_path: str, domain: str) -> dict:
    headers = {
        "User-Agent": "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36",
        "Accept": "application/json",
        "Content-Type": "application/json",
        "Origin": f"https://{domain}",
        "Referer": f"https://{domain}/user/voucher-wallet",
        "x-api-source": "pc",
    }
    if os.path.exists(cookies_path):
        with open(cookies_path, "r", encoding="utf-8") as f:
            cdata = json.load(f)
        if cdata.get("cookie_header"):
            headers["Cookie"] = cdata["cookie_header"]
        csrf = (cdata.get("cookies") or {}).get("csrftoken")
        if csrf:
            headers["x-csrftoken"] = csrf

    if os.path.exists(live_keys_path):
        with open(live_keys_path, "r", encoding="utf-8") as f:
            ldata = json.load(f)
        live_hdrs = ldata.get("headers") or {}
        for k in ("x-sap-ri", "x-sap-sec", "af-ac-enc-sz-token", "af-ac-enc-dat", "x-spc-df", "x-csrftoken", "cookie", "user-agent"):
            if live_hdrs.get(k):
                out_key = "Cookie" if k == "cookie" else ("User-Agent" if k == "user-agent" else k)
                headers[out_key] = live_hdrs[k]
    return headers


def check_voucher_code(domain: str, endpoint: str, code: str, headers: dict) -> dict:
    url = f"https://{domain}{endpoint}"
    body = {"voucher_code": code}
    req = urllib.request.Request(url, data=json.dumps(body).encode("utf-8"), headers=headers, method="POST")
    try:
        with urllib.request.urlopen(req, timeout=15) as r:
            raw = r.read().decode("utf-8", errors="replace")
            try:
                parsed = json.loads(raw)
            except Exception:
                parsed = raw
            return {"code": code, "url": url, "status": r.status, "response": parsed}
    except urllib.error.HTTPError as e:
        raw = e.read().decode("utf-8", errors="replace")
        try:
            parsed = json.loads(raw)
        except Exception:
            parsed = raw
        return {"code": code, "url": url, "status": e.code, "response": parsed}


def main():
    ap = argparse.ArgumentParser(description="Shopee Voucher Checker + ADB Proxy & Scrcpy Control")
    ap.add_argument("--codes", nargs="*", default=[], help="Voucher codes to check")
    ap.add_argument("--domain", default="shopee.vn", help="Shopee domain (shopee.vn or mall.shopee.vn)")
    ap.add_argument("--save", action="store_true", help="Use save_platform_voucher_by_voucher_code instead of validate")
    ap.add_argument("--cookies", default=DEFAULT_COOKIES, help="Path to shopee_cookies.json")
    ap.add_argument("--live-keys", default=DEFAULT_LIVE_KEYS, help="Path to shopee_live_keys.json")
    ap.add_argument("--out", default=DEFAULT_OUT, help="Output JSON results path")
    ap.add_argument("--proxy-port", type=int, default=8888, help="mitmproxy port")
    ap.add_argument("--setup-proxy", action="store_true", help="Set ADB global http_proxy on connected phone")
    ap.add_argument("--clear-proxy", action="store_true", help="Clear ADB global http_proxy on connected phone")
    ap.add_argument("--scrcpy", action="store_true", help="Launch scrcpy screen control")
    ap.add_argument("--adb-check", action="store_true", help="Auto-type codes into Shopee Voucher Wallet on connected phone and capture screenshots")
    args = ap.parse_args()

    serial = None
    if args.setup_proxy or args.clear_proxy or args.scrcpy or args.adb_check:
        serial = get_connected_serial()
        if not serial:
            raise RuntimeError("No authorized Android device found via ADB.")
        if args.clear_proxy:
            set_device_proxy(serial, ":0")
            print(f"[+] Cleared proxy on {serial}")
        if args.setup_proxy:
            pc_ip = get_pc_ip()
            set_device_proxy(serial, f"{pc_ip}:{args.proxy_port}")
            print(f"[+] Proxy set on {serial} -> {pc_ip}:{args.proxy_port}")
        if args.scrcpy:
            launch_scrcpy(serial)
            print(f"[+] Launched scrcpy for {serial}")

    if not args.codes:
        return

    if args.adb_check:
        adb_results = adb_check_codes(serial, args.codes, os.path.dirname(args.out) or ".")
        with open(args.out, "w", encoding="utf-8") as f:
            json.dump({"checked_at": time.strftime("%Y-%m-%dT%H:%M:%S%z"), "mode": "adb_ui", "results": adb_results}, f, indent=2, ensure_ascii=False)
        print(f"[+] Saved ADB voucher check results -> {args.out}")
        return

    headers = load_headers(args.cookies, args.live_keys, args.domain)
    endpoints = (
        ["/api/v2/voucher_wallet/save_platform_voucher_by_voucher_code"]
        if args.save
        else [
            "/api/v2/voucher_wallet/validate_platform_voucher_by_voucher_code",
            "/api/v2/voucher_wallet/claim_and_validate_voucher_by_code",
        ]
    )

    results = []
    for code in args.codes:
        for ep in endpoints:
            res = check_voucher_code(args.domain, ep, code, headers)
            results.append(res)
            print(f"[{code}] {ep} -> HTTP {res['status']}: {json.dumps(res['response'], ensure_ascii=False)[:220]}")

    os.makedirs(os.path.dirname(args.out) or ".", exist_ok=True)
    with open(args.out, "w", encoding="utf-8") as f:
        json.dump(
            {
                "checked_at": time.strftime("%Y-%m-%dT%H:%M:%S%z"),
                "used_keys": [k for k in ("x-sap-ri", "x-sap-sec", "af-ac-enc-sz-token", "x-csrftoken", "Cookie") if k in headers],
                "results": results,
            },
            f,
            indent=2,
            ensure_ascii=False,
        )
    print(f"[+] Saved voucher check results -> {args.out}")


if __name__ == "__main__":
    main()

