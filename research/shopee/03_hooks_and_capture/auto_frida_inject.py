#!/usr/bin/env python3
"""
ENI Auto-Inject: 
1. Force-stop Shopee
2. Launch Shopee (gadget WAIT mode freezes it)
3. Loop until port 27042 is open
4. Attach frida gadget
5. Inject full hook script
6. Run for N seconds capturing all MINT vectors
"""
import frida, sys, time, json, os, subprocess, socket
from datetime import datetime

ADB = r"tools\android\adb\adb.exe"
CAPTURE_DIR = r"tools\captures"
HOOK_SCRIPT_PATH = r"tools\shopee_ssl_bypass.js"
DURATION = int(sys.argv[1]) if len(sys.argv) > 1 else 90
os.makedirs(CAPTURE_DIR, exist_ok=True)

def adb(cmd, serial=None):
    base = [ADB]
    if serial:
        base += ["-s", serial]
    result = subprocess.run(base + cmd, capture_output=True, text=True, timeout=30)
    return result.stdout.strip()

def get_serial():
    out = adb(["devices"])
    for line in out.splitlines():
        if "\tdevice" in line:
            return line.split("\t")[0].strip()
    return None

def port_check(port=27042):
    s = socket.socket()
    s.settimeout(1)
    try:
        s.connect(("127.0.0.1", port))
        # Read first byte to check if gadget actually responds
        s.settimeout(2)
        s.send(b'\x00')
        s.close()
        return True
    except:
        try: s.close()
        except: pass
        return False

# ── MAIN ──────────────────────────────────────────────────────
print("=" * 65)
print("  ENI Auto Frida Injector — Shopee MINT Capture")
print("=" * 65)

serial = get_serial()
if not serial:
    print("❌ No device found!")
    sys.exit(1)
print(f"✅ Device: {serial}")

# Forward port
adb(["forward", "tcp:27042", "tcp:27042"], serial)
print("✅ Port 27042 forwarded")

# Force-stop Shopee
print("🛑 Force-stopping Shopee...")
adb(["shell", "am force-stop com.shopee.vn"], serial)
time.sleep(2)

# Launch Shopee
print("🚀 Launching Shopee (gadget WAIT mode)...")
adb(["shell", "monkey -p com.shopee.vn -c android.intent.category.LAUNCHER 1"], serial)

# Wait for gadget to initialize and start listening
print("⏳ Waiting for gadget to listen on port 27042...")
deadline = time.time() + 30
while time.time() < deadline:
    adb(["forward", "tcp:27042", "tcp:27042"], serial)  # re-forward in case port was reset
    if port_check():
        print("✅ Gadget port is OPEN!")
        break
    sys.stdout.write(".")
    sys.stdout.flush()
    time.sleep(1)
else:
    print("\n❌ Gadget did not start within 30 seconds!")
    print("Check logcat: adb logcat | grep -i 'frida\\|gadget\\|UnsatisfiedLink'")
    sys.exit(1)

# Connect to gadget
print("🔌 Connecting to Frida gadget...")
try:
    mgr = frida.get_device_manager()
    dev = mgr.add_remote_device("127.0.0.1:27042")
    print(f"   Device: {dev.name}")
    
    # Wait for gadget to be attachable
    session = None
    for attempt in range(5):
        try:
            session = dev.attach("Gadget")
            print(f"✅ Attached to Gadget!")
            break
        except Exception as e:
            print(f"   Attempt {attempt+1}: {e}")
            time.sleep(2)
    
    if not session:
        print("❌ Could not attach to Gadget")
        sys.exit(1)

except Exception as e:
    print(f"❌ Connection failed: {e}")
    sys.exit(1)

# Load hook script
hook_js = ""
if os.path.exists(HOOK_SCRIPT_PATH):
    hook_js = open(HOOK_SCRIPT_PATH, encoding="utf-8").read()

