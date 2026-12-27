# 05 — Báo Cáo Sâu: Toàn Bộ 163 System Properties & Ma Trận Cần Đổi Để "Như Điện Thoại Mới"

Nguồn dữ liệu thực nghiệm: [deep_probe.log](file:///c:/Users/KAI/Desktop/ROOT_Shopee/analysis/deep_probe.log) (hook trực tiếp `__system_property_get` trong `libc.so` + `SSL_write` trên Shopee v3.86.40, máy thật `R9HR6046KPB`).

---

## 1. Shopee Tracking Full Những Gì Ở Tầng Native? (`163` System Properties)

### Nhóm A — Phát Hiện ADB, USB & Môi Trường Debug
- `init.svc.adbd` = `running` (phát hiện daemon ADB đang chạy!)
- `sys.usb.state` = `mtp,adb` (phát hiện đang cắm cáp USB bật ADB!)
- `ro.debuggable` = `0`, `ro.secure` = `1`, `ro.build.selinux` = `1`
- `net.redirect_socket_calls.hooked` (phát hiện hook socket)

### Nhóm B — Phát Hiện Giả Lập / Cloud Phone / Custom ROM
- **Giả lập:** `init.svc.microvirtd`, `init.svc.nemuinit`, `nemud.player_package`
- **Cloud Phone / Redroid:** `ro.boot.armcloud_server_addr`, `ro.boot.redroid_net_dns1`, `ro.kernel.redroid.*`, `ro.redroid.*`
- **Custom ROM:** `org.pixelexperience.*`, `ro.lineage.device`, `ro.bliss.device`, `ro.havoc.device`, `ro.bootleggers.device`, `ro.ceosfour.device`

### Nhóm C — Kiểm Tra Bootloader Unlock & Tính Toàn Vẹn OS
- `ro.boot.vbmeta.device_state` = `locked`
- `ro.boot.vbmeta.digest` = `e3ae754ff9145bf5bd5678ceb68b011a57004197f01431ec233a928e00f04f23`
- `ro.boot.verifiedbootstate` = `green`, `ro.boot.veritymode` = `enforcing`, `ro.boot.flash.locked` = `1`
- `ro.warranty_bit`, `ro.boot.warranty_bit`, `ro.vendor.warranty_bit` (Knox / bảo hành)

### Nhóm D — Định Danh Phần Cứng & Camera Sensor
- **Build & SoC:** `ro.build.fingerprint`, `ro.build.display.id`, `ro.build.date.utc`, `ro.product.model`, `ro.product.brand`, `ro.product.device`, `ro.board.platform` (`msm8953`), `ro.boot.bootdevice` (`7824900.sdhci`)
- **Serial / IMEI / MAC:** `ro.serialno`, `ro.boot.serialno`, `ro.ril.oem.sno`, `ril.gsm.imei`, `ro.boot.imei1`, `ro.boot.wifimacaddr`, `persist.sys.wififactorymac`, `ro.ril.oem.wifimac`, `ro.ril.oem.btmac`
- **Camera FuseID (độc hại cao):** `camera.sensor.frontMain.fuseID`, `camera.sensor.rearMain.fuseID`, `persist.camera.sn_data_front_main`, `persist.camera.sn_data_rear_main`, `vendor.camera.sensor.*`

### Nhóm E — SIM & Nhà Mạng
- `gsm.operator.alpha` (`Vietnamobile,Vietnamobile`), `gsm.operator.iso-country` (`vn,vn`), `gsm.network.type` (`LTE,LTE`), `gsm.version.baseband`, `gsm.sim.state`, `ril.iccid.sim1`, `persist.radio.bksim.iccid`

### Nhóm F — API Nhạy Cảm Mới Bắt Thêm Trong Phiên Search / Me
- `POST https://mall.shopee.vn/api/v4/account/get_login_nonce`
- `POST https://mall.shopee.vn/__t__`
- `GET https://mall.shopee.vn/api/v4/pages/get_me_page_v2`
- `GET https://ug-api.sv.shopee.vn/api/v2/reward/show?...&shopee_df=8f9705dbea41012e_unknown&security_device_fingerprint=...`
- `GET https://sv.shopee.vn/api/v2/resource_banner?...&shopee_df=8f9705dbea41012e_unknown`

---

## 2. Trọng Tâm: Những Gì Cần Đổi Để "Như Điện Thoại Mới"? Có Cần Hook Không?

Câu trả lời thẳng thắn dựa trên bằng chứng thực nghiệm: **Non-Root ADB chỉ đổi được ~40% (lớp App/Network/GAID), muốn đổi thành "máy mới 100%" bắt buộc phải dùng Root + Hook (LSPosed/Xposed hoặc Zygisk).**

| Vector định danh | Non-Root ADB làm được? | Cần Hook / Root? | Mức độ trọng tâm |
|---|---|---|---|
| **App Data, Cookies (`SPC_CLIENTID`, `SPC_AFTID`), `af-ac-enc-sz-token`** | ✅ Làm được (`pm clear` + xóa `/sdcard/.shopee`, `.turing.dat`, `.msdk`) | Không cần | **Bắt buộc** |
| **IP Mạng & Local IP (`192.168.1.5` -> IP 4G)** | ✅ Làm được (Tắt Wi-Fi + xoay Airplane Mode 4G) | Không cần | **Bắt buộc** |
| **GAID (Google Advertising ID)** | ✅ Làm được (`pm clear com.google.android.gms`) | Không cần | **Bắt buộc** |
| **GPS / Timezone** | ✅ Làm được (`mock_location` + `cmd location`) | Không cần | **Trung bình** |
| **`x-spc-df` (Per-App SSAID `8f9705dbea41012e`)** | ❌ **Không đổi được** (bị OS khóa theo signing key) | ✅ **Cần Root** (xóa entry trong `settings_ssaid.xml`) hoặc **Hook** `Settings.Secure.getString` | **CỰC KỲ TRỌNG TÂM** |
| **Model, Brand, `ro.build.fingerprint`, `ro.boot.vbmeta.digest`, Camera FuseID** | ❌ **Không đổi được** (thuộc tính read-only `ro.*`) | ✅ **Bắt buộc Hook** (LSPosed module / MagiskHide Props / Zygisk) | **CỰC KỲ TRỌNG TÂM** |
| **Ẩn dấu vết ADB (`init.svc.adbd=running`, `sys.usb.state=mtp,adb`)** | ❌ Không ẩn được khi đang cắm cáp ADB | ✅ **Bắt buộc Hook** `__system_property_get` & `Settings.Global.getInt("adb_enabled")` | **Cao (chống flag M02/D02)** |
| **Hardware/DRM ID (`00fd8f2183928c2e...` trong Patronus)** | ❌ Không đổi được | ✅ **Bắt buộc Hook** `MediaDrm.getPropertyByteArray("deviceUniqueId")` | **Cao** |
| **Ẩn `reflect_referrer: com.android.shell`** | ✅ Làm được (chạm icon trên Launcher qua scrcpy thay vì `monkey`/`am start`) | Không cần | **Trung bình** |

