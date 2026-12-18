"""Shopee QR Login Tool: Generates QR, polls status, exchanges qrcode_token for full session cookies."""
import argparse
import base64
import http.cookiejar
import json
import os
import secrets
import time
import urllib.error
import urllib.parse
import urllib.request

BASE_HEADERS = {
    "User-Agent": "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36",
    "Accept": "application/json",
    "Content-Type": "application/json",
    "Referer": "https://shopee.vn/buyer/login/qr",
    "Origin": "https://shopee.vn",
}


def build_opener():
    cj = http.cookiejar.CookieJar()
    opener = urllib.request.build_opener(urllib.request.HTTPCookieProcessor(cj))
    return opener, cj


def _read_response_body(resp) -> object:
    raw = resp.read()
    text = raw.decode("utf-8", errors="replace")
    try:
        return json.loads(text)
    except Exception:
        return text


def traced_request(
    opener,
    trace: list,
    step: str,
    method: str,
    url: str,
    payload: dict | None = None,
    extra_headers: dict | None = None,
    timeout: int = 15,
    record_trace: bool = True,
):
    hdrs = dict(BASE_HEADERS)
    if extra_headers:
        hdrs.update(extra_headers)
    data = json.dumps(payload).encode("utf-8") if payload is not None else None
    req = urllib.request.Request(url, data=data, headers=hdrs, method=method)
    try:
        with opener.open(req, timeout=timeout) as r:
            body = _read_response_body(r)
            if record_trace:
                trace.append({
                    "timestamp": time.strftime("%Y-%m-%dT%H:%M:%S%z"),
                    "step": step,
                    "request": {
                        "method": method,
                        "url": url,
                        "headers": hdrs,
                        "body": payload,
                    },
                    "response": {
                        "status": r.status,
                        "headers": [[k, v] for k, v in r.headers.items()],
                        "body": body,
                    },
                })
            return body
    except urllib.error.HTTPError as e:
        err_body = _read_response_body(e)
        if record_trace:
            trace.append({
                "timestamp": time.strftime("%Y-%m-%dT%H:%M:%S%z"),
                "step": step,
                "request": {
                    "method": method,
                    "url": url,
                    "headers": hdrs,
                    "body": payload,
                },
                "response": {
                    "status": e.code,
                    "headers": [[k, v] for k, v in e.headers.items()] if e.headers else [],
                    "body": err_body,
                },
            })
        raise


def api_get(opener, url: str, trace: list | None = None, step: str = "get", record_trace: bool = True) -> dict:
    return traced_request(opener, trace if trace is not None else [], step, "GET", url, record_trace=record_trace and trace is not None)


def api_post(
    opener,
    url: str,
    payload: dict,
    extra_headers: dict | None = None,
    trace: list | None = None,
    step: str = "post",
    record_trace: bool = True,
) -> dict:
    return traced_request(
        opener,
        trace if trace is not None else [],
        step,
        "POST",
        url,
        payload=payload,
        extra_headers=extra_headers,
        record_trace=record_trace and trace is not None,
    )


