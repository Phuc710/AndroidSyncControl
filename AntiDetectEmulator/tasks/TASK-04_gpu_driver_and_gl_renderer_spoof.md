# TASK-04: Tối Ưu GPU Driver, Fix Treo Đồ Họa & Spoof `GL_VENDOR` / `GL_RENDERER`

## 1. Mục Tiêu & Deliverable
1. Loại bỏ hoàn toàn hiện tượng treo đồ họa / đen màn hình / lag khi xoay màn hình bằng tăng tốc phần cứng **Host GPU (Vulkan/ANGLE)** thay cho `SwiftShader`.
2. Xóa hoàn toàn vết lộ `Google (Google Inc.)` / `Android Emulator OpenGL ES Translator (Google SwiftShader)` trong CPU-Z và các app chống gian lận, thay bằng cặp Vendor/Renderer khớp Profile chipset (`Qualcomm Adreno`, `ARM Mali`, `Samsung Xclipse`).

---

## 2. Xử Lý Driver GPU & Chống Treo Đồ Họa Trên Windows

### Bước 1: Chọn chế độ GPU tối ưu theo phần cứng PC
- **Card rời NVIDIA / AMD mới:** Dùng `-gpu host` (hoặc `-gpu angle_indirect` nếu gặp lỗi đen khung hình khi xoay màn hình / xem Shopee Live).
- **Card tích hợp Intel UHD/Iris:** Dùng `-gpu angle_indirect` + cập nhật driver Intel Graphics mới nhất.
- **Tuyệt đối tránh:** `-gpu swiftshader_indirect` (chạy bằng CPU gây lag, giật video và lộ `Google SwiftShader`).

### Bước 2: Cấu hình `advancedFeatures.ini` chống treo đồ họa & Vulkan ổn định
Tạo/sửa `%USERPROFILE%\.android\advancedFeatures.ini`:
```ini
Vulkan = on
GLDirectMem = on
HostComposition = on
VirtioGpuNext = on
```

---

## 3. Spoof GPU (`GL_VENDOR`, `GL_RENDERER`, `GL_VERSION`) Theo Profile Chipset

### Cơ chế kỹ thuật (Zygisk Native Hook trên `libGLESv2.so` / `libGLESv1_CM.so`)
CPU-Z, Shopee DRE và WebGL lấy thông tin GPU bằng hàm C `glGetString(GLenum name)` với:
- `0x1F00` (`GL_VENDOR`)
- `0x1F01` (`GL_RENDERER`)
- `0x1F02` (`GL_VERSION`)

Viết 1 Zygisk module nhẹ (C++ dùng `Dobby` hoặc `pltHook` của Zygisk API) đọc file `/data/adb/antidetect/current_profile.json` và trả chuỗi spoof:
- **Snapdragon:** `GL_VENDOR="Qualcomm"`, `GL_RENDERER="Adreno (TM) 740"`, `GL_VERSION="OpenGL ES 3.2 V@0676.33"`
- **MediaTek:** `GL_VENDOR="ARM"`, `GL_RENDERER="Mali-G715-Immortalis MC11"`, `GL_VERSION="OpenGL ES 3.2 v1.r44p0"`
- **Exynos:** `GL_VENDOR="Samsung Electronics Co., Ltd."`, `GL_RENDERER="ANGLE (Samsung Xclipse 940) on Vulkan 1.3"`

*(Lưu ý: Hook chỉ áp dụng cho danh sách app mục tiêu, không hook `surfaceflinger` hay `system_server` để tránh treo UI.)*

---

## 4. Verification Gate (Tiêu Chí Hoàn Thành)
- [ ] Mở **CPU-Z** -> tab **SOC**: `GPU Vendor` và `GPU Renderer` hiển thị đúng Adreno/Mali/Xclipse, không còn chữ `Google`, `Emulator`, `SwiftShader`.
- [ ] Xoay màn hình ngang/dọc 10 lần liên tiếp + mở video Shopee Live 10 phút không bị treo khung hình hay crash `SurfaceFlinger`.
- [ ] Cảm ứng đa điểm & vuốt mượt ở 60 FPS.

