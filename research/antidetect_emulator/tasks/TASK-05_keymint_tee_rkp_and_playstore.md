# TASK-05: Tương Thích KeyMint / TEE / RKP, Pass RootBeer & Google Play Store

## 1. Mục Tiêu & Deliverable
Đạt trạng thái thiết bị sạch hoàn toàn:
- **RootBeer Sample:** `NOT ROOTED` (xanh toàn bộ 12/12 mục, kể cả `SE linux Flag Is Enabled`).
- **KeyMint / TEE Attestation:** Tương thích chuẩn qua **TrickyStore** + Keybox hợp lệ.
- **Google Play Store:** Chứng nhận thiết bị (`Device is certified`), tìm kiếm, tải và cập nhật ứng dụng (như Shopee) mượt mà không báo "Thiết bị không tương thích".

---

## 2. Stack Module Cần Chuẩn Bị (Cài Qua KernelSU)
1. **Zygisk Next** — cung cấp Zygisk runtime độc lập cho KernelSU mà không cần Magisk.
2. **TrickyStore** — chặn và xử lý lớp **KeyMint / Keystore2 / TEE Attestation** bằng chứng chỉ phần cứng (`keybox.xml`).
3. **PlayIntegrityFix (PIF) / PlayIntegrityFork** — đồng bộ `pif.json` với fingerprint hợp lệ để vượt Play Integrity (`BASIC` / `DEVICE`).
4. **HideMyApplist (HMA) qua LSPosed** *(nếu cài thêm LSPosed)* — chặn app quét danh sách các app root/tool đã cài.

---

## 3. Các Bước Cấu Hình Chi Tiết

### Bước 1: Cài đặt theo đúng thứ tự
1. Flash `ZygiskNext.zip` trong KernelSU Manager -> Reboot.
2. Flash `TrickyStore.zip` + `PlayIntegrityFix.zip` -> Reboot.
3. Trong KernelSU Manager -> **Bật `Umount modules by default`** cho toàn bộ các app không cần root (Google Play Services `com.google.android.gms`, Play Store `com.android.vending`, Shopee `com.shopee.vn`, RootBeer).

### Bước 2: Cấu hình KeyMint / TEE (`TrickyStore`)
- Đặt file keybox tại `/data/adb/tricky_store/keybox.xml`.
- Tạo danh sách target tại `/data/adb/tricky_store/target.txt`:
```text
com.google.android.gms
com.google.android.gms.unstable
com.android.vending
com.shopee.vn
com.scottyab.rootbeer.sample
```
*(Lưu ý kỹ thuật về RKP: Remote Key Provisioning xác thực trực tiếp với máy chủ Google; mức `STRONG_INTEGRITY` phụ thuộc keybox chưa bị Google revoke, còn mức `DEVICE_INTEGRITY` + KeyMint/TEE cục bộ chạy ổn định hoàn toàn với TrickyStore + PIF.)*

### Bước 3: Tối ưu Google Play Store
- Xóa cache `com.android.vending` và `com.google.android.gms` sau khi đổi Profile:
```powershell
adb -s emulator-5554 shell pm clear com.android.vending
adb -s emulator-5554 shell pm clear com.google.android.gms
```
- Mở lại Play Store -> Settings -> About -> Kiểm tra dòng **Play Protect certification: Device is certified**.

---

## 4. Verification Gate (Tiêu Chí Hoàn Thành)
- [ ] **RootBeer Sample:** 12/12 dấu tích xanh, hiển thị **`NOT ROOTED`**.
- [ ] **Key Attestation Demo / KeyMint check:** Không báo lỗi bootloader unlocked hay software-only key lỗi.
- [ ] **Google Play Store:** Đăng nhập, tìm và cài trực tiếp `com.shopee.vn` + cập nhật app thành công, không lỗi tương thích.

