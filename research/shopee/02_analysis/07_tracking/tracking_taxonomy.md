# Shopee Android — Tracking & Telemetry Analysis

## Evidence-Based Tracking Signal Taxonomy

> Confidence levels: HIGH = direct code path | MEDIUM = multiple indicators | LOW = string/lib only

### JNI Native Tracking
- **Risk**: HIGH | **Category**: Native Tracking | **Confidence**: HIGH
- **Files referencing**: 40146
- **Top evidence**:
  - `smali/androidx/core/graphics/s.smali` (line 33): `const-string v1, "native_instance"`
  - `smali/androidx/core/graphics/s.smali` (line 280): `const-string v13, "native_instance"`
  - `smali/androidx/core/graphics/s.smali` (line 584): `const-string v6, "native_instance"`
  - `smali/androidx/core/graphics/t.smali` (line 55): `const-string v1, "native_instance"`

### Encrypt/Obfuscate
- **Risk**: MEDIUM | **Category**: Data Protection | **Confidence**: HIGH
- **Files referencing**: 5075
- **Top evidence**:
  - `smali/c.smali` (line 194): `const-string v0, "AES"`
  - `smali/c.smali` (line 214): `const-string p1, "AES/CBC/PKCS5Padding"`
  - `smali/c.smali` (line 456): `const-string v5, "AES"`
  - `smali/c.smali` (line 465): `const-string v1, "AES/CBC/PKCS5PADDING"`

### SharedPreferences Storage
- **Risk**: MEDIUM | **Category**: Local Persistence | **Confidence**: HIGH
- **Files referencing**: 4242
- **Top evidence**:
  - `smali/b.smali` (line 7): `.method public static a(Landroid/content/SharedPreferences;Ljava/lang/String;Ljava/lang/St`
  - `smali/b.smali` (line 11): `invoke-interface {p0}, Landroid/content/SharedPreferences;->edit()Landroid/content/SharedP`
  - `smali/b.smali` (line 19): `invoke-interface {p0, p1, p2}, Landroid/content/SharedPreferences$Editor;->putString(Ljava`
  - `smali/b.smali` (line 27): `invoke-interface {p0}, Landroid/content/SharedPreferences$Editor;->apply()V`

### Crypto/Fingerprint
- **Risk**: MEDIUM | **Category**: Security/Fingerprint | **Confidence**: HIGH
- **Files referencing**: 2419
- **Top evidence**:
  - `smali/a.smali` (line 54): `invoke-static {p1}, Ljava/security/MessageDigest;->getInstance(Ljava/lang/String;)Ljava/se`
  - `smali/a.smali` (line 89): `invoke-virtual {p1, v2, v5, v3}, Ljava/security/MessageDigest;->update([BII)V`
  - `smali/a.smali` (line 107): `invoke-virtual {p1}, Ljava/security/MessageDigest;->digest()[B`
  - `smali/a.smali` (line 241): `const-string p1, "MessageDigest5Utils"`

### Clipboard
- **Risk**: MEDIUM | **Category**: User Data | **Confidence**: HIGH
- **Files referencing**: 2197
- **Top evidence**:
  - `smali/androidx/navigation/k.smali` (line 1711): `invoke-virtual {p2, v1}, Landroid/content/res/TypedArray;->getText(I)Ljava/lang/CharSequen`
  - `smali/androidx/appcompat/app/d$a.smali` (line 89): `invoke-virtual {v1, p1}, Landroid/content/Context;->getText(I)Ljava/lang/CharSequence;`
  - `smali/androidx/appcompat/app/d$a.smali` (line 582): `invoke-virtual {v1, p1}, Landroid/content/Context;->getText(I)Ljava/lang/CharSequence;`
  - `smali/androidx/appcompat/app/d$a.smali` (line 613): `invoke-virtual {v1, p1}, Landroid/content/Context;->getText(I)Ljava/lang/CharSequence;`