# Build comprehensive inline capture script
inline_js = """
Java.perform(function() {
    // ── Build Info ──────────────────────────────────────────────
    try {
        var Build = Java.use('android.os.Build');
        var info = {
            MODEL: Build.MODEL.value,
            MANUFACTURER: Build.MANUFACTURER.value,
            BRAND: Build.BRAND.value,
            FINGERPRINT: Build.FINGERPRINT.value,
            SERIAL: Build.SERIAL.value,
            HARDWARE: Build.HARDWARE.value,
            BOARD: Build.BOARD.value,
            PRODUCT: Build.PRODUCT.value,
            DEVICE: Build.DEVICE.value,
            BUILD_ID: Build.ID.value,
            TAGS: Build.TAGS.value,
        };
        send({type:'build_info', data: info});
        console.log('[ENI] ✅ Build: ' + info.MODEL + ' | ' + info.FINGERPRINT.substring(0, 60));
    } catch(e) { console.log('[BUILD] ' + e); }

    // ── Android ID ──────────────────────────────────────────────
    try {
        var Secure = Java.use('android.provider.Settings$Secure');
        var ctx = Java.use('android.app.ActivityThread').currentApplication().getApplicationContext();
        var cr = ctx.getContentResolver();
        var aid = Secure.getString(cr, 'android_id');
        send({type:'android_id', data: {android_id: aid}});
        console.log('[ENI] SSAID: ' + aid);
    } catch(e) { console.log('[SSAID] ' + e); }

    // ── IMEI hooks ─────────────────────────────────────────────
    try {
        var Tel = Java.use('android.telephony.TelephonyManager');
        try {
            Tel.getImei.overload().implementation = function() {
                var v = this.getImei(); 
                send({type:'imei', data:{imei:v, slot:0}});
                console.log('[ENI] IMEI: ' + v);
                return v;
            };
        } catch(e) {}
        try {
            Tel.getImei.overload('int').implementation = function(s) {
                var v = this.getImei(s);
                send({type:'imei', data:{imei:v, slot:s}});
                console.log('[ENI] IMEI[' + s + ']: ' + v);
                return v;
            };
        } catch(e) {}
        Tel.getNetworkOperatorName.implementation = function() {
            var v = this.getNetworkOperatorName();
            send({type:'carrier', data:{carrier:v}});
            console.log('[ENI] Carrier: ' + v);
            return v;
        };
        Tel.getSimOperatorName.implementation = function() {
            var v = this.getSimOperatorName();
            send({type:'sim_op', data:{sim_operator:v}});
            return v;
        };
    } catch(e) { console.log('[TEL] ' + e); }

    // ── MAC hooks ───────────────────────────────────────────────
    try {
        var NI = Java.use('java.net.NetworkInterface');
        NI.getHardwareAddress.implementation = function() {
            var mac = this.getHardwareAddress();
            var name = this.getName();
            if (mac && mac.length === 6) {
                var macStr = Array.from(mac).map(b => ('0'+(b&0xff).toString(16)).slice(-2)).join(':');
                send({type:'mac', data:{iface:name, mac:macStr}});
                console.log('[ENI] MAC ' + name + ': ' + macStr);
            }
            return mac;
        };
    } catch(e) { console.log('[MAC] ' + e); }

    // ── GPS hooks ───────────────────────────────────────────────
    try {
        var Loc = Java.use('android.location.Location');
        Loc.getLatitude.implementation = function() {
            var v = this.getLatitude();
            if (Math.abs(v) > 0.01) send({type:'gps_lat', data:{lat:v, provider:this.getProvider()}});
            return v;
        };
        Loc.getLongitude.implementation = function() {
            var v = this.getLongitude();
            if (Math.abs(v) > 0.01) send({type:'gps_lng', data:{lng:v}});
            return v;
        };
    } catch(e) { console.log('[GPS] ' + e); }

    // ── OkHttp3 request sniffer ─────────────────────────────────
    try {
        var RealCall = Java.use('okhttp3.internal.connection.RealCall');
        RealCall.execute.implementation = function() {
            var req = this.request();
            var url = req.url().toString();
            var method = req.method();
            if (url.indexOf('shopee') >= 0 || url.indexOf('szlcdn') >= 0 || url.indexOf('seacdn') >= 0) {
                var headers = {};
                var hnames = ['x-sap-sec','af-ac-enc-dat','x-shopee-language','x-api-source',
                              'user-agent','x-csrf-token','x-shopee-platform','cookie'];
                for (var i=0; i<hnames.length; i++) {
                    var h = req.header(hnames[i]);
                    if (h) headers[hnames[i]] = h.substring(0, 500);
                }
                send({type:'http_req', data:{url:url.substring(0,200), method:method, headers:headers}});
                if (headers['x-sap-sec']) {
                    console.log('[ENI] MINT x-sap-sec: ' + headers['x-sap-sec'].substring(0,80) + '...');
                }
            }
            return this.execute();
        };
    } catch(e) { console.log('[OKHTTP] ' + e); }

    // ── SSL Pinning bypass ──────────────────────────────────────
    try {
        // Trust all certs
        var X509TM = Java.use('javax.net.ssl.X509TrustManager');
        var TML = Java.registerClass({
            name: 're.eni.TM',
            implements: [X509TM],
            methods: {
                checkClientTrusted: function(c, t) {},
                checkServerTrusted: function(c, t) {},
                getAcceptedIssuers: function() { return []; }
            }
        });
        var SSLCtx = Java.use('javax.net.ssl.SSLContext');
        var sc = SSLCtx.getInstance('TLS');
        sc.init(null, [TML.$new()], null);
        SSLCtx.getDefault.implementation = function() { return sc; };
        console.log('[ENI] SSL trust-all installed');
    } catch(e) { console.log('[SSL] ' + e); }

    // ── OkHttp3 SSL pinning ─────────────────────────────────────
    try {
        var CP = Java.use('okhttp3.CertificatePinner');
        CP.check.overload('java.lang.String', 'java.util.List').implementation = function(h, c) {
            console.log('[ENI] SSL pin check bypassed for: ' + h);
        };
    } catch(e) { console.log('[CERTPIN] ' + e); }

    console.log('[ENI] ✅ All hooks active! Use Shopee on phone now...');
    send({type:'hooks_ready', data:{timestamp: Date.now()}});
});
"""

