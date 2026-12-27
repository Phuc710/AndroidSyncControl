"""Call live.shopee.vn endpoints signed via Unidbg AegisSignerTest and save FULL JSON responses."""
import base64
import hashlib
import json
import os
import subprocess
import uuid
import urllib.request
import urllib.error

os.makedirs("analysis/verified_responses", exist_ok=True)

jdk = sorted(os.listdir(r"C:\Program Files\Java"), reverse=True)[0]
env = os.environ.copy()
env["JAVA_HOME"] = os.path.join(r"C:\Program Files\Java", jdk)

def sign_aegis(canonical: str) -> str:
    b64 = base64.b64encode(canonical.encode("utf-8")).decode("ascii")
    cmd = [
        os.path.abspath(r"tools\unidbg\mvnw.cmd"),
        "-pl", "unidbg-android",
        "-Dexec.mainClass=com.shopee.AegisSignerTest",
        "-Dexec.classpathScope=test",
        "-Dmaven.test.skip=false",
        f"-Dexec.args=..\\..\\analysis\\native_bins\\libshopeeaegis.so {b64}",
        "exec:java",
    ]
    proc = subprocess.run(cmd, cwd=r"tools\unidbg", env=env, capture_output=True, text=True)
    for line in proc.stdout.splitlines():
        if line.startswith("AEGIS_SIG="):
            return line.split("=", 1)[1].strip()
    raise RuntimeError(proc.stdout[-500:] + proc.stderr[-500:])

def call_live(name: str, method: str, path: str, query: str = "", body_obj=None):
    cal = json.loads(urllib.request.urlopen("https://live.shopee.vn/dataapi/dataweb/timestamp/calibration", timeout=10).read())
    with open("analysis/verified_responses/01_timestamp_calibration.json", "w", encoding="utf-8") as f:
        json.dump(cal, f, indent=2, ensure_ascii=False)
    ts_sec = cal["data"]["t1"] // 1000
    nonce = f"ls_android_v1_10001_{ts_sec}_{uuid.uuid4()}"
    body_str = json.dumps(body_obj, separators=(",", ":")) if body_obj is not None else ""
    bhash = hashlib.md5(body_str.encode("utf-8")).hexdigest() if body_str else ""
    canonical = f"{nonce}\n{method}\n{path}\n{bhash}\n{query.lower()}"
    sig = sign_aegis(canonical)
    url = f"https://live.shopee.vn{path}" + (f"?{query}" if query else "")
    headers = {
        "X-Livestreaming-Auth": f"{nonce}|{sig}",
        "time-type": f"{ts_sec}_1",
        "User-Agent": "okhttp/4.9.3",
    }
    if body_obj is not None:
        headers["Content-Type"] = "application/json;charset=UTF-8"
    req = urllib.request.Request(url, data=body_str.encode("utf-8") if body_str else None, method=method, headers=headers)
    try:
        resp = urllib.request.urlopen(req, timeout=15)
        raw = resp.read().decode("utf-8", "ignore")
        status = resp.status
    except urllib.error.HTTPError as e:
        raw = e.read().decode("utf-8", "ignore")
        status = e.code
    out = {
        "request": {"method": method, "url": url, "headers": headers, "body": body_obj},
        "response_status": status,
        "response_body": json.loads(raw) if raw.startswith("{") else raw,
    }
    out_path = f"analysis/verified_responses/{name}.json"
    with open(out_path, "w", encoding="utf-8") as f:
        json.dump(out, f, indent=2, ensure_ascii=False)
    print(f"[{name}] STATUS={status} saved -> {out_path} ({len(raw)} bytes)")
    return out

call_live("02_global_config", "GET", "/api/v1/global_config", "new_ui=1")
pl = call_live("03_fullscreen_playlist", "POST", "/api/v1/full_screen/playlist", "", {"ctx_id": "test-123", "device_id": "test-device", "page_no": 1, "source": "content_merge_tab"})

# Extract first live session_id and test play_url_list
items = pl.get("response_body", {}).get("data", {}).get("list", [])
if items:
    first_item = json.loads(items[0]["item"])
    sid = first_item["session_id"]
    print(f"Found live session_id={sid}, testing play_url_list...")
    call_live("04_play_url_list", "GET", f"/api/v1/session/{sid}/play_url_list", "quality_level_id=0&is_origin_stream=true&ver=1")

