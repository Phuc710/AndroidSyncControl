# TASK-08: Tích Hợp Virtual Camera (VCam) Độ Phân Giải Cao & Cấu Hình Thông Số Camera

## 1. Mục Tiêu & Deliverable
Đưa trực tiếp nguồn video (`.mp4`, stream OBS, ảnh) vào camera sau/trước của Android Emulator với độ phân giải chuẩn (`720x1280` dọc hoặc `1080x1920`, `30 FPS`, không bị méo tỷ lệ, không đen màn hình) để phục vụ **Shopee Live VCam**, quét QR, và xác thực camera mà **không cần camera vật lý**.

---

## 2. Phương Án 1 (Khuyến Nghị — Không Cần Hook App): OBS Virtual Camera + AVD `-camera-back`

### Bước 1: Cấu hình OBS Studio trên Windows
1. Cài **OBS Studio** (có sẵn `OBS Virtual Camera`).
2. Vào `Settings -> Video`: đặt `Base (Canvas) Resolution` và `Output (Scaled) Resolution` theo đúng tỷ lệ dọc điện thoại (`720x1280` hoặc `1080x1920`), `Common FPS Values: 30`.
3. Thêm `Media Source` -> chọn file video `.mp4`, bật tích **Loop** -> bấm **Start Virtual Camera**.

### Bước 2: Gắn OBS Virtual Camera vào AVD
1. Liệt kê thiết bị webcam trên Windows mà Emulator nhìn thấy:
```powershell
& "C:\Android\Sdk\emulator\emulator.exe" -avd AntiDetect_Base_A14 -webcam-list
```
2. Khởi chạy AVD chỉ định đúng index của `OBS Virtual Camera` (ví dụ `webcam0`):
```powershell
& "C:\Android\Sdk\emulator\emulator.exe" -avd AntiDetect_Base_A14 -gpu host -camera-back webcam0 -camera-front webcam0
```
3. Kiểm tra lại thông số camera trong Android (`Camera2` characteristics): độ phân giải hỗ trợ, hướng xoay (`SENSOR_ORIENTATION` = `90` cho camera sau dọc).

---

## 3. Phương Án 2 (Bổ Trợ — Đổi Video Ngay Trong Android): LSPosed VCam Module
- Cài **LSPosed** (Zygisk) + module VCam (hook `android.hardware.Camera` & `android.hardware.camera2.CameraDevice` / `SurfaceTexture`).
- Đặt file `/sdcard/DCIM/Camera1/virtual.mp4` đúng độ phân giải & khung hình khớp `Camera2` preview size của Shopee Live (`720x1280`, H.264 baseline/main, 30 FPS).
- Ưu điểm: có thể thay đổi video động bằng `adb push` mà không cần mở OBS.

---

## 4. Verification Gate (Tiêu Chí Hoàn Thành)
- [ ] Mở app **Camera** mặc định trên Android hiển thị sắc nét luồng video từ OBS/file `.mp4`, đúng chiều dọc, không lật ngược hay đen màn hình.
- [ ] Mở màn hình **Preview Shopee Live** trên Emulator: luồng hình mượt `30 FPS`, âm thanh (nếu có) đồng bộ, không crash `MediaCodec`.
- [ ] Chuyển đổi giữa Camera Trước / Camera Sau hoạt động ổn định.

