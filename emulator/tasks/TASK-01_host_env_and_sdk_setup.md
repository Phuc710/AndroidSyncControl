# TASK-01: Chuẩn Bị Môi Trường PC Windows Local, GPU Driver & Android AVD Core

## 1. Mục Tiêu & Deliverable
Thiết lập nền tảng chạy Android Emulator (`AVD x86_64` Google Play) mượt trên PC Windows local với tăng tốc phần cứng **WHPX/Hyper-V** và **Host GPU**, tạo sẵn 1 AVD nền sạch để cài KernelSU + SUSFS ở `TASK-02`.

---

## 2. Yêu Cầu Hệ Thống & Công Cụ Cần Cài
- **CPU:** Hỗ trợ ảo hóa phần cứng (Intel VT-x / AMD-V bật trong BIOS).
- **Windows Features:** Bật `Windows Hypervisor Platform (WHPX)` và `Virtual Machine Platform`.
- **GPU Driver:** Driver bản mới nhất từ NVIDIA / AMD / Intel hỗ trợ **Vulkan 1.2+** và **OpenGL 4.5+**.
- **Android SDK Command-Line Tools:** `platform-tools`, `emulator`, `system-images;android-34;google_apis_playstore;x86_64`.

---

## 3. Các Bước Thực Hiện Chi Tiết

### Bước 1: Kiểm tra CPU ảo hóa, RAM & GPU trên Windows
```powershell
systeminfo | Select-String -Pattern "Hyper-V|Virtualization|Total Physical Memory"
Get-CimInstance Win32_VideoController | Select-Object Name, DriverVersion, AdapterRAM
```

### Bước 2: Cài Android SDK & tải Google Play System Image (API 34)
```powershell
# Tạo thư mục SDK tập trung
$SDK = "C:\Android\Sdk"
New-Item -ItemType Directory -Force -Path $SDK

# Sau khi giải nén cmdline-tools vào $SDK\cmdline-tools\latest:
& "$SDK\cmdline-tools\latest\bin\sdkmanager.bat" --sdk_root=$SDK "platform-tools" "emulator" "system-images;android-34;google_apis_playstore;x86_64"
```

### Bước 3: Tạo AVD nền chuẩn (hỗ trợ Host GPU + Camera + Snapshot)
```powershell
& "$SDK\cmdline-tools\latest\bin\avdmanager.bat" create avd `
  -n "AntiDetect_Base_A14" `
  -k "system-images;android-34;google_apis_playstore;x86_64" `
  -d "pixel_7"
```

### Bước 4: Cấu hình `config.ini` của AVD chống treo đồ họa
Mở `%USERPROFILE%\.android\avd\AntiDetect_Base_A14.avd\config.ini`, chỉnh các thông số:
```ini
hw.gpu.enabled=yes
hw.gpu.mode=host
hw.ramSize=4096
hw.cpu.ncore=4
hw.sensors.orientation=yes
hw.sensors.proximity=yes
hw.accelerometer=yes
hw.gyroscope=yes
hw.camera.back=webcam0
hw.camera.front=webcam0
disk.dataPartition.size=12G
```

### Bước 5: Chạy thử lần đầu & kiểm tra boot sạch
```powershell
& "$SDK\emulator\emulator.exe" -avd AntiDetect_Base_A14 -gpu host -writable-system -no-snapshot-load
```

---

## 4. Verification Gate (Tiêu Chí Hoàn Thành)
- [ ] AVD boot lên màn hình Home Android 14 trong `< 60s`, không crash/treo đồ họa.
- [ ] `adb devices` nhận `emulator-5554 device`.
- [ ] Mở Google Play Store hiển thị giao diện đăng nhập bình thường.
- [ ] Lưu snapshot sạch tên `clean_base` (`adb emu avd snapshot save clean_base`).

