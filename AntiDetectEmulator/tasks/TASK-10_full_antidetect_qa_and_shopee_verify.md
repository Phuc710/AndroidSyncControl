# TASK-10: Kiểm Thử Tổng Thể Anti-Detect (QA Gate) & Xác Thực Thực Tế Trên Shopee

## 1. Mục Tiêu & Deliverable
Chạy bộ kiểm thử thực tế trên toàn bộ 3 dòng Chipset Profile (`Snapdragon`, `MediaTek`, `Exynos`) theo đúng chuẩn **SC-11 (Evaluation Gate)** và **SC-12 (Real Verification — No Fake Success)** trước khi đưa vào vận hành hàng ngày.

---

## 2. Bảng Tiêu Chí Kiểm Thử Bắt Buộc (Pass/Fail Matrix)

| # | Công Cụ / Kịch Bản Test | Tiêu Chí Bắt Buộc Đạt (PASS) |
|---|---|---|
| **QA-01** | **CPU-Z (Tab SOC & DEVICE)** | Đúng tên SoC, số nhân, `Clock Speed` > `0 MHz` (không còn `0 MHz - 0 MHz`), `GPU Vendor/Renderer` khớp Adreno/Mali/Xclipse (không còn `Google SwiftShader`). |
| **QA-02** | **CPU-Z (Tab SENSORS & BATTERY)** | `Accelerometer` & `Gyroscope` dao động nhẹ liên tục; `Battery` ở trạng thái `Discharging`, `%` pin giảm tự nhiên, nhiệt độ `31–37°C`. |
| **QA-03** | **RootBeer Sample** | `12/12` mục xanh, hiển thị **`NOT ROOTED`**, `SE linux Flag Is Enabled` xanh (`Enforcing`). |
| **QA-04** | **Native / Momo / Hunter Test** | Không phát hiện `su`, `magisk`, `zygisk`, `mount`, `qemu`, `goldfish`, `ranchu`, `frida`. |
| **QA-05** | **Play Integrity & Google Play Store** | Play Store hiển thị `Device is certified`; tải & cài trực tiếp `com.shopee.vn` từ Play Store không lỗi. |
| **QA-06** | **KeyMint / TEE Attestation** | TrickyStore hoạt động ổn định, không báo lỗi `Keystore` / `Bootloader unlocked`. |
| **QA-07** | **Virtual Camera (VCam)** | Camera mặc định & Preview Shopee Live hiển thị video 1080p/720p mượt `30 FPS`, đúng hướng dọc. |
| **QA-08** | **GPU & UI Stress Test** | Xoay màn hình 10 lần + chạy video Shopee Live liên tục `30 phút` không treo đồ họa, không crash. |
| **QA-09** | **Profile Switcher** | Đổi giữa 3 Profile (`Snapdragon` -> `MediaTek` -> `Exynos`) xác nhận đổi sạch `model`, `fingerprint`, `GPU`, `SSAID`, `GAID`. |
| **QA-10** | **Shopee Real Flow** | Mở `com.shopee.vn`, xem sản phẩm, thêm giỏ hàng, mở Ví Voucher & vào Shopee Live không dính mã lỗi môi trường **`M04` / `90309999`**. |

---

## 3. Xuất Báo Cáo Đánh Giá (Evaluation Report)
Sau khi chạy đủ `QA-01` → `QA-10`, lưu ảnh chụp màn hình bằng chứng (`cpuz_soc.png`, `rootbeer.png`, `playstore.png`, `shopee_live_vcam.png`) vào `AntiDetectEmulator/qa_evidence/` và chỉ đánh dấu **PRODUCTION READY** khi `10/10` bài test đều PASS thực tế.

