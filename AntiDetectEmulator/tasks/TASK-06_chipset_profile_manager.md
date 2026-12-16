# TASK-06: Xây Dựng Hệ Thống Quản Lý Profile 3 Dòng Chipset (Profile Manager)

## 1. Mục Tiêu & Deliverable
Xây dựng **Profile Manager** (Python/C#) cho phép 1-click tạo, chuyển đổi và làm mới thiết bị ảo giữa 3 hệ chipset:
- **Qualcomm Snapdragon** (`profiles/snapdragon_sm8550.json`)
- **MediaTek Helio / Dimensity** (`profiles/mediatek_dimensity9200.json`)
- **Samsung Exynos** (`profiles/exynos_2400.json`)

Mỗi lần chuyển Profile là một thiết bị "mới tinh" cả về phần cứng, fingerprint, SSAID, GAID, MAC, và snapshot dữ liệu.

---

## 2. Cấu Trúc Profile & Trường Thông Số Bắt Buộc
Mỗi Profile nằm trong `AntiDetectEmulator/profiles/<profile_id>.json` gồm:
- `brand`, `manufacturer`, `model`, `device`, `board`, `hardware`, `build_fingerprint`
- `cpu` (`cores`, `clusters` với `min_khz`/`max_khz`, `governor`)
- `gpu` (`gl_vendor`, `gl_renderer`, `gl_version`)
- `camera` (`back_resolution`, `front_resolution`, `fps`)
- `sensor_noise` (`accel_base`, `accel_jitter`, `gyro_jitter`)
- `identity` (tự sinh mới bằng CSPRNG khi bấm **New Identity**): `ssaid` (16 hex), `serial`, `wifi_mac`, `bt_mac`, `gaid` (UUIDv4).

---

## 3. Quy Trình Apply Profile 1-Click
Khi người dùng bấm **Apply Profile**:
1. **Restore Snapshot sạch** (`adb emu avd snapshot load ksu_susfs_ready`) hoặc tạo snapshot riêng cho từng Profile (`snap_<profile_id>`).
2. **Đẩy file JSON Profile** vào `/data/adb/antidetect/current_profile.json`.
3. **Đồng bộ System Properties bằng `resetprop` (qua KernelSU):**
   - `ro.product.brand`, `ro.product.model`, `ro.product.device`, `ro.product.manufacturer`, `ro.build.fingerprint`, `ro.hardware`, `ro.board.platform`, `ro.soc.manufacturer`, `ro.soc.model`.
4. **Cập nhật SUSFS & `cpufreq`:**
   - Cập nhật `uname` tương ứng chipset qua `ksu_susfs set_uname`.
   - Ghi lại các file `cpuinfo_min_freq` / `cpuinfo_max_freq` theo `clusters` của Profile.
5. **Xoay định danh phiên:**
   - Đổi `settings put secure android_id <new_16hex>`.
   - Reset GAID (`pm clear com.google.android.gms`) & xóa sạch dấu vết app cũ (`pm clear com.shopee.vn`, `/sdcard/.shopee`, `.turing.dat`).
6. **Soft-reboot hoặc khởi chạy lại app** để mọi property & GPU hook nhận Profile mới.

---

## 4. Verification Gate (Tiêu Chí Hoàn Thành)
- [ ] Chuyển đổi qua lại giữa 3 Profile (`Snapdragon` -> `MediaTek` -> `Exynos`) thành công trong `< 20s`.
- [ ] `getprop ro.product.model`, `CPU-Z`, `settings get secure android_id` khớp `100%` với file JSON Profile vừa nạp.
- [ ] Hai Profile khác nhau có `SSAID`, `Serial`, `MAC`, `Fingerprint` hoàn toàn khác nhau.

