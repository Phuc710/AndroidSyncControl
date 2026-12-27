"""
auto_auth_engine.py — ROOT_Shopee Zero-Click Authorization Engine
=================================================================
Phiên bản: 2.1 (Swipe-Only Lockscreen Fix)
Mô tả: Tự động chiếm quyền USB/ADB qua AOAv2 libusb trên mọi thiết bị Android
       không cần đụng vào màn hình vật lý. Hỗ trợ lockscreen swipe-only.

Flow:
  1. Phát hiện tất cả thiết bị ADB qua `adb devices`
  2. Nếu có máy đã sẵn sàng (device) → mở scrcpy ngay
  3. Nếu có máy unauthorized → kill ADB daemon → chiếm USB bằng libusb
  4. AOAv2 handshake → đăng ký HID (keyboard + touchscreen)
  5. Wake → Swipe mở lockscreen → Inject RSA dialog approval
  6. Khởi động lại ADB daemon → verify → mở scrcpy
"""

import ctypes
import os
import sys
import time
import subprocess

# ---------------------------------------------------------------------------
# Đường dẫn tuyệt đối (không hardcode, tính từ vị trí file này)
# ---------------------------------------------------------------------------
BASE_DIR  = os.path.dirname(os.path.abspath(__file__))
ROOT_DIR  = os.path.abspath(os.path.join(BASE_DIR, ".."))
ADB_EXE   = os.path.join(ROOT_DIR, "tools", "android", "adb",   "adb.exe")
SCRCPY_EXE= os.path.join(ROOT_DIR, "tools", "android", "scrcpy","scrcpy.exe")
LIBUSB_DLL= os.path.join(ROOT_DIR, "tools", "android", "scrcpy","libusb-1.0.dll")

os.environ["ADB"] = ADB_EXE

print("=" * 66)
print("  ⚡ ROOT_Shopee — ZERO-CLICK CHIẾM QUYỀN ADB (AOAv2)")
print("     Hỗ trợ: Samsung / Xiaomi / Oppo / Vivo / Realme / Pixel")
print("     Lockscreen: Swipe-only (không cần PIN)")
print("=" * 66)

# ---------------------------------------------------------------------------
# BƯỚC 1: Lấy danh sách thiết bị ADB
# ---------------------------------------------------------------------------
def get_adb_devices():
    """Trả về list (serial, state) từ 'adb devices'."""
    devices = []
    try:
        res = subprocess.run([ADB_EXE, "devices"], capture_output=True,
                             text=True, timeout=8)
        for line in res.stdout.splitlines():
            line = line.strip()
            if not line or line.startswith("*") or line.startswith("List"):
                continue
            parts = line.split()
            if len(parts) >= 2:
                devices.append((parts[0], parts[1]))
    except Exception:
        pass
    return devices

devs = get_adb_devices()
print(f"\n[*] Thiết bị ADB phát hiện: {devs}")

# Nếu đã có máy sẵn sàng → khởi động scrcpy luôn
for serial, state in devs:
    if state == "device":
        print(f"\n[+] {serial} đã sẵn sàng (device)! Mở màn hình điều khiển...")
        subprocess.Popen([
            SCRCPY_EXE, "-s", serial,
            "--stay-awake", "--no-audio",
            "--window-title", f"Dieu_Khien_{serial}"
        ])
        sys.exit(0)

# ---------------------------------------------------------------------------
# BƯỚC 2: Giải phóng ADB daemon để libusb chiếm USB handle
# ---------------------------------------------------------------------------
print("\n[*] Phát hiện máy unauthorized. Giải phóng ADB daemon...")
subprocess.run([ADB_EXE, "kill-server"], capture_output=True)
time.sleep(1.2)

# ---------------------------------------------------------------------------
# BƯỚC 3: Tải libusb và khởi tạo context
# ---------------------------------------------------------------------------
lib = ctypes.CDLL(LIBUSB_DLL)

lib.libusb_init.argtypes   = [ctypes.POINTER(ctypes.c_void_p)]
lib.libusb_init.restype    = ctypes.c_int
lib.libusb_exit.argtypes   = [ctypes.c_void_p]
lib.libusb_exit.restype    = None

