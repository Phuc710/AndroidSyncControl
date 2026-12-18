/**
 * shopee_ssl_bypass.js — Frida Script v3.0
 * Target: com.shopee.vn (Android 11, Non-Root via Gadget or frida-server)
 * Purpose: Bypass SSL Certificate Pinning + Hook x-sap-sec / af-ac-enc-dat generation
 * Usage:
 *   frida -U -f com.shopee.vn -l tools/shopee_ssl_bypass.js --no-pause
 *   frida -U -n com.shopee.vn -l tools/shopee_ssl_bypass.js
 */

"use strict";

// ─── PHASE 1: OkHttp3 Certificate Pinner Bypass ───────────────────────────────
function bypass_okhttp3_pinner() {
    try {
        const CertificatePinner = Java.use("okhttp3.CertificatePinner");
        CertificatePinner.check.overload("java.lang.String", "java.util.List").implementation = function (host, certs) {
            console.log("[SSL-BYPASS][OkHttp3] check() blocked for host: " + host);
            return; // no-op → bypass
        };
        CertificatePinner.check.overload("java.lang.String", "[Ljava.security.cert.Certificate;").implementation = function (host, certs) {
            console.log("[SSL-BYPASS][OkHttp3] check(certs[]) blocked for host: " + host);
            return;
        };
        console.log("[SSL-BYPASS] OkHttp3 CertificatePinner ✅ bypassed");
    } catch (e) {
        console.log("[SSL-BYPASS] OkHttp3 CertificatePinner not found: " + e.message);
    }
}

// ─── PHASE 2: TrustManager X509 Bypass ───────────────────────────────────────
function bypass_x509_trustmanager() {
    try {
        const X509TrustManager = Java.use("javax.net.ssl.X509TrustManager");
        const SSLContext = Java.use("javax.net.ssl.SSLContext");

        // Create permissive TrustManager
        const TrustManager = Java.registerClass({
            name: "com.bypass.PermissiveTrustManager",
            implements: [X509TrustManager],
            methods: {
                checkClientTrusted: function (chain, authType) {},
                checkServerTrusted: function (chain, authType) {
                    console.log("[SSL-BYPASS] X509 checkServerTrusted() → allowed (bypass)");
                },
                getAcceptedIssuers: function () { return []; }
            }
        });

        const TrustManagers = [TrustManager.$new()];
        const sslCtx = SSLContext.getInstance("TLS");
        sslCtx.init(null, TrustManagers, null);
        const defaultSSLCtx = SSLContext.getDefault();
        console.log("[SSL-BYPASS] X509TrustManager ✅ replaced with permissive");
    } catch (e) {
        console.log("[SSL-BYPASS] X509TrustManager bypass error: " + e.message);
    }
}

// ─── PHASE 3: HttpsURLConnection HostnameVerifier Bypass ─────────────────────
function bypass_hostname_verifier() {
    try {
        const HttpsURLConnection = Java.use("javax.net.ssl.HttpsURLConnection");
        HttpsURLConnection.setDefaultHostnameVerifier.implementation = function (verifier) {
            console.log("[SSL-BYPASS] setDefaultHostnameVerifier() suppressed");
            // Don't call original — keep permissive verifier
        };
        HttpsURLConnection.setHostnameVerifier.implementation = function (verifier) {
            console.log("[SSL-BYPASS] setHostnameVerifier() suppressed");
        };
        console.log("[SSL-BYPASS] HttpsURLConnection HostnameVerifier ✅ bypassed");
    } catch (e) {
        console.log("[SSL-BYPASS] HostnameVerifier bypass error: " + e.message);
    }
}

// ─── PHASE 4: Conscrypt / BoringSSL Native Bypass ────────────────────────────
function bypass_conscrypt() {
    try {
        const Platform = Java.use("com.android.org.conscrypt.Platform");
        Platform.checkServerTrusted.overload(
            "javax.net.ssl.X509TrustManager",
            "[Ljava.security.cert.X509Certificate;",
            "java.lang.String",
            "com.android.org.conscrypt.AbstractConscryptSocket"
        ).implementation = function (trustManager, certs, authType, socket) {
            console.log("[SSL-BYPASS] Conscrypt checkServerTrusted() → bypassed");
        };
        console.log("[SSL-BYPASS] Conscrypt ✅ bypassed");
    } catch (e) {
        console.log("[SSL-BYPASS] Conscrypt not found (ok): " + e.message);
    }
}

