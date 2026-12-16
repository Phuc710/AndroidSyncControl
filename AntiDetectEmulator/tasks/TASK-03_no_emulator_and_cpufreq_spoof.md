# TASK-03: Cài `NoEmulator` & Giả Lập `cpufreq` (Fix Lỗi `0 MHz` Trong CPU-Z)

## 1. Mục Tiêu & Deliverable
Xóa bỏ toàn bộ dấu vết giả lập (`goldfish`, `ranchu`, `qemu_pipe`, `sdk_gphone`) ở tầng kernel/VFS/property và giả lập cây `cpufreq` để CPU-Z hiển thị xung nhịp thật (ví dụ `300 MHz - 3360 MHz`) thay vì `0 MHz - 0 MHz`.

---

## 2. Repository Cần Clone
```powershell
cd AntiDetectEmulator\repos
git clone --depth 1 https://github.com/ymuuuu/NoEmulator.git
```

---

## 3. Các Bước Thực Hiện Chi Tiết

### Bước 1: Cài đặt module `ymuuuu/NoEmulator` qua KernelSU
1. Đóng gói hoặc tải file release `.zip` của `NoEmulator`.
2. Đẩy vào `/sdcard/Download/NoEmulator.zip` và flash trong KernelSU Manager -> Reboot.

### Bước 2: Cấu hình quy tắc ẩn SUSFS cho các file giả lập bị Shopee/RootBeer quét
Thêm danh sách path vào `/data/adb/susfs4ksu/sus_path.txt`:
```text
/dev/qemu_pipe
/dev/goldfish_pipe
/dev/goldfish_sync
/dev/socket/qemud
/sys/qemu_trace
/system/lib/libc_malloc_debug_qemu.so
/system/bin/qemu-props
/vendor/bin/qemu-props
/data/local/tmp/frida-server
```
Và cấu hình spoof `uname` qua `ksu_susfs set_uname`:
```sh
# Ví dụ khớp Snapdragon 8 Gen 2 (Samsung S23 Ultra)
ksu_susfs set_uname "5.15.123-android13-8-27654321-abS918BXXS6CXH7" "#1 SMP PREEMPT Thu Aug 15 10:22:11 KST 2024"
```

### Bước 3: Fix lỗi `Clock Speed: 0 MHz - 0 MHz` trong CPU-Z
- **Nguyên nhân:** AVD x86_64 không mount driver `cpufreq` thật nên `/sys/devices/system/cpu/cpu*/cpufreq/scaling_cur_freq`, `cpuinfo_min_freq`, `cpuinfo_max_freq` bị trống hoặc trả `0`.
- **Giải pháp chuẩn:**
  1. Tạo thư mục giả lập `/data/adb/modules/antidetect_cpu/cpufreq/cpu{0..7}/` chứa các file:
     - `cpuinfo_min_freq` (ví dụ `300000`)
     - `cpuinfo_max_freq` (ví dụ `3360000`)
     - `scaling_cur_freq` (cập nhật động mỗi 2-5s trong dải min..max theo Profile)
     - `scaling_governor` (`schedutil`)
  2. Bind-mount vào `/sys/devices/system/cpu/cpu*/cpufreq/` trong `post-fs-data.sh` và thêm vào danh sách `sus_mount` của SUSFS để ẩn vết bind-mount!
  3. Chỉnh `/proc/cpuinfo` (qua SUSFS / Zygisk hook `openat`) khớp đúng `Hardware`, `CPU part`, `CPU implementer` của chipset đang chọn.

---

## 4. Verification Gate (Tiêu Chí Hoàn Thành)
- [ ] Mở **CPU-Z** -> tab **SOC**:
  - Hiển thị đúng tên SoC, số nhân, `Clock Speed` hiển thị dải xung nhịp thật (không còn `0 MHz - 0 MHz`).
- [ ] Chạy check `ls /dev/qemu_pipe` từ tiến trình app thường (unprivileged) trả về `No such file or directory`.
- [ ] `uname -a` trong app không còn chữ `goldfish`, `ranchu`, `x86_64-emulator`.

