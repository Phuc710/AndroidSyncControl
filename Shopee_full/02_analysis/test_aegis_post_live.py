"""Verify POST with JSON body signing against real https://live.shopee.vn/api/v1/full_screen/playlist."""
import base64
import hashlib
import json
import os
import subprocess
import uuid
import urllib.request
import urllib.error

cal = json.loads(urllib.request.urlopen("https://live.shopee.vn/dataapi/dataweb/timestamp/calibration", timeout=10).read())
ts_sec = cal["data"]["t1"] // 1000

body = json.dumps({"ctx_id": "test-123", "device_id": "test-device", "page_no": 1, "source": "content_merge_tab"}, separators=(",", ":"))

jdk = sorted(os.listdir(r"C:\Program Files\Java"), reverse=True)[0]
env = os.environ.copy()
env["JAVA_HOME"] = os.path.join(r"C:\Program Files\Java", jdk)

for algo_name, hfunc in [("md5", hashlib.md5), ("sha256", hashlib.sha256)]:
    nonce = f"ls_android_v1_10001_{ts_sec}_{uuid.uuid4()}"
    bhash = hfunc(body.encode("utf-8")).hexdigest()
    canonical = f"{nonce}\nPOST\n/api/v1/full_screen/playlist\n{bhash}\n"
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
    sig = next((l.split("=", 1)[1].strip() for l in proc.stdout.splitlines() if l.startswith("AEGIS_SIG=")), None)
    req = urllib.request.Request(
        "https://live.shopee.vn/api/v1/full_screen/playlist",
        data=body.encode("utf-8"),
        method="POST",
        headers={
            "X-Livestreaming-Auth": f"{nonce}|{sig}",
            "time-type": f"{ts_sec}_1",
            "Content-Type": "application/json;charset=UTF-8",
            "User-Agent": "okhttp/4.9.3",
        },
    )
    try:
        resp = urllib.request.urlopen(req, timeout=10)
        print(f"[{algo_name}] STATUS={resp.status} BODY={resp.read().decode('utf-8','ignore')[:300]}")
    except urllib.error.HTTPError as e:
        print(f"[{algo_name}] ERR={e.code} BODY={e.read().decode('utf-8','ignore')[:300]}")