lib.libusb_get_device_list.argtypes  = [ctypes.c_void_p, ctypes.POINTER(ctypes.POINTER(ctypes.c_void_p))]
lib.libusb_get_device_list.restype   = ctypes.c_ssize_t
lib.libusb_free_device_list.argtypes = [ctypes.POINTER(ctypes.c_void_p), ctypes.c_int]
lib.libusb_free_device_list.restype  = None

class DeviceDescriptor(ctypes.Structure):
    _fields_ = [
        ("bLength",           ctypes.c_uint8),
        ("bDescriptorType",   ctypes.c_uint8),
        ("bcdUSB",            ctypes.c_uint16),
        ("bDeviceClass",      ctypes.c_uint8),
        ("bDeviceSubClass",   ctypes.c_uint8),
        ("bDeviceProtocol",   ctypes.c_uint8),
        ("bMaxPacketSize0",   ctypes.c_uint8),
        ("idVendor",          ctypes.c_uint16),
        ("idProduct",         ctypes.c_uint16),
        ("bcdDevice",         ctypes.c_uint16),
        ("iManufacturer",     ctypes.c_uint8),
        ("iProduct",          ctypes.c_uint8),
        ("iSerialNumber",     ctypes.c_uint8),
        ("bNumConfigurations",ctypes.c_uint8),
    ]

lib.libusb_get_device_descriptor.argtypes = [ctypes.c_void_p, ctypes.POINTER(DeviceDescriptor)]
lib.libusb_get_device_descriptor.restype  = ctypes.c_int
lib.libusb_open.argtypes   = [ctypes.c_void_p, ctypes.POINTER(ctypes.c_void_p)]
lib.libusb_open.restype    = ctypes.c_int
lib.libusb_close.argtypes  = [ctypes.c_void_p]
lib.libusb_close.restype   = None

lib.libusb_control_transfer.argtypes = [
    ctypes.c_void_p,  # handle
    ctypes.c_uint8,   # bmRequestType
    ctypes.c_uint8,   # bRequest
    ctypes.c_uint16,  # wValue
    ctypes.c_uint16,  # wIndex
    ctypes.c_char_p,  # data
    ctypes.c_uint16,  # wLength
    ctypes.c_uint,    # timeout_ms
]
lib.libusb_control_transfer.restype = ctypes.c_int

ctx = ctypes.c_void_p()
lib.libusb_init(ctypes.byref(ctx))

# ---------------------------------------------------------------------------
# BƯỚC 4: Quét toàn bộ USB, tìm thiết bị hỗ trợ AOAv2
# ---------------------------------------------------------------------------
device_list = ctypes.POINTER(ctypes.c_void_p)()
count = lib.libusb_get_device_list(ctx, ctypes.byref(device_list))
print(f"[*] USB devices trên hệ thống: {count}")

target_handle = None
target_vid = target_pid = 0

for i in range(count):
    dev  = device_list[i]
    desc = DeviceDescriptor()
    if lib.libusb_get_device_descriptor(dev, ctypes.byref(desc)) != 0:
        continue
    h = ctypes.c_void_p()
    ret = lib.libusb_open(dev, ctypes.byref(h))
    if ret != 0 or not h:
        continue
    # AOA version query: bmRequestType=0xC0, bRequest=51, wValue=0, wIndex=0
    buf = ctypes.create_string_buffer(2)
    r   = lib.libusb_control_transfer(h, 0xC0, 51, 0, 0, buf, 2, 500)
    if r == 2:
        proto = int.from_bytes(buf.raw, 'little')
        target_handle = h
        target_vid     = desc.idVendor
        target_pid     = desc.idProduct
        print(f"[+] Android AOAv{proto} → VID:0x{desc.idVendor:04X} PID:0x{desc.idProduct:04X}")
        break
    lib.libusb_close(h)

lib.libusb_free_device_list(device_list, 1)

if not target_handle:
    print("[-] Không tìm thấy thiết bị Android AOA. Hủy và khởi động lại ADB...")
    lib.libusb_exit(ctx)
    subprocess.run([ADB_EXE, "start-server"], capture_output=True)
    sys.exit(1)

