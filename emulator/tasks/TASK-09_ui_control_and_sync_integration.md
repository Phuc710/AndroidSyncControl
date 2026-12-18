# TASK-09: Tích Hợp Điều Khiển UI, Xoay Màn Hình, Cảm Ứng, Proxy & `AndroidSyncControl`

## 1. Mục Tiêu & Deliverable
Tích hợp toàn bộ vòng đời điều khiển Emulator (khởi chạy/tắt không để zombie process, nhúng màn hình mượt, xoay màn hình, cảm ứng, quản lý Proxy riêng từng Profile) vào ứng dụng Desktop C# WPF `AndroidSyncControl` hiện có.

---

## 2. Các Hạng Mục Tích Hợp Kỹ Thuật

### A. Quản Lý Vòng Đời Process AVD & Toolchain Tập Trung (KR-01 / KR-02)
- Khởi chạy `emulator.exe` qua `ProcessStartInfo` với tham số động theo Profile (`-avd`, `-port`, `-gpu`, `-camera-back`, `-http-proxy`).
- Đăng ký Job Object / Process Reaper để khi đóng ứng dụng WPF, toàn bộ tiến trình `qemu-system-x86_64.exe` và `scrcpy.exe` liên đới được tắt sạch sẽ, không rò rỉ RAM/GPU.

### B. Nhúng Màn Hình, Xoay Màn Hình & Cảm Ứng Mượt
- Khởi chạy AVD với cờ `-no-window` (headless) và nhúng hình ảnh trực tiếp qua **`scrcpy.exe` (Win32 `SetParent` HWND)** trong `ScrcpyHwndHost.cs` của `AndroidSyncControl` — giúp đồng bộ hoàn toàn trải nghiệm điều khiển giữa điện thoại thật và Emulator.
- Hỗ trợ nút xoay màn hình (`adb shell settings put system accelerometer_rotation 0; settings put system user_rotation 0|1`), tự động resize HWND khi đổi hướng dọc/ngang, không treo đồ họa.

### C. Quản Lý Proxy Riêng Biệt Theo Từng Profile
- Hỗ trợ SOCKS5 / HTTP Proxy có xác thực (`user:pass@ip:port`) ở tầng mạng (qua `-http-proxy` hoặc app TUN/SocksDroid/Clash bên trong Android để không lộ cờ `http_proxy` trong `Settings.Global`!).
- Verify IP đầu ra thực tế khớp IP Proxy trước khi mở Shopee (SC-12.10: Real Verification).

---

## 3. Verification Gate (Tiêu Chí Hoàn Thành)
- [ ] Từ `AndroidSyncControl`, bấm **Start Profile** -> Emulator tự boot headless, tự kết nối ADB `emulator-5554`, tự nhúng màn hình scrcpy mượt `60 FPS`.
- [ ] Click chuột, kéo thả, nhập bàn phím tiếng Việt, xoay màn hình dọc/ngang hoạt động chuẩn xác.
- [ ] Đóng `AndroidSyncControl` -> kiểm tra Task Manager xác nhận `0` tiến trình `qemu-system-x86_64.exe` hay `scrcpy.exe` còn sót.

