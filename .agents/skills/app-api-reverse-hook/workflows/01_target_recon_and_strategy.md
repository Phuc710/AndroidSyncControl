# Workflow 01: Khảo Sát App Đích & Chọn Chiến Lược (Target Recon & Strategy)

## 1. Mục Tiêu
Thu thập đầy đủ thông tin thật về thiết bị Android và cấu trúc ứng dụng đích (`<PACKAGE_NAME>`) trước khi chọn công cụ hook hay giải mã (SC-12.1: No First-Solution Bias).

---

## 2. Các Bước Khảo Sát Bắt Buộc

### Bước 1: Kiểm tra thiết bị, ABI, Android API & quyền Root
```powershell
.\tools\android\adb\adb.exe devices -l
.\tools\android\adb\adb.exe -s <SERIAL> shell "getprop ro.product.model; getprop ro.product.cpu.abi; getprop ro.build.version.release; getprop ro.build.version.sdk; which su"
```
- Ghi nhận:
  - `ABI`: `armeabi-v7a` (32-bit) hay `arm64-v8a` (64-bit) — quyết định bản `frida-server` / `libfrida-gadget.so` và chế độ `for32Bit()`/`for64Bit()` trong Unidbg.
  - `Root`: `which su` trả về đường dẫn -> **Rooted**; rỗng -> **Non-Root**.

### Bước 2: Lấy toàn bộ đường dẫn Split APKs của ứng dụng đích
```powershell
.\tools\android\adb\adb.exe -s <SERIAL> shell pm path <PACKAGE_NAME>
```
- Nếu có nhiều dòng (`base.apk`, `split_config.armeabi_v7a.apk`, `split_config.xhdpi.apk`, `split_dfplugin*.apk`): app dùng **Android App Bundle (Split APKs)**.
- Kéo toàn bộ về thư mục `splits_orig/` để backup nguyên bản trước mọi thao tác.

### Bước 3: Nhận diện Framework & Thư viện Mạng bên trong APK
Kiểm tra nhanh bằng Python trên `base.apk` và `split_config.<abi>.apk`:
```python
import zipfile
for apk in ["splits_orig/base.apk", "splits_orig/split_config.arm64_v8a.apk"]:
    try:
        z = zipfile.ZipFile(apk)
        libs = [n for n in z.namelist() if n.endswith(".so")]
        assets = [n for n in z.namelist() if n.startswith("assets/") and any(k in n.lower() for k in ("bundle", "flutter", "plugin", "manifest"))]
        print(apk, "LIBS=", libs[:30], "ASSETS=", assets[:20])
    except FileNotFoundError:
        pass
```

---

## 3. Ma Trận Định Tuyến Chiến Lược (Decision Matrix)

| Tình Huống Thực Tế | Chiến Lược Thực Thi |
|---|---|
| **Máy đã Root (`su`)** | Chạy `frida-server` (Workflow 02 Nhánh A) + Hook Native SSL (Workflow 03). Không cần sửa APK, giữ nguyên chữ ký & session login. |
| **Máy Non-Root + Cần giữ acc đang login** | **KHÔNG** cài đè APK. Chạy Workflow 04 (bóc `classes.dex` Retrofit + kéo `split_dfplugin*.apk` + tải RN bundles) + Workflow 05 (Unidbg). |
| **Máy Non-Root + Được phép cài bản vá** | Backup `splits_orig/`, vá `base.apk` nhúng Frida Gadget & ký lại toàn bộ splits (Workflow 02 Nhánh B) -> Hook `SSL_write`/`SSL_read` (Workflow 03). |
| **App dùng Flutter (`libflutter.so`)** | Chuyển target hook từ `libssl.so` sang `libflutter.so` (tìm hàm verify TLS hoặc `SSL_write`/`SSL_read` nội bộ của BoringSSL trong `libflutter.so`). |
| **App dùng React Native (`libhermes.so`)** | Kết hợp Workflow 03 (bắt traffic) + Workflow 04 (tải `.plugin.7z`/`.bundle` từ CDN về giải nén bằng `py7zr` để lấy cả các API chưa bấm tới trên UI). |

