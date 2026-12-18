# 06 — Chi Tiết Quét File Hệ Thống (`faccessat`), `uname()` & Cơ Chế Native Lua VM (`libshpssdk.so`)

Nguồn dữ liệu thực nghiệm:
- [deep_probe.log](file:///c:/Users/KAI/Desktop/ROOT_Shopee/analysis/deep_probe.log) (`Props=165`, `Files=323`, `APIs=56`)
- [libshpssdk.so_strings.txt](file:///c:/Users/KAI/Desktop/ROOT_Shopee/analysis/native_bins/libshpssdk.so_strings.txt)

---

## 1. Danh Sách Quét Root / Magisk / KernelSU / Xposed / HMA / Frida Qua `faccessat`

Shopee kiểm tra trực tiếp sự tồn tại của file/thư mục bằng syscall `faccessat` (không qua Java `PackageManager`, nên qua mặt cả giới hạn query package trên Android 11+):

### A. Quét Ứng Dụng Root & Ẩn Root
- `/data/data/com.topjohnwu.magisk` & `/sdcard/Android/data/com.topjohnwu.magisk`
- `/data/data/io.github.huskydg.magisk` & `/sdcard/Android/data/io.github.huskydg.magisk`
- `/data/data/io.github.huskydg.magisk.lite` & `/sdcard/Android/data/io.github.huskydg.magisk.lite`
- `/data/data/me.weishu.kernelsu`
- `/data/data/com.rifsxd.ksunext` & `/sdcard/Android/data/com.rifsxd.ksunext`
- **`/sdcard/Android/data/com.tsng.hidemyapplist`** (phát hiện trực tiếp HideMyApplist qua thư mục `/sdcard/Android/data/`!)

### B. Quét Binary `su`, Frida & Xposed
- `su`: `/sbin/su`, `/system/bin/su`, `/system/xbin/su`, `/vendor/bin/su`, `/product/bin/su`, `/odm/bin/su`, `/apex/com.android.art/bin/su`, `/apex/com.android.runtime/bin/su`, `/data/local/su`, `/data/local/bin/su`, `/data/local/xbin/su`, `/magisk/.core/bin/su`, `/system/bin/.ext/su`, `/system/bin/failsafe/su`, `/system/sbin/su`, `/system/sd/xbin/su`, `/system/usr/we-need-root/su`, `/system_ext/bin/su`, `/vendor/xbin/su`
- Frida / Xposed: `/data/local/tmp/frida`, `/data/local/tmp/xposed`, `/data/data/de.robv.android.xposed.installer`, `/sdcard/Android/data/de.robv.android.xposed.installer`, `/data/user/0/com.shopee.vn/cache/sandxposed`, `/magisk/xposed/system/lib/libart.so`, `/system/lib/libxposed_art.so`, `/system/lib64/libxposed_art.so`, `/system/xposed.prop`, `/cache/recovery/xposed.zip`

---

## 2. Quét Giả Lập & Kernel Modules (`/sys/module/`, `/proc/`)
- **VirtualBox / Genymotion:** `/proc/irq/9/vboxguest`, `/sys/module/vboxguest/*`, `/sys/module/vboxsf/*`, `/sys/module/vboxvideo/*`
- **QEMU / VirtIO / Cloud Phone:** `/sys/module/virt_wifi`, `/sys/module/virtio_gpu`, `/sys/module/virtio_input`, `/sys/module/virtio_mmio`, `/sys/module/virtio_net`, `/sys/module/virtio_pci`, `/sys/module/virtio_pmem`, `/sys/module/virtio_rng`, `/sys/module/virtio_snd`, `/sys/module/vmw_vsock_virtio_transport_common`
- **Kernel & CPU:** `uname()` (`Linux 4.9.227-22722052 armv8l`), `/sys/devices/system/cpu`, `/sys/devices/system/cpu/cpufreq/`, `/proc/stat`, `/proc/self/maps`, `/sys/fs/selinux/context`
- **Network Interfaces (`/proc/sys/net/ipv4/neigh/`):** `ccmni0`, `eth0`, `p2p0`, `rmnet0`, `rmnet_data0`, `sit0`, `wlan0`, `wlan1`

---

## 3. Cơ Chế Ẩn Bên Trong `libshpssdk.so` (4.47 MB)
1. **Nhúng Lua VM (`20251225_cloud_config_default_default_1001`):** Tải và thực thi kịch bản Lua động từ server để thu thập tín hiệu mới mà không cần cập nhật APK.
2. **Netlink MAC (`getNetLinkMac` + `wlan0`):** Truy vấn địa chỉ MAC trực tiếp qua Netlink socket ở C++, vượt qua giới hạn `NetworkInterface.getHardwareAddress()` của Android 11.
3. **NDK Sensor Fingerprinting:** Gọi `ASensorManager_getInstance`, `ASensorManager_getSensorList`, `ASensor_getType`, `ASensor_getVendor` để lấy danh sách cảm biến phần cứng.
4. **Anti-Tamper Maps:** Đọc `/proc/self/maps` và `/sys/fs/selinux/context` để phát hiện thư viện lạ (`frida`, `xposed`, `lsposed`) inject vào RAM.

