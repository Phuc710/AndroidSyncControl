# RULE 07: BỘ KHUNG 4 TẦNG LỘT XÁC THIẾT BỊ & BYPASS SHOPEE RISK ENGINE (M02 / D02 / L01 / M04)

## 1. Mục Tiêu & Bản Đồ Phòng Ngự (Defense Matrix)
Hệ thống chống gian lận của Shopee (Shopee Mint / ThreatMetrix) quét đa tầng từ Kernel, Native NDK, Android Java Framework cho đến bộ nhớ ngoài và Subnet IP.
Mọi quy trình can thiệp hoặc tự động hóa bắt buộc phải tuân thủ nghiêm ngặt **Quy chuẩn 4 Tầng Bất Biến** sau đây:

---

## 2. Quy Chuẩn 4 Tầng Bất Biến (The 4-Tier Invariant)

### TẦNG 1: ROOT TÀNG HÌNH (STEALTH LAYER) — TRIỆT TIÊU LỖI M04
*Nguyên nhân M04:* Môi trường bị phát hiện dấu hiệu can thiệp (Root binaries `su`, Xposed Framework, Busybox, test-keys).

* **Root Engine Chuẩn:**
  * Bắt buộc sử dụng **KernelSU / APatch** (Hook trực tiếp ở Kernel level, không có user-space binary lộ diện) HOẶC **Magisk v27+ (bật Zygisk)**.
* **Cơ chế giấu Root (Hiding Mechanism):**
  * **[Shamiko](https://github.com/LSPosed/LSPosed.github.io/releases) (Zygisk):** Vận hành ở chế độ Whitelist/Blacklist triệt để, ẩn hoàn toàn Zygisk và root đối với target app `com.shopee.vn`.
  * **[HideMyApplist (HMA)](https://github.com/Dr-TSNG/Hide-My-Applist):** Cấu hình Template cô lập, chặn hoàn toàn quyền của Shopee trong việc truy vấn danh sách ứng dụng đã cài đặt (`getInstalledPackages`), ngăn phát hiện Magisk Manager, LSPosed Manager, Autoclicker.

---

### TẦNG 2: FAKE PHẦN CỨNG & DẤU VÂN TAY (MUTATION LAYER) — TRIỆT TIÊU LỖI L01 & M02
*Nguyên nhân L01 / M02:* Quá nhiều tài khoản/lượt áp mã gắn với cùng một chuỗi băm phần cứng (Hardware Fingerprint Hash).

* **Framework:** **LSPosed (Zygisk Release)**.
* **Module Cốt Lõi: [PrivacyKit](https://github.com/Xposed-Modules-Repo/com.sal.privacykit)**
  * Tuyệt đối không can thiệp toàn bộ máy làm lỗi Google Play Services; chỉ gắn Scope duy nhất vào package `com.shopee.vn`.
  * Danh mục bắt buộc Randomize theo chu kỳ:
    1. **SSAID (`Settings.Secure.ANDROID_ID`)**: Chuỗi 16 ký tự Hex chuẩn CSPRNG.
    2. **GAID (Google Advertising ID)**.
    3. **Hardware Telephony**: IMEI (15 số), IMSI, SIM Serial.
    4. **Build Metadata**: `Build.SERIAL`, `Build.MODEL`, `Build.MANUFACTURER`, `Build.FINGERPRINT`.
    5. **Network Artifacts**: Wi-Fi MAC Address, Bluetooth MAC.
  * Tự động kích hoạt qua ADB Broadcast:
    ```bash
    adb shell am broadcast -a com.sal.privacykit.RANDOMIZE
    ```

---

### TẦNG 3: TIÊU HỦY DẤU VẾT LƯU TRỮ ẨN (DEEP STORAGE WIPE) — TRIỆT TIÊU LỖI M02 / D02
*Nguyên nhân M02 / D02:* Token định danh thiết bị được Shopee SDK lưu trữ bền bỉ ngoài App Sandbox để phục hồi ID cũ sau khi `pm clear`.

* **Quy chuẩn 3 điểm tiêu hủy:**
  1. **Thư mục ẩn ngoại vi:**
     * Bắt buộc xóa triệt để: `/sdcard/.shopee/` và `/sdcard/Android/data/com.shopee.vn/`.
     * Phải có bước Verification Gate kiểm tra `ls -d /sdcard/.shopee` trả về rỗng trước khi tiếp tục.
  2. **Android AccountManager Eviction:**
     * Shopee lưu session token trong AccountManager của Android OS. Bắt buộc quét và thu hồi toàn bộ account token liên đới:
     ```bash
     adb shell am broadcast -a android.accounts.action.ACCOUNT_REMOVED --es account_type "com.shopee.vn"
     ```
  3. **Google Services Framework (GSF/GMS) Flush:**
     * Ép Google Play Services hủy bỏ phiên định danh GAID cũ:
     ```bash
     adb shell pm clear com.google.android.gms
     adb shell pm clear com.google.android.gsf
     ```

---

### TẦNG 4: XOAY IP DÂN DỤNG QUA TRẠM PHÁT SÓNG (CELLULAR BTS ROTATION) — CHỐNG CLUSTER IP
*Nguyên nhân:* Nhiều tài khoản phát sinh giao dịch từ cùng 1 Subnet / IP Public, hoặc sử dụng dải IP Datacenter (Proxy bẩn/VPN).

* **Quy chuẩn kết nối:**
  * Tuyệt đối không dùng chung mạng Wi-Fi cục bộ cho nhiều máy làm nhiệm vụ.
  * Ưu tiên 100% kết nối Cellular 4G (SIM Viettel, VinaPhone, MobiFone).
* **Quy trình xoay IP chuẩn (Cellular Toggle Cycle):**
  1. Bật Airplane Mode: `cmd connectivity airplane-mode enable`
  2. Thời gian giải phóng Socket TCP/IP: **Tối thiểu 3.5 giây** (để trạm BTS đóng session cũ).
  3. Tắt Airplane Mode: `cmd connectivity airplane-mode disable`
  4. Adaptive Polling (3.5s - 10s): Đo đạc và xác thực `New_IP != Old_IP` trước khi cho phép mở ứng dụng.

---

## 3. Invariant Rule Cho Toolchain Desktop
* Mọi hành động kích hoạt 4 tầng trên máy trạm Windows bắt buộc đi qua Service tập trung (`ShopeeBypassService`), tuyệt đối không thực thi các lệnh shell rời rạc mà bỏ qua các bước kiểm tra (Verification Gates).