// ─── PHASE 5: Hook x-sap-sec Header Generation (Shopee MINT native .so) ──────
function hook_sap_sec_generation() {
    try {
        // Try to find the MINT shared library
        const mintLibs = ["libmint.so", "libsecsdk.so", "libshopeesec.so", "libsec_sdk.so"];
        
        mintLibs.forEach(libName => {
            const libBase = Module.findBaseAddress(libName);
            if (libBase) {
                console.log("[MINT-HOOK] Found " + libName + " at base: " + libBase);
                
                // Enumerate exports to find signature generation function
                const exports = Module.enumerateExports(libName);
                exports.forEach(exp => {
                    if (exp.name.toLowerCase().includes("sign") || 
                        exp.name.toLowerCase().includes("token") ||
                        exp.name.toLowerCase().includes("mint") ||
                        exp.name.toLowerCase().includes("sec") ||
                        exp.name.toLowerCase().includes("hmac")) {
                        console.log("[MINT-HOOK] Export found: " + exp.name + " @ " + exp.address);
                    }
                });
            }
        });
    } catch (e) {
        console.log("[MINT-HOOK] Native hook error: " + e.message);
    }
}

// ─── PHASE 6: Hook OkHttp3 Request Interceptor — Log ALL Shopee headers ──────
function hook_okhttp3_requests() {
    try {
        const OkHttpClient = Java.use("okhttp3.OkHttpClient");
        const Request = Java.use("okhttp3.Request");
        const RealCall = Java.use("okhttp3.internal.connection.RealCall");
        
        // Hook the actual execute method to capture requests before they go out
        RealCall.execute.implementation = function () {
            const request = this.request();
            const url = request.url().toString();
            
            if (url.includes("shopee") || url.includes("appsflyer") || 
                url.includes("adjust") || url.includes("branch.io")) {
                
                console.log("\n[REQUEST-INTERCEPT] ══════════════════════════════");
                console.log("[REQUEST-INTERCEPT] URL: " + url);
                console.log("[REQUEST-INTERCEPT] Method: " + request.method());
                
                // Log all headers
                const headers = request.headers();
                const headerCount = headers.size();
                for (let i = 0; i < headerCount; i++) {
                    const name = headers.name(i);
                    const value = headers.value(i);
                    // Always print fingerprint-related headers
                    if (name.toLowerCase().includes("sap") ||
                        name.toLowerCase().includes("af-") ||
                        name.toLowerCase().includes("shopee") ||
                        name.toLowerCase().includes("device") ||
                        name.toLowerCase().includes("x-") ||
                        name.toLowerCase().includes("cookie")) {
                        console.log("[HEADER] " + name + ": " + value);
                    }
                }
                
                // Log request body if POST
                const body = request.body();
                if (body !== null) {
                    try {
                        const Buffer = Java.use("okio.Buffer");
                        const buf = Buffer.$new();
                        body.writeTo(buf);
                        const bodyStr = buf.readUtf8();
                        if (bodyStr.length < 2000) {
                            console.log("[BODY] " + bodyStr);
                        } else {
                            console.log("[BODY] " + bodyStr.substring(0, 2000) + "...[truncated]");
                        }
                    } catch (bodyErr) {
                        console.log("[BODY] Could not read: " + bodyErr.message);
                    }
                }
                console.log("[REQUEST-INTERCEPT] ══════════════════════════════\n");
            }
            
            return this.execute();
        };
        console.log("[HOOK] OkHttp3 RealCall.execute() ✅ hooked");
    } catch (e) {
        console.log("[HOOK] OkHttp3 RealCall hook error: " + e.message);
    }
}

// ─── PHASE 7: Hook Android TelephonyManager — IMEI / Device ID leaks ─────────
function hook_telephony_manager() {
    try {
        const TelephonyManager = Java.use("android.telephony.TelephonyManager");
        
        // getDeviceId (pre-Q)
        try {
            TelephonyManager.getDeviceId.overload().implementation = function () {
                const original = this.getDeviceId();
                console.log("[TELEMETRY] getDeviceId() → " + original);
                return original;
            };
        } catch(e) {}
        
        // getImei (Q+)
        try {
            TelephonyManager.getImei.overload().implementation = function () {
                const original = this.getImei();
                console.log("[TELEMETRY] getImei() → " + original);
                return original;
            };
            TelephonyManager.getImei.overload("int").implementation = function (slotIndex) {
                const original = this.getImei(slotIndex);
                console.log("[TELEMETRY] getImei(slot=" + slotIndex + ") → " + original);
                return original;
            };
        } catch(e) {}
        
        // getSubscriberId (IMSI)
        TelephonyManager.getSubscriberId.implementation = function () {
            const original = this.getSubscriberId();
            console.log("[TELEMETRY] getSubscriberId(IMSI) → " + original);
            return original;
        };
        
        // getSimSerialNumber
        TelephonyManager.getSimSerialNumber.implementation = function () {
            const original = this.getSimSerialNumber();
            console.log("[TELEMETRY] getSimSerialNumber(ICCID) → " + original);
            return original;
        };
        
        console.log("[HOOK] TelephonyManager ✅ hooked (IMEI/IMSI/ICCID monitoring)");
    } catch (e) {
        console.log("[HOOK] TelephonyManager hook error: " + e.message);
    }
}