### SQLite Storage
- **Risk**: MEDIUM | **Category**: Local Persistence | **Confidence**: HIGH
- **Files referencing**: 1876
- **Top evidence**:
  - `smali/androidx/room/f0.smali` (line 1808): `const-string v1, "Cannot return a SupportSQLiteOpenHelper since no SupportSQLiteOpenHelper`
  - `smali/androidx/room/migration/b.smali` (line 114): `const-string v0, "Migration functionality with a SupportSQLiteDatabase (without a provided`
  - `smali/androidx/sqlite/db/d$a.smali` (line 235): `invoke-static {v0}, Landroid/database/sqlite/SQLiteDatabase;->deleteDatabase(Ljava/io/File`
  - `smali/androidx/sqlite/db/framework/a.smali` (line 6): `.implements Landroid/database/sqlite/SQLiteDatabase$CursorFactory;`

### Build Fingerprint
- **Risk**: MEDIUM | **Category**: Device Metadata | **Confidence**: HIGH
- **Files referencing**: 1837
- **Top evidence**:
  - `smali/android/support/v4/media/session/MediaSessionCompat.smali` (line 25): `sget v0, Landroid/os/Build$VERSION;->SDK_INT:I`
  - `smali/android/support/v4/media/session/MediaSessionCompat.smali` (line 45): `sget-object v0, Landroid/os/Build$VERSION;->CODENAME:Ljava/lang/String;`
  - `smali/androidx/activity/d0.smali` (line 491): `sget v0, Landroid/os/Build$VERSION;->SDK_INT:I`
  - `smali/androidx/activity/e0.smali` (line 216): `sget v0, Landroid/os/Build$VERSION;->SDK_INT:I`

### Network State
- **Risk**: LOW | **Category**: Network Metadata | **Confidence**: HIGH
- **Files referencing**: 892
- **Top evidence**:
  - `smali/androidx/work/impl/utils/n.smali` (line 7): `.method public static bridge synthetic a(Landroid/net/ConnectivityManager;Landroid/net/Con`
  - `smali/androidx/work/impl/utils/n.smali` (line 11): `invoke-virtual {p0, p1}, Landroid/net/ConnectivityManager;->registerDefaultNetworkCallback`
  - `smali/androidx/work/impl/constraints/trackers/j$a.smali` (line 2): `.super Landroid/net/ConnectivityManager$NetworkCallback;`
  - `smali/androidx/work/impl/constraints/trackers/j$a.smali` (line 30): `invoke-direct {p0}, Landroid/net/ConnectivityManager$NetworkCallback;-><init>()V`

### Accessibility
- **Risk**: HIGH | **Category**: Behavioral Tracking | **Confidence**: HIGH
- **Files referencing**: 847
- **Top evidence**:
  - `smali/android/view/accessibility/AccessibilityManager$AccessibilityServicesStateChangeListener.smali` (line 1): `.class public interface abstract synthetic Landroid/view/accessibility/AccessibilityManage`
  - `smali/androidx/appcompat/view/h.smali` (line 119): `.method public dispatchPopulateAccessibilityEvent(Landroid/view/accessibility/Accessibilit`
  - `smali/androidx/appcompat/view/h.smali` (line 127): `invoke-interface {v0, p1}, Landroid/view/Window$Callback;->dispatchPopulateAccessibilityEv`
  - `smali/androidx/appcompat/widget/ActionMenuView.smali` (line 178): `.method public dispatchPopulateAccessibilityEvent(Landroid/view/accessibility/Accessibilit`

### IMEI
- **Risk**: HIGH | **Category**: Hardware Identifier | **Confidence**: HIGH
- **Files referencing**: 453
- **Top evidence**:
  - `smali/android/telephony/TelephonyManager$CellInfoCallback.smali` (line 1): `.class public synthetic Landroid/telephony/TelephonyManager$CellInfoCallback;`
  - `smali/androidx/appcompat/app/AppCompatDelegateImpl.smali` (line 8889): `invoke-virtual {p2}, Landroid/view/KeyEvent;->getDeviceId()I`
  - `smali/androidx/appcompat/app/k0.smali` (line 499): `invoke-virtual {p2}, Landroid/view/KeyEvent;->getDeviceId()I`
  - `smali/androidx/appcompat/app/n0.smali` (line 609): `invoke-virtual {p2}, Landroid/view/KeyEvent;->getDeviceId()I`

