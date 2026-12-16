# Workflow 02: Gắn Frida Đa Chế Độ (Root Server & Non-Root Split APK Gadget)

## 1. Mục Tiêu
Đưa Frida vào tiến trình ứng dụng đích một cách ổn định, không crash lúc khởi động.

---

## 2. Nhánh A — Thiết Bị Đã Root (`frida-server`)

1. Tải đúng `frida-server-<ver>-android-<arm|arm64>` khớp phiên bản `frida --version` trên PC.
2. Đẩy lên máy và cấp quyền thực thi:
```powershell
.\tools\android\adb\adb.exe -s <SERIAL> push frida-server /data/local/tmp/frida-server
.\tools\android\adb\adb.exe -s <SERIAL> shell "su -c 'chmod 755 /data/local/tmp/frida-server'"
.\tools\android\adb\adb.exe -s <SERIAL> shell "su -c '/data/local/tmp/frida-server -D &'"
```
3. Kiểm tra kết nối: `frida-ps -U`.

---

## 3. Nhánh B — Thiết Bị Chưa Root (Frida Gadget + Split APKs)

### Bước 1: Kéo và backup toàn bộ Split APKs gốc
- Kéo tất cả file từ `pm path <PACKAGE_NAME>` vào `splits_orig/` để luôn có thể khôi phục khi app kiểm tra chữ ký Play (ví dụ lỗi anti-tamper khi login/OTP).

### Bước 2: Decompile `base.apk` & tìm Entry Point
```powershell
java -jar tools\apk_tools\apktool.jar d -f splits_orig\base.apk -o decoded_base
```
- Mở `decoded_base/AndroidManifest.xml`, đọc thuộc tính `android:name` trong thẻ `<application>` (ví dụ `com.example.MyApplication`).
- Tìm file `.smali` tương ứng trong `decoded_base/smali*/...`.

### Bước 3: Chèn `loadFrida` vào `attachBaseContext(Context)` hoặc `<clinit>`
- Thêm method static `loadFrida()` gọi `System.loadLibrary("frida-gadget")` (bọc trong `try/catch (Throwable)` để tránh crash nếu thiếu file) và gọi ở đầu `attachBaseContext(Landroid/content/Context;)V`.
- **Quan trọng:** Kiểm tra số lượng `.locals` trong method smali nếu có thêm thanh ghi; tăng `.locals` tương ứng để tránh `VerifyError` khi cài đặt.

### Bước 4: Đóng gói `libfrida-gadget.so` & Config
- Đặt `libfrida-gadget.so` (đúng ABI `armeabi-v7a` hoặc `arm64-v8a`) vào `decoded_base/lib/<abi>/libfrida-gadget.so`.
- Đặt file `decoded_base/lib/<abi>/libfrida-gadget.config.so` cùng thư mục với nội dung JSON:
```json
{
  "interaction": {
    "type": "listen",
    "address": "127.0.0.1",
    "port": 27042,
    "on_port_conflict": "fail",
    "on_load": "wait"
  }
}
```
*(Lưu ý: dùng `"on_load": "wait"` nếu muốn hook ngay từ lúc app mới khởi động; hoặc `"resume"` nếu muốn app chạy tự do rồi attach sau.)*

### Bước 5: Build & Ký Đồng Bộ Toàn Bộ Split APKs
```powershell
java -jar tools\apk_tools\apktool.jar b decoded_base -o base_patched.apk
java -jar tools\gadget_patch\uber-apk-signer-1.3.0.jar --apks base_patched.apk splits_orig\split_config.armeabi_v7a.apk splits_orig\split_config.xhdpi.apk --out signed_out --overwrite
```
- **Bắt buộc:** Mọi file `split_*.apk` phải được ký lại cùng một keystore với `base_patched.apk`, nếu không Android sẽ báo `INSTALL_FAILED_INVALID_APK` / `Signatures do not match`.

### Bước 6: Cài đặt & Forward Port
```powershell
.\tools\android\adb\adb.exe -s <SERIAL> uninstall <PACKAGE_NAME>
.\tools\android\adb\adb.exe -s <SERIAL> install-multiple -r signed_out\base_patched-aligned-debugSigned.apk signed_out\split_config.armeabi_v7a-aligned-debugSigned.apk signed_out\split_config.xhdpi-aligned-debugSigned.apk
.\tools\android\adb\adb.exe -s <SERIAL> forward tcp:27042 tcp:27042
.\tools\android\adb\adb.exe -s <SERIAL> shell monkey -p <PACKAGE_NAME> -c android.intent.category.LAUNCHER 1
```
**Verification Gate:** `install-multiple` trả về `Success` và `frida -H 127.0.0.1:27042 -n Gadget` kết nối thành công.

