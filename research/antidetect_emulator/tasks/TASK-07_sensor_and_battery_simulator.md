# TASK-07: Daemon Mô Phỏng Cảm Biến Chuyển Động & Trạng Thái Pin Chân Thực

## 1. Mục Tiêu & Deliverable
Xây dựng dịch vụ nền nhẹ (Python/C#) gửi dữ liệu **cảm biến chuyển động** (`accelerometer`, `gyroscope`, `magnetic-field`) và **trạng thái pin** (`level`, `temperature`, `status`, `voltage`) tự nhiên vào AVD theo thời gian thực — triệt tiêu hoàn toàn dấu hiệu "máy đứng yên bất động 0.000, pin luôn 100% đang sạc" mà Anti-Fraud (Shopee DRE / MINT) dùng để phát hiện giả lập.

---

## 2. Thiết Kế Mô Hình Dữ Liệu Chân Thực

### A. Cảm Biến Chuyển Động (Human Hand Micro-Tremor)
- Điện thoại cầm trên tay người thật **không bao giờ đứng yên tuyệt đối** (`0, 9.81, 0`).
- Daemon chạy vòng lặp mỗi `200ms – 500ms` (có random jitter):
  - Tính nhiễu Gaussian / Brownian quanh vector trọng lực `accel_base` (ví dụ `[0.08, 9.78, 0.35]` ± `0.04 m/s²`).
  - Tính `gyroscope` dao động nhỏ (`± 0.008 rad/s`), tăng nhẹ khi phát hiện có thao tác chạm/vuốt màn hình.
  - Gửi vào AVD qua:
    ```powershell
    adb -s emulator-5554 emu sensor set acceleration <ax>:<ay>:<az>
    adb -s emulator-5554 emu sensor set gyroscope <gx>:<gy>:<gz>
    ```

### B. Trạng Thái Pin Tự Nhiên (Realistic Battery Curve)
- Khi khởi động Profile: chọn ngẫu nhiên mức pin ban đầu hợp lý (ví dụ `48% – 86%`), trạng thái **đang xả pin (`discharging`)**, AC **off** (`power ac off`).
- Mỗi `3 – 5 phút` giảm `1%` pin; nhiệt độ pin dao động tự nhiên `31.5°C – 36.8°C` (tăng nhẹ khi mở video/Live).
- Khi pin xuống `< 18%`: mô phỏng cắm sạc (`power ac on`, `power status charging`) đến `~85%` rồi rút sạc lại.
- Lệnh điều khiển qua AVD console:
  ```powershell
  adb -s emulator-5554 emu power ac off
  adb -s emulator-5554 emu power status discharging
  adb -s emulator-5554 emu power capacity 74
  ```

---

## 3. Verification Gate (Tiêu Chí Hoàn Thành)
- [ ] Mở **CPU-Z** -> tab **SENSORS**: các chỉ số `Accelerometer`, `Gyroscope` nhảy nhẹ liên tục tự nhiên (không đứng cứng ở 1 giá trị).
- [ ] Mở **CPU-Z** -> tab **BATTERY**: hiển thị `Status: Discharging`, `Level` không cố định 100%, `Temperature` trong khoảng `30°C – 38°C`.
- [ ] Daemon chạy ổn định liên tục `> 2 giờ` với CPU host `< 1%`, tự động reconnect nếu AVD restart.

