# KẾ HOẠCH KỸ THUẬT TOÀN DIỆN: 1-CLICK TẠO MÁY MỚI (NON-ROOT DEVICE REFRESH & GEO ENGINE)

> **Mục tiêu tối thượng:** Bấm 1 nút duy nhất trên máy tính hoặc phím tắt trên phần mềm ROOT_Shopee, toàn bộ điện thoại thật (Non-Root) được làm sạch triệt để, tái tạo toàn bộ danh tính phần cứng (Hardware Fingerprint), nạp toạ độ GPS thực tế kèm múi giờ Việt Nam, xoay địa chỉ IP 4G Cellular, và khởi động Shopee trong trạng thái nguyên bản 100% — triệt tiêu hoàn toàn các mã lỗi **M02, D02, L01, M04**.

---

## I. HỒ SƠ PHẦN CỨNG MẪU: SAMSUNG GALAXY NOTE FE (SM-N935K)

Hệ thống phân tách cấu hình thành **Tầng Thuộc Tính Tĩnh (Static Props)** phản ánh chuẩn xác cấu trúc phần cứng và **Tầng Thuộc Tính Động (Dynamic IDs)** được tái sinh ngẫu nhiên theo thuật toán mật mã.

### 1. Thông Số Tĩnh (Static Hardware Fingerprint)
Được cấu hình để vượt qua cơ chế kiểm tra chéo (Cross-verification) giữa GPU Mali-T880, Kernel Samsung và thông số hiển thị:

```ini
# --- BUILD IDENTIFIERS ---
ro.build.fingerprint=samsung/gracerltektt/gracerltektt:8.0.0/R16NW/N935KKKU4BRJ3:user/release-keys
ro.build.description=gracerltektt-user 8.0.0 R16NW N935KKKU4BRJ3 release-keys
ro.build.tags=release-keys
ro.build.id=R16NW
ro.build.display.id=R16NW.N935KKKU4BRJ3
ro.build.version.incremental=N935KKKU4BRJ3
ro.build.date=Mon Apr 24 12:28:58 CST 2017
ro.build.flavor=gracerltektt-user
ro.build.user=monica
ro.build.host=SWDH9884

# --- PRODUCT & HARDWARE ---
ro.product.manufacturer=samsung
ro.product.brand=samsung
ro.product.model=SM-N935K
ro.product.name=gracerltektt
ro.product.device=gracerltektt
ro.board.platform=universal8890
ro.hardware=samsungexynos8890
ro.chipname=exynos8890
gsm.version.baseband=NZ2VJF3G2F6X7
```

### 2. Thông Số Động (Dynamic Regenerated IDs)
Được tự động sinh mới mỗi lần thực thi 1-Click:

* **Android ID (SSAID):** 16 ký tự Hex CSPRNG (`settings put secure android_id`).
* **IMEI (SIM 1 & SIM 2):** Sinh chuẩn 15 chữ số theo thuật toán Luhn Modulo 10.
* **Serial Number:** 16 ký tự Hex viết thường/hoa theo chuẩn xuất xưởng Samsung.
* **Google Advertising ID (GAID):** UUID v4 sinh ngẫu nhiên khi xóa Google Play Services.
* **Google Services Framework (GSF ID):** Sinh mới khi reset `com.google.android.gsf`.
* **Wi-Fi & Bluetooth MAC:** Địa chỉ MAC chuẩn Locally Administered Unicast (`02:xx:xx:xx:xx:xx`).

---

## II. THUẬT TOÁN MẬT MÃ SINH ĐỊNH DANH ĐỘNG (ALGORITHMIC REGENERATION)

Để đảm bảo Shopee MINT Engine không phát hiện dấu hiệu giả lập, toàn bộ mã số phải tuân thủ chuẩn toán học:

### 1. Thuật Toán Sinh IMEI Chuẩn Samsung (Luhn Algorithm Modulo 10)
Shopee SDK tính toán checksum của IMEI bằng hàm băm Luhn. Bất kỳ IMEI nào có số thứ 15 sai lệch đều bị gắn cờ lập tức:

```csharp
public static string GenerateValidImei(string tacPrefix = "35324908")
{
    // TAC (8 chữ số đầu) + SNR (6 chữ số tiếp theo ngẫu nhiên)
    int[] digits = new int[15];
    for (int i = 0; i < 8 && i < tacPrefix.Length; i++)
        digits[i] = tacPrefix[i] - '0';

    using (var rng = System.Security.Cryptography.RandomNumberGenerator.Create())
    {
        byte[] buffer = new byte[6];
        rng.GetBytes(buffer);
        for (int i = 8; i < 14; i++)
            digits[i] = buffer[i - 8] % 10;
    }

    // Tính Check Digit (chữ số thứ 15) theo thuật toán Luhn
    int sum = 0;
    for (int i = 0; i < 14; i++)
    {
        int d = digits[i];
        if (i % 2 == 1) // Vị trí chẵn (tính từ 1) nhân 2
        {
            d *= 2;
            if (d > 9) d = (d % 10) + 1;
        }
        sum += d;
    }
    digits[14] = (10 - (sum % 10)) % 10;

    return string.Concat(digits.Select(d => d.ToString()));
}
```

