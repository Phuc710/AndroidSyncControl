# Workflow 05: Tách Thư Viện `.so` & Dựng Unidbg Native Signer Harness

## 1. Mục Tiêu
Khi app dùng thư viện C/C++ (`.so`) để ký request (`HMAC`, `AES`, `x-sap-*`, `X-*-Auth`, `signature`), dựng harness **Unidbg** chạy trực tiếp file `.so` đó trên PC/Server để tự động sinh chữ ký thật mà không cần điện thoại.

---

## 2. Quy Trình Truy Vết & Đóng Gói

### Bước 1: Tìm OkHttp `Interceptor` & Hàm `native` trong Smali
1. Tìm tên header chữ ký (bắt được ở Workflow 03) trong thư mục smali đã decompile.
2. Đọc class `Interceptor` thêm header đó để lấy:
   - **Thứ tự ghép chuỗi canonical** (ví dụ: `{nonce}\n{METHOD}\n{encodedPath}\n{body_hash}\n{encodedQuery.toLowerCase()}`).
   - **Hàm hash body** (MD5 / SHA-256 / custom `MessageDigest`).
   - **Lời gọi `native` JNI** (ví dụ `com.example.Signer.sign(int mode, byte[] data, byte[] key)`).

### Bước 2: Tách file `.so` từ Split APK
```python
import zipfile, os
os.makedirs("native_bins", exist_ok=True)
with zipfile.ZipFile("splits_orig/split_config.armeabi_v7a.apk") as z:
    open("native_bins/libtarget.so", "wb").write(z.read("lib/armeabi-v7a/libtarget.so"))
```

### Bước 3: Viết Unidbg Harness & Xử Lý Stub JNI
- Tạo class test trong `tools/unidbg/unidbg-android/src/test/java/...`:
  - Chọn `AndroidEmulatorBuilder.for32Bit()` (cho `armeabi-v7a`) hoặc `for64Bit()` (cho `arm64-v8a`).
  - `memory.setLibraryResolver(new AndroidResolver(23));`
  - `DalvikModule dm = vm.loadLibrary(new File(soPath), true); dm.callJNI_OnLoad(emulator);`
  - Nếu `.so` gọi lại các hàm Java (`Context.getPackageName()`, `Signature`, `Build.MODEL`) qua JNI, override các hàm `callObjectMethodV` / `getObjectField` trong `AbstractJni` (trả về thông số thật của app).

### Bước 4: Biên Dịch & Chạy Test Thật Trên Windows (PowerShell)
```powershell
$jdk = (Get-ChildItem "C:\Program Files\Java" -Directory | Sort-Object Name -Descending | Select-Object -First 1).FullName
$env:JAVA_HOME = $jdk
cd tools\unidbg
.\mvnw.cmd -pl unidbg-android -am install -DskipTests "-Dgpg.skip=true" "-Dmaven.javadoc.skip=true"
.\mvnw.cmd -pl unidbg-android "-Dexec.mainClass=com.shopee.AegisSignerTest" "-Dexec.classpathScope=test" "-Dmaven.test.skip=false" "-Dexec.args=..\..\native_bins\libtarget.so" test-compile exec:java
```
**Verification Gate:** Maven trả về `BUILD SUCCESS`, in ra chuỗi chữ ký hợp lệ không `null`, và (nếu có HTTP client test) server trả về HTTP 200 thay vì lỗi 401/403 sai chữ ký.

