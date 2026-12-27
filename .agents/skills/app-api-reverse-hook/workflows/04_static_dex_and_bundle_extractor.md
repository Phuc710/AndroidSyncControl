# Workflow 04: Bóc Tĩnh `classes.dex` (Retrofit) & React Native / Dynamic Bundles

## 1. Mục Tiêu
Khai thác toàn bộ API ẩn (những màn hình chưa bấm tới, luồng host/admin, hoặc khi thiết bị Non-Root cần giữ nguyên app gốc không cài Frida Gadget).

---

## 2. Kỹ Thuật A — Giải Mã Binary `classes.dex` (Retrofit Annotations)
Không phụ thuộc decompiler nặng; đọc trực tiếp cấu trúc binary của `classes.dex` (sử dụng template [dex_retrofit_extractor_template.py](file:///c:/Users/KAI/Desktop/ROOT_Shopee/.agents/skills/app-api-reverse-hook/references/dex_retrofit_extractor_template.py)):
1. Parse `string_ids`, `type_ids`, `proto_ids`, `field_ids`, `method_ids`, `class_defs`.
2. Quét `annotations_directory_item` của các interface chứa annotation `Lretrofit2/http/*`:
   - `GET`, `POST`, `PUT`, `DELETE`, `PATCH`, `HTTP` -> lấy HTTP method và URL path template.
   - `Header`, `Headers`, `Path`, `Query`, `QueryMap`, `Body`, `Field`, `Part` -> lấy toàn bộ tên tham số.
3. **Truy vết `@Body`:**
   - Nếu `@Body` là POJO/Entity class -> đọc toàn bộ fields của class đó từ `field_ids`.
   - Nếu `@Body` là `okhttp3.RequestBody` (app tự build JSON bằng `JSONObject` / `Gson`) -> dùng `apktool d -f -r <apk>` (cờ `-r` bỏ qua decode resource để tránh lỗi framework `pkgId: 127`) và tìm các class caller để trích danh sách key `const-string` đi cùng `JSONObject.put` / `JsonObject.addProperty`.

---

## 3. Kỹ Thuật B — Kéo Dynamic Feature Split APKs Từ Máy
Nhiều app chia các phân hệ lớn (Livestream, Chat, Payment) thành Dynamic Feature APKs:
```powershell
# Liệt kê toàn bộ splits đang cài
.\tools\android\adb\adb.exe -s <SERIAL> shell pm path <PACKAGE_NAME>

# Kéo split cần phân tích (không cần root!)
.\tools\android\adb\adb.exe -s <SERIAL> pull "/data/app/.../split_dfpluginshopee7.apk" "splits_orig\split_dfpluginshopee7.apk"

# Decompile smali nhanh bằng -r
java -jar tools\apk_tools\apktool.jar d -f -r splits_orig\split_dfpluginshopee7.apk -o df_decoded
```

---

## 4. Kỹ Thuật C — Giải Nén React Native Bundles (`.plugin.7z` / `.bundle.7z` / `.hbc`)
1. Tìm URL manifest CDN trong log hoặc `assets/` (ví dụ `bundle_configs.json` hoặc `*.plugin.7z`).
2. Tải về và giải nén bằng `py7zr`:
```python
import urllib.request, py7zr, io
data = urllib.request.urlopen(bundle_url, timeout=15).read()
py7zr.SevenZipFile(io.BytesIO(data)).extractall("rn_unpacked")
```
3. Quét chuỗi `/api/v[0-9]+/` và tên hằng số `URL_*` trong file `.bundle` (Hermes bytecode).
4. Xuất kết quả thành JSON trung gian (`static_apis.json`) với `evidence_source` = `dex_retrofit` hoặc `rn_bundle`.