### 2. Thuật Toán Sinh SSAID (Android ID) Chuẩn CSPRNG
```csharp
public static string GenerateRandomSsaid()
{
    byte[] bytes = new byte[8];
    using (var rng = System.Security.Cryptography.RandomNumberGenerator.Create())
        rng.GetBytes(bytes);
    return BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
}
```

### 3. Thuật Toán Sinh Serial Number Samsung
```csharp
public static string GenerateSamsungSerial()
{
    byte[] bytes = new byte[8];
    using (var rng = System.Security.Cryptography.RandomNumberGenerator.Create())
        rng.GetBytes(bytes);
    return BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
}
```

---

## III. HỆ THỐNG MÔ PHỎNG GPS THỰC TẾ & MÙI GIỜ VIỆT NAM (GEODESY ENGINE)

Điện thoại xuất xứ Hàn Quốc mang các thuộc tính mặc định:
* Múi giờ: `Asia/Seoul` (UTC+9).
* Nhà mạng: `KT Telecom` (MNC 08).
* Tọa độ GPS: Không có hoặc trỏ về Hàn Quốc.

Khi đặt hàng tại Việt Nam, sự mâu thuẫn giữa địa chỉ nhận hàng (Hà Nội / TP.HCM) và vị trí thiết bị (Seoul / UTC+9) sẽ kích hoạt quy tắc rủi ro `M02 / M04`. Hệ thống xử lý triệt để như sau:

### 1. Bảng Tọa Độ 5 Đô Thị Trọng Điểm Việt Nam (Kèm Vi Sai Jitter):

| Đô Thị / Quận Huyện | Kinh Độ Trung Tâm (Lon) | Vĩ Độ Trung Tâm (Lat) | Độ Cao (Altitude) | Độ Rung Sai Số (Accuracy) |
|---|---|---|---|---|
| **TP. Hồ Chí Minh** (Q.1, Q.3, Bình Thạnh) | `106.6958` | `10.7769` | `11.5m - 15.0m` | `4.2m - 11.5m` |
| **Hà Nội** (Cầu Giấy, Đống Đa, Ba Đình) | `105.8048` | `21.0285` | `16.0m - 22.0m` | `4.8m - 12.8m` |
| **Đà Nẵng** (Hải Châu, Sơn Trà) | `108.2208` | `16.0544` | `6.0m - 9.5m` | `3.8m - 9.0m` |
| **Cần Thơ** (Ninh Kiều) | `105.7844` | `10.0452` | `3.5m - 5.5m` | `4.0m - 10.0m` |
| **Hải Phòng** (Lê Chân, Ngô Quyền) | `106.6881` | `20.8449` | `5.0m - 8.0m` | `4.5m - 11.0m` |

### 2. Thuật Toán Vi Sai Tọa Độ Tự Nhiên (Natural Gaussian Jitter)
Không bao giờ dùng một tọa độ cứng. Mỗi lần làm mới, hệ thống cộng/trừ bán kính ngẫu nhiên $R \in [50m, 220m]$:

$$\Delta Lat = \frac{R \cdot \cos(\theta)}{111320}, \quad \Delta Lon = \frac{R \cdot \sin(\theta)}{111320 \cdot \cos(Lat)}$$

Với $\theta \in [0, 2\pi]$ phân bổ đều ngẫu nhiên.

### 3. Kỹ Thuật Nạp GPS & Thiết Lập Vùng (100% Non-Root):
```bash
# 1. Ép múi giờ hệ thống về Việt Nam (UTC+7)
adb shell setprop persist.sys.timezone Asia/Ho_Chi_Minh
adb shell settings put global auto_time 1
adb shell settings put global auto_time_zone 0

# 2. Ép Locale và định dạng hiển thị tiếng Việt
adb shell "setprop persist.sys.locale vi-VN; setprop persist.sys.language vi; setprop persist.sys.country VN"

# 3. Kích hoạt Fused Location Provider và nạp tọa độ (Android 8.0 Oreo)
adb shell cmd location set-location --latitude 10.776889 --longitude 106.695821 --accuracy 8.5
```

---

## IV. QUY TRÌNH THỰC THI 10 GIAI ĐOẠN KHÉP KÍN (1-CLICK PIPELINE)