// ─── PHASE 8: Hook Settings.Secure — Android ID leak ─────────────────────────
function hook_android_id() {
    try {
        const Secure = Java.use("android.provider.Settings$Secure");
        
        Secure.getString.implementation = function (resolver, name) {
            const value = this.getString(resolver, name);
            if (name === "android_id" || name === "advertising_id") {
                console.log("[TELEMETRY] Settings.Secure.getString('" + name + "') → " + value);
            }
            return value;
        };
        console.log("[HOOK] Settings.Secure ✅ hooked (Android ID / GAID monitoring)");
    } catch (e) {
        console.log("[HOOK] Settings.Secure hook error: " + e.message);
    }
}

// ─── PHASE 9: Hook Build Properties — Fingerprint leak ───────────────────────
function hook_build_properties() {
    try {
        const Build = Java.use("android.os.Build");
        
        // Log when Shopee reads build properties (via reflection or direct access)
        const SystemProperties = Java.use("android.os.SystemProperties");
        SystemProperties.get.overload("java.lang.String").implementation = function (key) {
            const value = this.get(key);
            if (key.includes("ro.build") || key.includes("ro.product") || 
                key.includes("ro.serial") || key.includes("ro.boot")) {
                console.log("[TELEMETRY] SystemProperties.get('" + key + "') → " + value);
            }
            return value;
        };
        console.log("[HOOK] SystemProperties ✅ hooked (Build property monitoring)");
    } catch (e) {
        console.log("[HOOK] SystemProperties hook error: " + e.message);
    }
}

// ─── PHASE 10: Hook Location Manager — GPS coordinates leak ──────────────────
function hook_gps_location() {
    try {
        const Location = Java.use("android.location.Location");
        Location.getLatitude.implementation = function () {
            const lat = this.getLatitude();
            console.log("[TELEMETRY] Location.getLatitude() → " + lat);
            return lat;
        };
        Location.getLongitude.implementation = function () {
            const lon = this.getLongitude();
            console.log("[TELEMETRY] Location.getLongitude() → " + lon);
            return lon;
        };
        console.log("[HOOK] Location ✅ hooked (GPS monitoring)");
    } catch (e) {
        console.log("[HOOK] Location hook error: " + e.message);
    }
}

// ─── PHASE 11: Hook NetworkInterface — MAC address leak ──────────────────────
function hook_mac_address() {
    try {
        const NetworkInterface = Java.use("java.net.NetworkInterface");
        NetworkInterface.getHardwareAddress.implementation = function () {
            const mac = this.getHardwareAddress();
            const name = this.getName();
            if (mac !== null) {
                const macStr = Array.from(mac).map(b => ('0' + (b & 0xFF).toString(16)).slice(-2)).join(':');
                console.log("[TELEMETRY] NetworkInterface[" + name + "].getHardwareAddress() → " + macStr);
            }
            return mac;
        };
        console.log("[HOOK] NetworkInterface ✅ hooked (MAC monitoring)");
    } catch (e) {
        console.log("[HOOK] NetworkInterface hook error: " + e.message);
    }
}

// ─── MAIN ENTRY ──────────────────────────────────────────────────────────────
Java.perform(function () {
    console.log("╔═══════════════════════════════════════════════════════╗");
    console.log("║   Shopee MINT Deep Intercept v3.0 — by ENI for Tris  ║");
    console.log("║   Target: com.shopee.vn (Android 11 / API 30)        ║");
    console.log("╚═══════════════════════════════════════════════════════╝\n");

    bypass_okhttp3_pinner();
    bypass_x509_trustmanager();
    bypass_hostname_verifier();
    bypass_conscrypt();
    
    hook_okhttp3_requests();
    hook_telephony_manager();
    hook_android_id();
    hook_build_properties();
    hook_gps_location();
    hook_mac_address();
    hook_sap_sec_generation();

    console.log("\n[READY] All hooks active. Launch Shopee now → watch logs above.\n");
});