### Serial Number
- **Risk**: HIGH | **Category**: Hardware Identifier | **Confidence**: HIGH
- **Files referencing**: 449
- **Top evidence**:
  - `smali/com/facebook/LegacyTokenHelper$Companion.smali` (line 367): `invoke-virtual {p1, v0}, Landroid/os/Bundle;->getSerializable(Ljava/lang/String;)Ljava/io/`
  - `smali_classes12/com/shopee/sz/sellersupport/chat/data/entity/OrderInfoEntity.smali` (line 489): `.method public getSerial_number()Ljava/lang/String;`
  - `smali_classes14/com/shopee/shopeepaysdk/auth/biometric/core/system/biometric/BiometricEmptyActivity.smali` (line 463): `invoke-virtual {p1, v2}, Landroid/content/Intent;->getSerializableExtra(Ljava/lang/String;`
  - `smali_classes14/com/shopee/shopeepaysdk/auth/password/ui/forgetpp/f0.smali` (line 184): `invoke-virtual {p1, v0}, Landroid/os/Bundle;->getSerializable(Ljava/lang/String;)Ljava/io/`

### Sensor Data
- **Risk**: MEDIUM | **Category**: Behavioral Fingerprint | **Confidence**: HIGH
- **Files referencing**: 425
- **Top evidence**:
  - `smali/androidx/loader/app/b$a.smali` (line 110): `invoke-virtual {p3, p1, p0}, Landroidx/loader/content/c;->registerListener(ILandroidx/load`
  - `smali/androidx/loader/app/b$a.smali` (line 288): `invoke-virtual {v0, p0}, Landroidx/loader/content/c;->unregisterListener(Landroidx/loader/`
  - `smali/androidx/loader/content/c.smali` (line 619): `.method public registerListener(ILandroidx/loader/content/c$c;)V`
  - `smali/androidx/loader/content/c.smali` (line 874): `.method public unregisterListener(Landroidx/loader/content/c$c;)V`

### GPS Location
- **Risk**: HIGH | **Category**: Location | **Confidence**: HIGH
- **Files referencing**: 301
- **Top evidence**:
  - `smali/androidx/appcompat/app/AppCompatDelegateImpl$i.smali` (line 362): `invoke-virtual {v6}, Landroid/location/Location;->getLatitude()D`
  - `smali/androidx/appcompat/app/AppCompatDelegateImpl$i.smali` (line 386): `invoke-virtual {v6}, Landroid/location/Location;->getLatitude()D`
  - `smali/androidx/appcompat/app/AppCompatDelegateImpl$i.smali` (line 434): `invoke-virtual {v6}, Landroid/location/Location;->getLatitude()D`
  - `smali/androidx/appcompat/app/AppCompatDelegateImpl.smali` (line 6239): `check-cast v2, Landroid/location/LocationManager;`

### Google Ad ID (GAID)
- **Risk**: HIGH | **Category**: Advertising Identifier | **Confidence**: HIGH
- **Files referencing**: 231
- **Top evidence**:
  - `smali/com/appsflyer/internal/AFf1uSDK$AFa1zSDK.smali` (line 30): `.field private isLimitAdTrackingEnabled:Ljava/lang/Boolean;`
  - `smali/com/appsflyer/internal/AFf1uSDK$AFa1zSDK.smali` (line 75): `iput-object p2, p0, Lcom/appsflyer/internal/AFf1uSDK$AFa1zSDK;->isLimitAdTrackingEnabled:L`
  - `smali/com/appsflyer/internal/AFf1uSDK$AFa1zSDK.smali` (line 142): `iget-object p2, p0, Lcom/appsflyer/internal/AFf1uSDK$AFa1zSDK;->isLimitAdTrackingEnabled:L`
  - `smali/com/appsflyer/internal/AFf1uSDK$AFa1zSDK.smali` (line 179): `iget-object v0, p0, Lcom/appsflyer/internal/AFf1uSDK$AFa1zSDK;->isLimitAdTrackingEnabled:L`

### Android ID (SSAID)
- **Risk**: HIGH | **Category**: Persistent Identifier | **Confidence**: HIGH
- **Files referencing**: 120
- **Top evidence**:
  - `smali/androidx/core/app/j0$d.smali` (line 915): `invoke-static {v0, v5}, Landroid/provider/Settings$Secure;->getString(Landroid/content/Con`
  - `smali/com/appsflyer/deeplink/DeepLink.smali` (line 331): `const-string v47, "android_id"`
  - `smali/com/appsflyer/deeplink/DeepLink.smali` (line 335): `const-string v48, "sha1_android_id"`
  - `smali/com/appsflyer/deeplink/DeepLink.smali` (line 339): `const-string v49, "md5_android_id"`