def main():
    ap = argparse.ArgumentParser(description="Shopee QR Login -> Export full session cookies")
    ap.add_argument("--qr-out", default="analysis/shopee_qr.png", help="Path to save QR PNG")
    ap.add_argument("--cookie-out", default="analysis/shopee_cookies.json", help="Path to save cookies JSON")
    ap.add_argument("--trace-out", default=None, help="Path to save full HTTP request/response trace JSON")
    ap.add_argument("--no-open", action="store_true", help="Do not auto-open QR image")
    ap.add_argument("--generate-only", action="store_true", help="Generate QR and verify status endpoint once, then exit")
    ap.add_argument("--timeout", type=int, default=180, help="Max wait seconds for QR scan")
    args = ap.parse_args()

    if not args.trace_out:
        base, _ = os.path.splitext(args.cookie_out)
        args.trace_out = f"{base}_trace.json"

    os.makedirs(os.path.dirname(args.qr_out) or ".", exist_ok=True)
    os.makedirs(os.path.dirname(args.cookie_out) or ".", exist_ok=True)
    os.makedirs(os.path.dirname(args.trace_out) or ".", exist_ok=True)

    opener, cj = build_opener()
    trace: list = []
    try:
        # Seed initial cookies (csrftoken / SPC_F)
        try:
            traced_request(opener, trace, "seed_login_page", "GET", "https://shopee.vn/buyer/login/qr", timeout=10)
        except Exception:
            pass

        gen = api_get(opener, "https://shopee.vn/api/v2/authentication/gen_qrcode", trace=trace, step="gen_qrcode")
        if gen.get("error") != 0:
            raise RuntimeError(f"gen_qrcode failed: {gen}")

        qid = gen["data"]["qrcode_id"]
        qr_png = base64.b64decode(gen["data"]["qrcode_base64"])
        with open(args.qr_out, "wb") as f:
            f.write(qr_png)
        print(f"[+] QR saved -> {args.qr_out} (qrcode_id={qid[:24]}...)")

        if args.generate_only:
            st = api_get(
                opener,
                f"https://shopee.vn/api/v2/authentication/qrcode_status?qrcode_id={urllib.parse.quote(qid)}",
                trace=trace,
                step="qrcode_status",
            )
            print(f"[+] Initial status check: {st}")
            return

        if not args.no_open and os.name == "nt":
            os.startfile(os.path.abspath(args.qr_out))

        print("[*] Hay mo app Shopee -> Quet ma QR nay va bam Xac nhan dang nhap...")
        deadline = time.time() + args.timeout
        last_status = None
        qrcode_token = None
        while time.time() < deadline:
            poll_trace: list = []
            st = api_get(
                opener,
                f"https://shopee.vn/api/v2/authentication/qrcode_status?qrcode_id={urllib.parse.quote(qid)}",
                trace=poll_trace,
                step="qrcode_status",
            )
            data = st.get("data") or {}
            status = data.get("status")
            if status != last_status:
                print(f"[*] QR Status: {status}")
                if poll_trace:
                    trace.append(poll_trace[-1])
                last_status = status
            if status == "CONFIRMED":
                qrcode_token = data.get("qrcode_token")
                break
            if status in ("EXPIRED", "CANCELLED"):
                raise RuntimeError(f"QR ended with status={status}")
            time.sleep(2)

        if not qrcode_token:
            raise TimeoutError("Timed out waiting for QR scan/confirm")

        csrftoken = next((c.value for c in cj if c.name == "csrftoken"), None)
        if not csrftoken:
            csrftoken = secrets.token_hex(16)
            cj.set_cookie(
                http.cookiejar.Cookie(
                    0, "csrftoken", csrftoken, None, False, ".shopee.vn",
                    True, True, "/", True, False, None, True, None, None, {},
                )
            )
        login_res = api_post(
            opener,
            "https://shopee.vn/api/v2/authentication/qrcode_login",
            {
                "qrcode_token": qrcode_token,
                "device_sz_fingerprint": "",
                "client_identifier": {"security_device_fingerprint": ""},
            },
            extra_headers={"x-csrftoken": csrftoken},
            trace=trace,
            step="qrcode_login",
        )
        print("[+] qrcode_login response:", json.dumps(login_res, ensure_ascii=False)[:400])

        # Verify session and capture full account info response
        try:
            acc_info = api_get(
                opener,
                "https://shopee.vn/api/v4/account/basic/get_account_info",
                trace=trace,
                step="verify_get_account_info",
            )
            print("[+] get_account_info:", json.dumps(acc_info, ensure_ascii=False)[:300])
        except Exception as e:
            print(f"[!] verify get_account_info error: {e}")

        cookies_dict = {c.name: c.value for c in cj}
        cookie_header = "; ".join(f"{c.name}={c.value}" for c in cj)
        out_obj = {
            "saved_at": time.strftime("%Y-%m-%dT%H:%M:%S%z"),
            "login_response": login_res,
            "cookies": cookies_dict,
            "cookie_header": cookie_header,
        }
        with open(args.cookie_out, "w", encoding="utf-8") as f:
            json.dump(out_obj, f, indent=2, ensure_ascii=False)
        print(f"[+] Full cookies ({len(cookies_dict)} keys) saved -> {args.cookie_out}")
    finally:
        with open(args.trace_out, "w", encoding="utf-8") as f:
            json.dump(
                {
                    "saved_at": time.strftime("%Y-%m-%dT%H:%M:%S%z"),
                    "total_steps": len(trace),
                    "cookies_snapshot": {c.name: c.value for c in cj},
                    "trace": trace,
                },
                f,
                indent=2,
                ensure_ascii=False,
            )
        print(f"[+] Full HTTP trace ({len(trace)} steps) saved -> {args.trace_out}")


if __name__ == "__main__":
    main()

