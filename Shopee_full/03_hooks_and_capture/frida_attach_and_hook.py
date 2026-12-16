#!/usr/bin/env python3
"""
ENI's Frida Gadget Attacher + Full Shopee MINT Interceptor
Connects to gadget in WAIT mode → injects full hook script → resumes Shopee
Usage: python tools/frida_attach_and_hook.py [duration_seconds=120]
"""
import frida, sys, time, json, os, subprocess
from datetime import datetime

ADB = r"tools\android\adb\adb.exe"
DEVICE_SERIAL = None  # auto-detect
GADGET_HOST = "127.0.0.1"
GADGET_PORT = 27042
HOOK_SCRIPT = r"tools\shopee_ssl_bypass.js"
CAPTURE_DIR = r"tools\captures"
DURATION = int(sys.argv[1]) if len(sys.argv) > 1 else 120

os.makedirs(CAPTURE_DIR, exist_ok=True)

# ── Auto-detect device serial ──────────────────────────────────────────────
def get_device_serial():
    result = subprocess.run([ADB, "devices"], capture_output=True, text=True)
    for line in result.stdout.splitlines():
        if "\tdevice" in line:
            return line.split("\t")[0].strip()
    return None

DEVICE_SERIAL = get_device_serial()
if not DEVICE_SERIAL:
    print("❌ No ADB device found!")
    sys.exit(1)
print(f"✅ Device: {DEVICE_SERIAL}")

# ── Setup ADB forward ──────────────────────────────────────────────────────
subprocess.run([ADB, "-s", DEVICE_SERIAL, "forward", f"tcp:{GADGET_PORT}", f"tcp:{GADGET_PORT}"])
print(f"✅ Port forwarded: tcp:{GADGET_PORT}")

# ── Force-stop & launch Shopee fresh ──────────────────────────────────────
print("🔄 Force-stopping Shopee...")
subprocess.run([ADB, "-s", DEVICE_SERIAL, "shell", "am force-stop com.shopee.vn"])
time.sleep(2)
print("🚀 Launching Shopee (gadget will WAIT for us)...")
subprocess.run([ADB, "-s", DEVICE_SERIAL, "shell", "monkey -p com.shopee.vn -c android.intent.category.LAUNCHER 1"])
print("⏳ Waiting 4s for gadget to initialize and start listening...")
time.sleep(4)

# ── Connect to Gadget ──────────────────────────────────────────────────────
print(f"🔌 Connecting to Frida gadget at {GADGET_HOST}:{GADGET_PORT}...")
captured_data = {
    "session_id": datetime.now().strftime("%Y%m%d_%H%M%S"),
    "device": DEVICE_SERIAL,
    "build_info": {},
    "dynamic_ids": {},
    "network_requests": [],
    "shopee_headers": [],
}

try:
    mgr = frida.get_device_manager()
    dev = mgr.add_remote_device(f"{GADGET_HOST}:{GADGET_PORT}")
    print(f"✅ Gadget device: {dev.name}")
except Exception as e:
    print(f"❌ Cannot connect to gadget: {e}")
    print("💡 Make sure Shopee is running with patched APK (wait mode)")
    sys.exit(1)

# ── Load hook script ───────────────────────────────────────────────────────
if not os.path.exists(HOOK_SCRIPT):
    print(f"❌ Hook script not found: {HOOK_SCRIPT}")
    sys.exit(1)

with open(HOOK_SCRIPT, "r", encoding="utf-8") as f:
    js_code = f.read()