### WebView UserAgent
- **Risk**: MEDIUM | **Category**: Device Fingerprint | **Confidence**: HIGH
- **Files referencing**: 103
- **Top evidence**:
  - `smali/com/facebook/internal/WebDialog.smali` (line 1171): `invoke-virtual {v1}, Landroid/webkit/WebView;->getSettings()Landroid/webkit/WebSettings;`
  - `smali/com/facebook/internal/WebDialog.smali` (line 1191): `invoke-virtual {v1, v4}, Landroid/webkit/WebSettings;->setJavaScriptEnabled(Z)V`
  - `smali/com/facebook/internal/WebDialog.smali` (line 1289): `invoke-virtual {v1}, Landroid/webkit/WebView;->getSettings()Landroid/webkit/WebSettings;`
  - `smali/com/facebook/internal/WebDialog.smali` (line 1306): `invoke-virtual {v1, v2}, Landroid/webkit/WebSettings;->setSavePassword(Z)V`

### Account Manager
- **Risk**: HIGH | **Category**: Account Identity | **Confidence**: HIGH
- **Files referencing**: 46
- **Top evidence**:
  - `smali_classes2/com/google/android/gms/auth/zzl.smali` (line 690): `invoke-static {p0}, Landroid/accounts/AccountManager;->get(Landroid/content/Context;)Landr`
  - `smali_classes2/com/google/android/gms/auth/zzl.smali` (line 702): `invoke-virtual {p0, v0, p1}, Landroid/accounts/AccountManager;->invalidateAuthToken(Ljava/`
  - `smali_classes2/com/google/android/gms/measurement/internal/zzaq.smali` (line 11): `.field private zzc:Landroid/accounts/AccountManager;`
  - `smali_classes2/com/google/android/gms/measurement/internal/zzaq.smali` (line 254): `iget-object v3, p0, Lcom/google/android/gms/measurement/internal/zzaq;->zzc:Landroid/accou`

### Installed Apps
- **Risk**: HIGH | **Category**: App Inventory | **Confidence**: HIGH
- **Files referencing**: 33
- **Top evidence**:
  - `smali/androidx/core/widget/h$e.smali` (line 459): `invoke-virtual {v2, v5, v6}, Landroid/content/pm/PackageManager;->queryIntentActivities(La`
  - `smali/androidx/core/content/pm/d1.smali` (line 117): `invoke-virtual {v1, v2, v3}, Landroid/content/pm/PackageManager;->queryIntentActivities(La`
  - `smali/com/facebook/internal/Utility.smali` (line 3665): `invoke-virtual {v4, v1, v5}, Landroid/content/pm/PackageManager;->queryIntentActivities(La`
  - `smali/com/facebook/internal/Utility.smali` (line 3673): `const-string v4, "packageManager.queryIntentActivities(intent, PackageManager.MATCH_DEFAUL`

### MAC Address
- **Risk**: HIGH | **Category**: Hardware Identifier | **Confidence**: HIGH
- **Files referencing**: 30
- **Top evidence**:
  - `smali/com/appsflyer/internal/AFi1vSDK.smali` (line 169): `invoke-static {}, Ljava/net/NetworkInterface;->getNetworkInterfaces()Ljava/util/Enumeratio`
  - `smali/com/appsflyer/internal/AFi1vSDK.smali` (line 245): `check-cast v2, Ljava/net/NetworkInterface;`
  - `smali/com/appsflyer/internal/AFi1vSDK.smali` (line 249): `invoke-virtual {v2}, Ljava/net/NetworkInterface;->isUp()Z`
  - `smali/com/appsflyer/internal/AFi1vSDK.smali` (line 264): `invoke-virtual {v2}, Ljava/net/NetworkInterface;->getName()Ljava/lang/String;`

### HTTP Headers
- **Risk**: HIGH | **Category**: Network Fingerprint | **Confidence**: LOW
- **Files referencing**: 2
- **Top evidence**:
  - `smali_classes5/com/shopee/app/network/a.smali` (line 346): `const-string v1, "af-ac-enc-sz-token"`
  - `smali_classes9/com/shopeepay/network/gateway/interceptor/impl/b.smali` (line 66): `const-string v2, "af-ac-enc-sz-token"`