# ---------------------------------------------------------------------------
# BƯỚC 5: Đăng ký HID Descriptors — Keyboard (ID=1) + Touchscreen (ID=2)
# ---------------------------------------------------------------------------
# HID Boot Keyboard Descriptor (chuẩn USB HID 1.11)
KB_DESC = bytes([
    0x05, 0x01, 0x09, 0x06, 0xA1, 0x01,  # Usage Page (Generic Desktop), Usage (Keyboard), Collection (App)
    0x05, 0x07, 0x19, 0xE0, 0x29, 0xE7,  # Usage Page (Keyboard), Usage Min/Max modifier keys
    0x15, 0x00, 0x25, 0x01, 0x75, 0x01, 0x95, 0x08, 0x81, 0x02,  # 8 modifier bits
    0x95, 0x01, 0x75, 0x08, 0x81, 0x01,  # Reserved byte
    0x95, 0x05, 0x75, 0x01, 0x05, 0x08, 0x19, 0x01, 0x29, 0x05, 0x91, 0x02,  # LEDs
    0x95, 0x01, 0x75, 0x03, 0x91, 0x01,  # LED padding
    0x95, 0x06, 0x75, 0x08, 0x15, 0x00, 0x25, 0x65, 0x05, 0x07,  # 6 key codes
    0x19, 0x00, 0x29, 0x65, 0x81, 0x00, 0xC0                      # End Collection
])

# HID Touchscreen Descriptor — 1 contact, absolute X/Y 0..4095
TOUCH_DESC = bytes([
    0x05, 0x0D, 0x09, 0x04, 0xA1, 0x01,  # Usage Page (Digitizers), Usage (Touch Screen)
    0x09, 0x22, 0xA1, 0x00,              # Collection (Logical) for contact
    0x09, 0x42, 0x15, 0x00, 0x25, 0x01, 0x75, 0x01, 0x95, 0x01, 0x81, 0x02,  # Tip Switch
    0x09, 0x32, 0x81, 0x02,              # In Range
    0x95, 0x06, 0x81, 0x03,              # Padding 6 bits
    0x75, 0x08, 0x09, 0x51, 0x95, 0x01, 0x81, 0x02,  # Contact Identifier
    0x05, 0x01, 0x26, 0xFF, 0x0F, 0x75, 0x10, 0x55, 0x0E, 0x65, 0x11,  # X Abs
    0x09, 0x30, 0x35, 0x00, 0x46, 0x00, 0x00, 0x81, 0x02,
    0x09, 0x31, 0x81, 0x02,              # Y Abs
    0xC0, 0xC0                           # End collections
])

def register_hid(handle, hid_id, descriptor):
    """Gửi HID Register + Set Descriptor qua AOA control transfer."""
    r1 = lib.libusb_control_transfer(handle, 0x40, 54, hid_id, len(descriptor), None, 0, 1000)
    r2 = lib.libusb_control_transfer(handle, 0x40, 56, hid_id, 0, descriptor, len(descriptor), 1000)
    return r1, r2

r_kb  = register_hid(target_handle, 1, KB_DESC)
r_tch = register_hid(target_handle, 2, TOUCH_DESC)
print(f"[*] HID Keyboard đăng ký: {r_kb}  |  Touchscreen: {r_tch}")
time.sleep(0.3)

# ---------------------------------------------------------------------------
# HID Helper Functions
# ---------------------------------------------------------------------------
def send_key(keycode, modifier=0x00):
    """Gửi 1 phím HID Boot Keyboard (nhấn + thả)."""
    report_down = bytes([modifier, 0, keycode, 0, 0, 0, 0, 0])
    report_up   = bytes([0, 0, 0, 0, 0, 0, 0, 0])
    lib.libusb_control_transfer(target_handle, 0x40, 57, 1, 0, report_down, 8, 500)
    time.sleep(0.04)
    lib.libusb_control_transfer(target_handle, 0x40, 57, 1, 0, report_up,   8, 500)
    time.sleep(0.07)