# ── Inline capture hooks (append to loaded script) ────────────────────────
inline_hooks = """
// ═══════════════════════════════════════════════════════════
// ENI INLINE CAPTURE HOOKS — appended to shopee_ssl_bypass.js
// ═══════════════════════════════════════════════════════════
Java.perform(function() {
    // ── Build Info ──────────────────────────────────────────
    try {
        var Build = Java.use('android.os.Build');
        send({type:'build', data:{
            MODEL: Build.MODEL.value,
            MANUFACTURER: Build.MANUFACTURER.value,
            BRAND: Build.BRAND.value,
            FINGERPRINT: Build.FINGERPRINT.value,
            SERIAL: Build.SERIAL.value,
            HARDWARE: Build.HARDWARE.value,
            BOARD: Build.BOARD.value,
            PRODUCT: Build.PRODUCT.value,
            DEVICE: Build.DEVICE.value,
            ID: Build.ID.value,
            TAGS: Build.TAGS.value,
            TYPE: Build.TYPE.value,
        }});
        console.log('[ENI BUILD] Model: ' + Build.MODEL.value);
        console.log('[ENI BUILD] Fingerprint: ' + Build.FINGERPRINT.value);
    } catch(e) { console.log('[BUILD ERR] ' + e); }

    // ── Android ID (SSAID) ──────────────────────────────────
    try {
        var SettingsSecure = Java.use('android.provider.Settings$Secure');
        var ActivityThread = Java.use('android.app.ActivityThread');
        var ctx = ActivityThread.currentApplication().getApplicationContext();
        var cr = ctx.getContentResolver();
        var android_id = SettingsSecure.getString(cr, 'android_id');
        var advertiser_id_enabled = SettingsSecure.getString(cr, 'limit_ad_tracking');
        send({type:'ssaid', data:{android_id: android_id, limit_ad_tracking: advertiser_id_enabled}});
        console.log('[ENI SSAID] android_id: ' + android_id);
    } catch(e) { console.log('[SSAID ERR] ' + e); }

    // ── TelephonyManager — IMEI / IMSI ─────────────────────
    try {
        var TelMgr = Java.use('android.telephony.TelephonyManager');
        TelMgr.getImei.overload().implementation = function() {
            var imei = this.getImei();
            send({type:'imei', data:{imei: imei, slot: 0}});
            console.log('[ENI IMEI] ' + imei);
            return imei;
        };
        TelMgr.getImei.overload('int').implementation = function(slot) {
            var imei = this.getImei(slot);
            send({type:'imei', data:{imei: imei, slot: slot}});
            console.log('[ENI IMEI slot ' + slot + '] ' + imei);
            return imei;
        };
        TelMgr.getSubscriberId.implementation = function() {
            var imsi = this.getSubscriberId();
            send({type:'imsi', data:{imsi: imsi}});
            console.log('[ENI IMSI] ' + imsi);
            return imsi;
        };
        TelMgr.getNetworkOperatorName.implementation = function() {
            var carrier = this.getNetworkOperatorName();
            send({type:'carrier', data:{carrier: carrier}});
            console.log('[ENI CARRIER] ' + carrier);
            return carrier;
        };
        TelMgr.getSimOperatorName.implementation = function() {
            var sim = this.getSimOperatorName();
            send({type:'sim_operator', data:{sim_operator: sim}});
            console.log('[ENI SIM] ' + sim);
            return sim;
        };
    } catch(e) { console.log('[TEL ERR] ' + e); }

    // ── Location / GPS ──────────────────────────────────────
    try {
        var Location = Java.use('android.location.Location');
        Location.getLatitude.implementation = function() {
            var lat = this.getLatitude();
            send({type:'gps', data:{lat: lat, provider: this.getProvider()}});
            console.log('[ENI GPS] lat: ' + lat);
            return lat;
        };
        Location.getLongitude.implementation = function() {
            var lng = this.getLongitude();
            send({type:'gps_lng', data:{lng: lng}});
            console.log('[ENI GPS] lng: ' + lng);
            return lng;
        };
    } catch(e) { console.log('[GPS ERR] ' + e); }

    // ── NetworkInterface — MAC ──────────────────────────────
    try {
        var NetworkInterface = Java.use('java.net.NetworkInterface');
        NetworkInterface.getHardwareAddress.implementation = function() {
            var mac = this.getHardwareAddress();
            var name = this.getName();
            if (mac && mac.length === 6) {
                var macStr = Array.from(mac).map(function(b) {
                    return ('0' + (b & 0xff).toString(16)).slice(-2);
                }).join(':');
                send({type:'mac', data:{iface: name, mac: macStr}});
                console.log('[ENI MAC] ' + name + ': ' + macStr);
            }
            return mac;
        };
    } catch(e) { console.log('[MAC ERR] ' + e); }

    // ── OkHttp3 request sniffer (URL + key headers) ────────
    try {
        var OkHttpClient = Java.use('okhttp3.OkHttpClient');
        var RealCall = Java.use('okhttp3.internal.connection.RealCall');
        RealCall.execute.implementation = function() {
            var request = this.request();
            var url = request.url().toString();
            var method = request.method();
            var headers = {};
            var headerNames = ['x-sap-sec', 'af-ac-enc-dat', 'x-shopee-language',
                               'x-shopee-platform', 'x-api-source', 'cookie',
                               'x-csrf-token', 'user-agent', 'x-shopee-client-time'];
            for (var i = 0; i < headerNames.length; i++) {
                var h = request.header(headerNames[i]);
                if (h) headers[headerNames[i]] = h.substring(0, 200);
            }
            if (url.indexOf('shopee') >= 0 || url.indexOf('szlcdn') >= 0) {
                send({type:'http_request', data:{url: url, method: method, headers: headers}});
                console.log('[ENI HTTP] ' + method + ' ' + url.substring(0, 120));
                if (headers['x-sap-sec']) {
                    console.log('[ENI MINT] x-sap-sec: ' + headers['x-sap-sec'].substring(0, 60) + '...');
                }
            }
            return this.execute();
        };
    } catch(e) { console.log('[OKHTTP ERR] ' + e); }

    // ── WebView UserAgent ───────────────────────────────────
    try {
        var WebSettings = Java.use('android.webkit.WebSettings');
        WebSettings.getUserAgentString.implementation = function() {
            var ua = this.getUserAgentString();
            send({type:'useragent', data:{ua: ua}});
            console.log('[ENI UA] ' + ua.substring(0, 100));
            return ua;
        };
    } catch(e) { console.log('[UA ERR] ' + e); }

    console.log('[ENI] ✅ All hooks loaded! Shopee MINT vectors being captured...');
});
"""

