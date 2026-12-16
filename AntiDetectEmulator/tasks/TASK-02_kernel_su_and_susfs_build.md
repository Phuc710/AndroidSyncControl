# TASK-02: Tích Hợp KernelSU / ReSukiSU + SUSFS (Giữ SELinux Enforcing)

## 1. Mục Tiêu & Deliverable
Thay kernel mặc định của AVD bằng **GKI Kernel đã tích hợp KernelSU/ReSukiSU + patch SUSFS** để ẩn hoàn toàn dấu vết root, mount point và file hệ thống ngay ở tầng VFS kernel mà vẫn giữ **SELinux `Enforcing`**.

---

## 2. Repositories Cần Clone
```powershell
mkdir AntiDetectEmulator\repos
cd AntiDetectEmulator\repos

# 1. Bộ workflow/source build GKI KernelSU + SUSFS
git clone --depth 1 https://github.com/WildKernels/GKI_KernelSU_SUSFS.git

# 2. Module userspace ksu_susfs điều khiển nhân SUSFS
git clone --depth 1 https://github.com/sidex15/susfs4ksu-module.git

# 3. Giao diện quản lý & cấu hình quy tắc ẩn SUSFS
git clone --depth 1 https://github.com/ahmed-alnassif/ReSuSFS.git
```

---

## 3. Các Bước Thực Hiện Chi Tiết

### Bước 1: Xác định phiên bản GKI Kernel của AVD
```powershell
adb -s emulator-5554 shell uname -a
# Ví dụ: Linux localhost 6.1.75-android14-11-g... x86_64
```
- Ghi nhận đúng nhánh kernel (`android14-6.1` hoặc `android13-5.15`) và kiến trúc (`x86_64`).

### Bước 2: Build hoặc tải Kernel `bzImage` đã patch KernelSU + SUSFS
- **Tùy chọn A (Nhanh):** Lấy release GKI `x86_64` khớp nhánh `android14-6.1` có sẵn KernelSU + SUSFS từ `WildKernels/GKI_KernelSU_SUSFS` hoặc build bằng GitHub Actions của repo đó.
- **Tùy chọn B (Tự build trên WSL2 Ubuntu):**
  1. Clone AOSP `common-android14-6.1` (`repo init` / `git clone`).
  2. Apply patch `ReSukiSU` / `KernelSU` + `susfs4ksu` vào cây kernel.
  3. Bật config: `CONFIG_KSU=y`, `CONFIG_KSU_SUSFS=y`, `CONFIG_KSU_SUSFS_SUS_PATH=y`, `CONFIG_KSU_SUSFS_SUS_MOUNT=y`, `CONFIG_KSU_SUSFS_SPOOF_UNAME=y`, `CONFIG_KSU_SUSFS_HIDE_KSU_SUSFS_SYMBOLS=y`.
  4. Compile ra `arch/x86/boot/bzImage`.

### Bước 3: Boot AVD với Kernel custom
```powershell
& "C:\Android\Sdk\emulator\emulator.exe" -avd AntiDetect_Base_A14 -kernel "C:\Users\KAI\Desktop\ROOT_Shopee\AntiDetectEmulator\kernels\bzImage_ksu_susfs" -gpu host -no-snapshot-load
```

### Bước 4: Cài KernelSU Manager + `susfs4ksu-module`
```powershell
adb -s emulator-5554 install KernelSU_Manager.apk
adb -s emulator-5554 push susfs4ksu-module.zip /sdcard/Download/
# Mở KernelSU Manager -> Modules -> Install from storage -> chọn susfs4ksu-module.zip -> Reboot
```

---

## 4. Verification Gate (Tiêu Chí Hoàn Thành)
- [ ] `adb shell su -c "id"` trả về `uid=0(root)` khi được cấp quyền trong KernelSU Manager.
- [ ] `adb shell getenforce` trả về **`Enforcing`** (bắt buộc không để `Permissive`).
- [ ] `adb shell su -c "ksu_susfs show version"` hiển thị đúng phiên bản SUSFS đang hoạt động trong kernel.
- [ ] Lưu snapshot `ksu_susfs_ready`.