def touch_down(x, y, contact_id=1):
    """Gửi touch down event tại tọa độ HID 0–4095."""
    xb = int(x).to_bytes(2, 'little')
    yb = int(y).to_bytes(2, 'little')
    # Byte 0: Tip(bit0=1) + InRange(bit1=1) = 0x03 | Byte 1: contact_id
    report = bytes([0x03, contact_id, xb[0], xb[1], yb[0], yb[1]])
    lib.libusb_control_transfer(target_handle, 0x40, 57, 2, 0, report, 6, 500)

def touch_up(contact_id=1):
    """Gửi touch up event."""
    report = bytes([0x00, contact_id, 0, 0, 0, 0])
    lib.libusb_control_transfer(target_handle, 0x40, 57, 2, 0, report, 6, 500)

def touch_tap(x, y, hold_ms=60):
    """Nhấn vào tọa độ x,y (HID space 0–4095)."""
    touch_down(x, y)
    time.sleep(hold_ms / 1000)
    touch_up()
    time.sleep(0.1)

def swipe_vertical(x_hid, y_start, y_end, steps=25, step_delay=0.018):
    """
    Vuốt dọc từ y_start → y_end trong HID coordinate space (0–4095).
    Samsung Galaxy A02s: màn hình 720×1600 → HID scale factor khác nhau
    nhưng Android normalize về 0–4095 cho cả hai axis.
    """
    touch_down(x_hid, y_start)
    time.sleep(0.02)
    dy = (y_end - y_start) / steps
    for i in range(steps):
        y = y_start + int(dy * (i + 1))
        xb = int(x_hid).to_bytes(2, 'little')
        yb = int(max(0, min(4095, y))).to_bytes(2, 'little')
        report = bytes([0x03, 1, xb[0], xb[1], yb[0], yb[1]])
        lib.libusb_control_transfer(target_handle, 0x40, 57, 2, 0, report, 6, 500)
        time.sleep(step_delay)
    touch_up()
    time.sleep(0.25)

# ---------------------------------------------------------------------------
# BƯỚC 6: Vòng lặp Wake + Swipe + Approve RSA Dialog
#
# Coordinate space (HID 0–4095):
#   - Trung tâm màn hình X: ~2048
#   - Swipe từ dưới lên: Y từ ~3800 → ~800
#   - Nút "Luôn cho phép từ máy tính này": vùng trên-trái dialog
#   - Nút "OK": vùng dưới-phải dialog
# ---------------------------------------------------------------------------
RSA_DIALOG_ZONES = {
    # Checkbox "Luôn cho phép từ máy tính này" — vùng giữa-trái của dialog
    "always_allow_checkbox": [(1200, 2600), (1300, 2500), (1100, 2700)],
    # Nút OK / Cho phép — vùng dưới-phải của dialog
    "ok_button": [
        (3000, 3000), (3200, 3000), (3100, 2900),
        (2800, 3100), (3300, 3100), (3100, 3200),
    ],
}

MAX_ATTEMPTS = 6

def wake_screen():
    """Gửi Space bar để bật đèn màn hình (keycode 0x2C)."""
    send_key(0x2C)  # Spacebar
    time.sleep(0.15)
    # Thêm Power key toggle: 0x66 = HID Power (android đọc là menu/power tùy vendor)
    # Phương án an toàn hơn: gửi nhiều Space để chắc màn hình sáng
    send_key(0x2C)
    time.sleep(0.1)

def approve_rsa_dialog():
    """
    Inject sequence: checkbox 'Always Allow' + tap OK/Allow.
    Thử nhiều tọa độ để bù đắp sự khác biệt giữa các dòng máy.
    """
    # Tap vào checkbox "Luôn cho phép"
    for cx, cy in RSA_DIALOG_ZONES["always_allow_checkbox"]:
        touch_tap(cx, cy, hold_ms=80)

    time.sleep(0.12)

    # Tap vào nút OK
    for ox, oy in RSA_DIALOG_ZONES["ok_button"]:
        touch_tap(ox, oy, hold_ms=80)

    time.sleep(0.15)

    # Keyboard fallback: Tab → Space → Right → Enter → Enter
    send_key(0x2B)  # Tab
    send_key(0x2C)  # Space
    send_key(0x4F)  # Right arrow
    send_key(0x28)  # Enter
    send_key(0x28)  # Enter
    time.sleep(0.3)