full_js = (hook_js + "\n\n" if hook_js else "") + inline_js

# Inject
print("💉 Injecting hook script...")
capture_session = {
    "session_id": datetime.now().strftime("%Y%m%d_%H%M%S"),
    "device": serial,
    "build_info": {},
    "android_id": [],
    "imei": [],
    "carrier": [],
    "mac": [],
    "gps_lat": [],
    "gps_lng": [],
    "http_req": [],
    "hooks_ready": [],
}

capture_file = os.path.join(CAPTURE_DIR, f"mint_{capture_session['session_id']}.json")

def on_message(msg, data):
    if msg.get("type") == "send":
        p = msg.get("payload", {})
        if isinstance(p, dict):
            ptype = p.get("type", "unknown")
            pdata = p.get("data", {})
            if ptype in capture_session:
                if isinstance(capture_session[ptype], list):
                    capture_session[ptype].append(pdata)
                else:
                    capture_session[ptype] = pdata
            with open(capture_file, "w", encoding="utf-8") as f:
                json.dump(capture_session, f, indent=2, ensure_ascii=False, default=str)
    elif msg.get("type") == "error":
        desc = msg.get("description", "")
        if "frida" not in desc.lower():  # ignore frida internals
            print(f"  [SCRIPT ERR] {desc[:200]}")

script = session.create_script(full_js)
script.on("message", on_message)
script.load()
print(f"✅ Script loaded! Shopee resuming...")
print(f"\n📱 USE SHOPEE NOW: browse products, search, open cart, tap items!")
print(f"⏱  Capturing for {DURATION} seconds...")
print(f"📄 Output: {capture_file}")
print("-" * 65)

try:
    for i in range(DURATION):
        time.sleep(1)
        if (i + 1) % 15 == 0:
            reqs = len(capture_session.get("http_req", []))
            macs = len(capture_session.get("mac", []))
            print(f"  [{i+1}s] HTTP requests: {reqs} | MACs: {macs}")
except KeyboardInterrupt:
    print("\n⏹ Stopped by user")

# Summary
print("\n" + "=" * 65)
print("📊 CAPTURE RESULTS:")
for k, v in capture_session.items():
    if k in ("session_id", "device"):
        continue
    count = len(v) if isinstance(v, list) else 1
    if count:
        print(f"  {k}: {count}")
        if isinstance(v, list) and v:
            first = v[0]
            if isinstance(first, dict):
                for fk, fv in list(first.items())[:3]:
                    print(f"    {fk}: {str(fv)[:80]}")

script.unload()
session.detach()
print(f"\n✅ Saved: {capture_file}")
print("Run: python tools/analyze_shopee_traffic.py")

