# Identity & Session Model

## Identifier Taxonomy (Evidence-Based)

| Identifier | Collection Method | Persistence | Reset-able | Evidence |
|------------|-------------------|-------------|------------|---------|
| IMEI | TelephonyManager.getDeviceId/getImei | Hardware | No | MEDIUM |
| Android ID (SSAID) | Settings.Secure.android_id | Per-app-install | Via factory reset | HIGH |
| MAC Address | NetworkInterface.getHardwareAddress | Hardware | Varies by Android version | MEDIUM |
| Google Ad ID (GAID) | AdvertisingIdClient | Resettable | Yes | HIGH |
| GPS Coordinates | LocationManager / FusedLocationProvider | Session | N/A | HIGH |
| Serial Number | Build.SERIAL | Hardware | No | LOW |
| Account ID | Shopee login session | Server-side | Per-logout | HIGH |
| Session Token | Auth cookie/JWT | Per-session | Per-session expiry | HIGH |
| Device Fingerprint | Composite (Build props + sensors) | Computed | Partial | MEDIUM |
| IP Address | Network request origin | Session | Via VPN/mobile IP | MEDIUM |
| Baseband/IMSI | TelephonyManager.getSubscriberId | SIM | Per-SIM change | LOW |

## Signal Correlation Model

```
Hardware Layer:          IMEI + Serial + MAC + SoC fingerprint
        ↓
OS Layer:                Android ID (SSAID) + Build.FINGERPRINT + Locale/TZ
        ↓
Platform Layer:          GAID + Google Play Integrity Token + Firebase IID
        ↓
App Layer:               Shopee User ID + Session token + Install ID
        ↓
Behavioral Layer:        GPS + Sensor patterns + Tap timing + Navigation sequence
        ↓
Network Layer:           IP address + DNS patterns + TLS fingerprint
        ↓ 
Risk Engine:             Cross-layer correlation → Risk Score → M02/D02/L01 flags
```

## Anti-Bypass Detection Vectors (Shopee MINT/Risk Engine)

Based on static evidence, Shopee likely checks:
1. IMEI validity (Luhn algorithm check)
2. Android ID uniqueness vs historical DB  
3. GAID ↔ Android ID correlation consistency
4. GPS coordinates vs IP geolocation (mismatch = risk flag)
5. Device timezone vs locale vs carrier (inconsistency = risk flag)
6. Build.FINGERPRINT authenticity (emulator detection)
7. Install history via Play Integrity API
8. Behavioral telemetry baseline deviation