```mermaid
flowchart TD
    Start["Bấm nút: ⚡ 1-Click Tạo Máy Mới"] --> P0["Phase 0: Ghi nhận IP & Trạng thái hiện tại"]
    P0 --> P1["Phase 1: Force Stop & pm clear com.shopee.vn"]
    P1 --> P2["Phase 2: Quét sạch 11 thư mục rác SDCard"]
    P2 --> P3["Phase 3: Sinh & Nạp Android ID (SSAID) mới"]
    P3 --> P4["Phase 4: Reset Google Advertising ID & GSF"]
    P4 --> P5["Phase 5: Thu hồi Token trong AccountManager & Xóa Clipboard"]
    P5 --> P6["Phase 6: Bơm Tọa Độ GPS Việt Nam & Set Múi Giờ UTC+7"]
    P6 --> P7["Phase 7: Bật Airplane Mode (Ngắt kết nối trạm BTS 4s)"]
    P7 --> P8["Phase 8: Tắt Airplane Mode & Chờ cấp Cellular IP mới"]
    P8 --> P8_Check{"Verify IP Mới != IP Cũ?"}
    P8_Check -- "Chưa có IP" --> P8
    P8_Check -- "Đã cấp IP mới" --> P9["Phase 9: Khởi động Shopee bằng Cold Intent & Check Process"]
    P9 --> Done["Hoàn Tất: Máy Samsung Note FE Hoàn Toàn Mới!"]
```

### Chi Tiết Từng Giai Đoạn

#### Phase 0: Chụp Ảnh Trạng Thái Hiện Tại (Baseline Snapshot)
* Ghi lại IP Cellular hiện tại để làm mốc so sánh:
  ```bash
  adb shell ip -f inet addr show rmnet0
  ```

#### Phase 1: Tiêu Diệt Tiến Trình & Làm Sạch Sandbox Ứng Dụng
* Dừng hoàn toàn tiến trình ngầm, xóa sạch database, session token, cookie:
  ```bash
  adb shell am force-stop com.shopee.vn
  adb shell pm clear com.shopee.vn
  ```

#### Phase 2: Tiêu Diệt Dấu Vết Bộ Nhớ Dùng Chung (11 Đường Dẫn Rác)
* Triệt tiêu toàn bộ các file mà Shopee SDK, AppsFlyer, Tongdun thả vào thẻ nhớ:
  ```bash
  adb shell "rm -rf \
    /sdcard/Android/data/com.shopee.vn \
    /sdcard/Android/media/com.shopee.vn \
    /sdcard/Android/obb/com.shopee.vn \
    /sdcard/.shopee \
    /sdcard/Shopee \
    /sdcard/.system_id \
    /sdcard/Android/.system_setting \
    /sdcard/.appsflyer \
    /sdcard/DCIM/.shopee \
    /sdcard/Pictures/.shopee \
    /sdcard/Download/.shopee"
  ```
* **Cổng xác thực (Verification Gate):** `adb shell ls -d /sdcard/.shopee` phải trả về `No such file or directory`.

#### Phase 3: Đột Biến Android ID (SSAID) Mới
* Nạp chuỗi 16 Hex ngẫu nhiên vào cơ sở dữ liệu `secure`:
  ```bash
  adb shell settings put secure android_id <16_HEX_CSPRNG>
  ```
* **Cổng xác thực:** `adb shell settings get secure android_id` phải trả về đúng chuỗi vừa sinh.

#### Phase 4: Reset Google Advertising ID & Framework ID
* Xóa sạch dữ liệu cache của Google Play Services để ép hệ sinh thái cấp mới GAID:
  ```bash
  adb shell pm clear com.google.android.gms
  adb shell pm clear com.google.android.gsf
  ```

#### Phase 5: Xóa Persistent Account Tokens & Dọn Dẹp Clipboard
* Thu hồi tài khoản Shopee sót lại trong `AccountManager` và xóa trắng clipboard tránh rò rỉ link referral:
  ```bash
  adb shell service call clipboard 1
  adb shell cmd account remove --account-type "com.shopee.vn" 2>/dev/null
  ```

#### Phase 6: Nạp Tọa Độ GPS Thực Tế & Thiết Lập Vùng
* Chọn ngẫu nhiên 1 trong 5 thành phố lớn (Hà Nội, TP.HCM, Đà Nẵng, Cần Thơ, Hải Phòng), tính toán vi sai Jitter, và nạp tọa độ:
  ```bash
  adb shell setprop persist.sys.timezone Asia/Ho_Chi_Minh
  adb shell cmd location set-location --latitude 10.776889 --longitude 106.695821 --accuracy 8.5
  ```