def check_device_authorized():
    """Kiểm tra nhanh qua ADB xem máy đã được ủy quyền chưa."""
    try:
        res = subprocess.run([ADB_EXE, "devices"], capture_output=True,
                             text=True, timeout=5)
        for line in res.stdout.splitlines():
            parts = line.strip().split()
            if len(parts) >= 2 and parts[1] == "device":
                return parts[0]
    except Exception:
        pass
    return None

print(f"\n[*] Bắt đầu vòng lặp chiếm quyền (tối đa {MAX_ATTEMPTS} đợt)...")

authorized_serial = None

for attempt in range(1, MAX_ATTEMPTS + 1):
    print(f"\n--- Đợt #{attempt}/{MAX_ATTEMPTS} ---")

    # 1. Wake màn hình
    print("[>] Wake màn hình...")
    wake_screen()
    time.sleep(0.4)

    # 2. Swipe mở lockscreen
    # Samsung A02s màn hình 720×1600 → HID X trung tâm = 2048, Y dưới = 3800, Y trên = 500
    print("[>] Swipe mở lockscreen (dưới → trên)...")
    swipe_vertical(x_hid=2048, y_start=3700, y_end=600, steps=30, step_delay=0.015)
    time.sleep(0.5)

    # 3. Swipe lần 2 để chắc (đôi khi cần 2 lần trên Some MIUI/OneUI)
    swipe_vertical(x_hid=2048, y_start=3600, y_end=800, steps=25, step_delay=0.018)
    time.sleep(0.5)

    # 4. Inject RSA dialog approval
    print("[>] Inject RSA dialog approval...")
    approve_rsa_dialog()
    time.sleep(0.5)

    # 5. Khởi động lại ADB daemon để kiểm tra
    subprocess.run([ADB_EXE, "start-server"], capture_output=True)
    time.sleep(1.5)

    authorized_serial = check_device_authorized()
    if authorized_serial:
        print(f"\n[+] ✅ XÁC NHẬN THÀNH CÔNG sau đợt #{attempt}!")
        break

    # Giết ADB lại để libusb tiếp tục chiếm trong đợt tiếp theo
    subprocess.run([ADB_EXE, "kill-server"], capture_output=True)
    time.sleep(0.8)

# ---------------------------------------------------------------------------
# BƯỚC 7: Dọn dẹp HID và đóng libusb handle
# ---------------------------------------------------------------------------
lib.libusb_control_transfer(target_handle, 0x40, 55, 1, 0, None, 0, 1000)
lib.libusb_control_transfer(target_handle, 0x40, 55, 2, 0, None, 0, 1000)
lib.libusb_close(target_handle)
lib.libusb_exit(ctx)

# ---------------------------------------------------------------------------
# BƯỚC 8: Kết quả cuối cùng
# ---------------------------------------------------------------------------
if authorized_serial:
    print("\n" + "=" * 66)
    print("  🎉 CHIẾM QUYỀN THÀNH CÔNG!")
    print(f"  🚀 Mở scrcpy cho thiết bị: {authorized_serial}")
    print("=" * 66)
    subprocess.Popen([
        SCRCPY_EXE, "-s", authorized_serial,
        "--stay-awake", "--no-audio",
        "--window-title", f"Dieu_Khien_{authorized_serial}"
    ])
    sys.exit(0)
else:
    # Restart ADB for user to work with manually
    subprocess.run([ADB_EXE, "start-server"], capture_output=True)
    final_devs = get_adb_devices()
    print(f"\n[-] Trạng thái cuối: {final_devs}")
    print("\n[-] Máy vẫn ở trạng thái unauthorized sau tất cả các đợt.")
    print("    Các nguyên nhân phổ biến:")
    print("    1. Màn hình có cài MÃ PIN / PATTERN → cần nhập PIN trước")
    print("    2. Tùy chọn 'USB Debugging' bị tắt")
    print("    3. Driver WinUSB chưa cài đúng (cần Zadig hoặc ADB driver)")
    print("    4. Hộp thoại RSA tọa độ không khớp model máy này")
    print("\n    👉 Chạy lại với argument PIN: python auto_auth_engine.py --pin 1234")
    sys.exit(1)
