"""Test signing a real live.shopee.vn request with Unidbg AegisSignerTest and sending it to Shopee."""
import base64
import json
import os
import subprocess
import uuid
import urllib.request
import urllib.error

# 1. Get real calibrated server timestamp from Shopee
cal = json.loads(urllib.request.urlopen("https://live.shopee.vn/dataapi/dataweb/timestamp/calibration", timeout=10).read())
ts_sec = cal["data"]["t1"] // 1000
nonce = f"ls_android_v1_10001_{ts_sec}_{uuid.uuid4()}"

method = "GET"
path = "/api/v1/global_config"
body_hash = ""
query = "new_ui=1"
canonical = f"{nonce}\n{method}\n{path}\n{body_hash}\n{query}"
b64_canonical = base64.b64encode(canonical.encode("utf-8")).decode("ascii")

# 2. Sign with Unidbg AegisSignerTest
jdk = sorted(os.listdir(r"C:\Program Files\Java"), reverse=True)[0]
env = os.environ.copy()
env["JAVA_HOME"] = os.path.join(r"C:\Program Files\Java", jdk)

cmd = [
    os.path.abspath(r"tools\unidbg\mvnw.cmd"),
    "-pl", "unidbg-android",
    "-Dexec.mainClass=com.shopee.AegisSignerTest",
    "-Dexec.classpathScope=test",
    "-Dmaven.test.skip=false",
    f"-Dexec.args=..\\..\\analysis\\native_bins\\libshopeeaegis.so {b64_canonical}",
    "test-compile", "exec:java",
]
proc = subprocess.run(cmd, cwd=r"tools\unidbg", env=env, capture_output=True, text=True)
sig = None
for line in proc.stdout.splitlines():
    if line.startswith("AEGIS_SIG="):
        sig = line.split("=", 1)[1].strip()
print("UNIDBG_SIG=", sig)
if not sig:
    print(proc.stdout[-1000:], proc.stderr[-1000:])
    raise SystemExit(1)

auth_header = f"{nonce}|{sig}"
time_type = f"{ts_sec}_1"
url = f"https://live.shopee.vn{path}?{query}"
req = urllib.request.Request(url, headers={
    "X-Livestreaming-Auth": auth_header,
    "time-type": time_type,
    "User-Agent": "okhttp/4.9.3",
})
try:
    resp = urllib.request.urlopen(req, timeout=10)
    print("LIVE_API_STATUS=", resp.status)
    print("LIVE_API_BODY=", resp.read().decode("utf-8", "ignore")[:800])
except urllib.error.HTTPError as e:
    print("LIVE_API_ERR=", e.code, e.read().decode("utf-8", "ignore")[:800])