full_js = js_code + "\n\n" + inline_hooks

# ── Attach to gadget ───────────────────────────────────────────────────────
print("🎯 Attaching to Shopee gadget process...")
try:
    session = dev.attach("Gadget")
    print(f"✅ Attached! Session: {session}")
except Exception as e:
    print(f"❌ Attach failed: {e}")
    # Try retry after short delay
    time.sleep(2)
    try:
        session = dev.attach("Gadget")
        print(f"✅ Attached on retry!")
    except Exception as e2:
        print(f"❌ Retry failed: {e2}")
        sys.exit(1)

# ── Inject script ──────────────────────────────────────────────────────────
script = session.create_script(full_js)
capture_file = os.path.join(CAPTURE_DIR, f"mint_capture_{captured_data['session_id']}.json")

def on_message(msg, data):
    if msg.get("type") == "send" and "payload" in msg:
        payload = msg["payload"]
        if isinstance(payload, dict):
            ptype = payload.get("type", "unknown")
            pdata = payload.get("data", {})
            captured_data.setdefault(ptype, [])
            if isinstance(captured_data[ptype], list):
                captured_data[ptype].append(pdata)
            else:
                captured_data[ptype] = pdata
            # Save after each capture
            with open(capture_file, "w", encoding="utf-8") as f:
                json.dump(captured_data, f, indent=2, ensure_ascii=False, default=str)
    elif msg.get("type") == "error":
        print(f"[SCRIPT ERR] {msg.get('description', '')}")

script.on("message", on_message)
print("💉 Injecting hook script...")
script.load()
print(f"✅ Script loaded! Shopee will now resume...")
print(f"⏳ Capturing for {DURATION}s — use Shopee on the phone now! Browse, search, cart...")
print(f"📄 Saving to: {capture_file}")
print("-" * 70)

# ── Wait and capture ───────────────────────────────────────────────────────
try:
    for i in range(DURATION):
        time.sleep(1)
        if (i + 1) % 10 == 0:
            count = sum(len(v) if isinstance(v, list) else 1
                       for v in captured_data.values()
                       if v and not isinstance(v, str))
            print(f"  [{i+1}s] Captured items: {count}")
except KeyboardInterrupt:
    print("\n⏹ Interrupted by user")

# ── Finalize ───────────────────────────────────────────────────────────────
print("\n📊 CAPTURE SUMMARY:")
for key, val in captured_data.items():
    if key in ("session_id", "device"):
        continue
    count = len(val) if isinstance(val, list) else (1 if val else 0)
    if count:
        print(f"  {key}: {count} item(s)")

script.unload()
session.detach()
print(f"\n✅ Saved: {capture_file}")
print("Run: python tools/analyze_shopee_traffic.py to view results")