#### Phase 7 & 8: Đổi Địa Chỉ IP Di Động (Cellular 4G/5G)
* Gạt Airplane mode để giải phóng phiên kết nối với trạm BTS:
  ```bash
  adb shell cmd connectivity airplane-mode enable
  ```
* **Trễ bắt buộc 4.0 giây** để tổng đài nhà mạng hủy session IP cũ.
* Tắt Airplane mode:
  ```bash
  adb shell cmd connectivity airplane-mode disable
  ```
* **Vòng lặp quan sát IP mới (Adaptive IP Poller - Timeout 25s):**
  Truy vấn IP di động liên tục mỗi 1.0 giây cho đến khi:
  $$\text{IP mới} \neq \emptyset \quad \text{và} \quad \text{IP mới} \neq \text{IP cũ}$$

#### Phase 9: Khởi Động Sạch Ứng Dụng Shopee (Cold-Start Intent)
* Mở ứng dụng như một người dùng vừa tải từ CH Play về lần đầu:
  ```bash
  adb shell monkey -p com.shopee.vn -c android.intent.category.LAUNCHER 1
  ```
* **Xác thực tiến trình:**
  ```bash
  adb shell pidof com.shopee.vn
  ```
  PID xuất hiện chứng minh app đã mở lên màn hình thành công!

---

## V. SCRIPT THỰC THI BATCH TỐI ƯU HÓA ĐỘ TRỄ (SINGLE-ROUNDTRIP EXECUTION)

Toàn bộ các bước từ Phase 1 đến Phase 8 được xâu chuỗi thành một lệnh duy nhất để loại bỏ hoàn toàn độ trễ khởi tạo tiến trình Windows:

```bash
adb -s <SERIAL> shell "
  am force-stop com.shopee.vn;
  pm clear com.shopee.vn;
  rm -rf /sdcard/Android/data/com.shopee.vn /sdcard/.shopee /sdcard/Shopee /sdcard/.system_id /sdcard/Android/.system_setting /sdcard/.appsflyer /sdcard/DCIM/.shopee;
  settings put secure android_id $(od -vAn -N8 -tx1 /dev/urandom | tr -d ' \n');
  pm clear com.google.android.gms;
  pm clear com.google.android.gsf;
  setprop persist.sys.timezone Asia/Ho_Chi_Minh;
  service call clipboard 1;
  cmd connectivity airplane-mode enable;
  sleep 4;
  cmd connectivity airplane-mode disable;
  monkey -p com.shopee.vn -c android.intent.category.LAUNCHER 1
"
```

---

## VI. BẢNG TIÊU CHUẨN XÁC THỰC CHẤT LƯỢNG (SC-11 / SC-12 QUALITY GATES)

| Hạng Mục | Tiêu Chí Đạt (PASS) | Tiêu Chí Trượt (FAIL) | Hành Động Xử Lý Khi Trượt |
|---|---|---|---|
| **Wipe Storage** | Thư mục `/sdcard/.shopee` không còn tồn tại | Vẫn còn file trong `/sdcard/.shopee` | Chạy lệnh xóa ép buộc và báo lỗi đường dẫn |
| **SSAID Mutation** | Giá trị `settings get` khớp 100% mã mới | Giá trị không đổi | Báo lỗi quyền `WRITE_SECURE_SETTINGS` |
| **IP Rotation** | IP công khai mới khác hoàn toàn IP cũ | IP mới trùng IP cũ hoặc mất mạng quá 25s | Gạt lại Airplane lần 2 với trễ 6.0 giây |
| **App Cold Start** | `pidof com.shopee.vn` trả về PID số nguyên | Trả về rỗng (app không mở được) | Dùng lệnh `am start -n com.shopee.vn/...HomeActivity_` |
| **GPS Verification** | Múi giờ trả về `Asia/Ho_Chi_Minh` | Vẫn là `Asia/Seoul` | Ép lại múi giờ bằng lệnh `setprop` |

---

## VII. HƯỚNG DẪN TÍCH HỢP VÀO SOURCE CODE C# .NET 8 WPF

1. **`ShopeeBypassPipeline.cs`:** Nạp cấu hình mẫu `SM-N935K` vào hàm `ExecuteBypassAsync`.
2. **`ShopeeSidebar.xaml`:** Đặt nút bấm chính diện màu xanh ngọc:
   * **Content:** `⚡ 1-CLICK TẠO MÁY MỚI (NOTE FE)`
   * **ToolTip:** `Lột xác toàn bộ danh tính, nạp GPS Việt Nam, xoay IP 4G và mở Shopee sạch 100%`
3. **Shortcut Keybinding:** Gán phím tắt `F8` hoặc `Ctrl + Shift + N` trong `DeviceControlWindow.xaml.cs` để người dùng có thể làm mới máy ngay lập tức khi đang xem màn hình mirroring scrcpy.

