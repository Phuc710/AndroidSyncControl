#!/usr/bin/env python3
"""
setup_emulator.py — Portable, intelligent Android Emulator auto-setup tool.

Copy the `setup/` folder to any PC and run:
  python setup_emulator.py --auto     # Auto-probe PC, detect missing items, download & setup sequentially
  python setup_emulator.py --check    # Only inspect host hardware, SDK, AVD & missing dependencies
  python setup_emulator.py            # Interactive menu (1..8, 0)

Zero-hardcoding: dynamically detects CPU, RAM, Disk, Hypervisor, and existing Android SDK/AVD.
"""

from __future__ import annotations

import argparse
import ctypes
import json
import os
import platform
import shutil
import stat
import subprocess
import sys
import time
import urllib.request
import zipfile
from dataclasses import dataclass
from pathlib import Path

# ---- Configuration & Canonical URLs ----

CMDLINE_TOOLS_VERSION = "11076708"
CMDLINE_TOOLS_URL = {
    "windows": f"https://dl.google.com/android/repository/commandlinetools-win-{CMDLINE_TOOLS_VERSION}_latest.zip",
    "darwin":  f"https://dl.google.com/android/repository/commandlinetools-mac-{CMDLINE_TOOLS_VERSION}_latest.zip",
    "linux":   f"https://dl.google.com/android/repository/commandlinetools-linux-{CMDLINE_TOOLS_VERSION}_latest.zip",
}

AVD_NAME = "ShopeeAVD"
AVD_DEVICE = "pixel_7"
DEFAULT_SYSIMG = "system-images;android-34;google_apis_playstore;x86_64"

MAGISK_URL     = "https://github.com/topjohnwu/Magisk/releases/download/v27.0/Magisk-v27.0.apk"
VECTOR_URL     = "https://github.com/JingMatrix/Vector/releases/download/v2.2/Vector-v2.2-3080-Release.zip"
MODMENU_URL    = "https://github.com/ReverserID/shopee-lite-patched/raw/main/modules/shopee-modmenu-1.7.2.apk"
GMSFIX_URL     = "https://github.com/ReverserID/shopee-lite-patched/raw/main/modules/shopee-gmsfix-1.0.0.apk"
EMUMASK_URL    = "https://github.com/ReverserID/shopee-lite-patched/raw/main/modules/shopee-emu-mask-1.0.zip"
SHOPEE_APK_URL = "https://github.com/ReverserID/shopee-lite-patched/releases/download/v3.83.36/shopee-3.83.36-patched.apk"

MICROG_URLS = {
    "FakeStore.apk": "https://github.com/microg/FakeStore/releases/latest/download/FakeStore.apk",
    "GmsCore.apk":   "https://github.com/microg/GmsCore/releases/latest/download/com.google.android.gms-237816016.apk",
    "GsfProxy.apk":  "https://github.com/microg/GsfProxy/releases/latest/download/GsfProxy.apk",
}

SCRIPT_DIR = Path(__file__).resolve().parent
LOCAL_MODULES_DIR = SCRIPT_DIR / "modules"
HOME = Path.home()
CACHE_HOME = HOME / ".shupi-setup"
STATE_FILE = CACHE_HOME / "state.json"

OS_NAME = platform.system().lower()
IS_WIN = OS_NAME == "windows"
EXE_BAT = ".bat" if IS_WIN else ""
EXE_EXE = ".exe" if IS_WIN else ""

# ---- Logging ----

def c(s: str, color: str) -> str:
    codes = {"r": "31", "g": "32", "y": "33", "b": "34", "cy": "36", "bld": "1"}
    if not sys.stdout.isatty() or IS_WIN:
        return s
    return f"\033[{codes.get(color, '0')}m{s}\033[0m"

def log(msg: str) -> None:
    print(c(f"[*] {msg}", "cy"), flush=True)

def ok(msg: str) -> None:
    print(c(f"[+] {msg}", "g"), flush=True)

def warn(msg: str) -> None:
    print(c(f"[!] {msg}", "y"), flush=True)

def die(msg: str, code: int = 1) -> None:
    print(c(f"[x] {msg}", "r"), file=sys.stderr, flush=True)
    sys.exit(code)

def section(title: str) -> None:
    bar = "=" * (len(title) + 4)
    print(f"\n{bar}\n  {title}\n{bar}", flush=True)

# ---- Host & Environment Probing (Zero Hardcoding) ----

@dataclass
class HostProfile:
    os_name: str
    arch: str
    cpu_cores: int
    total_ram_mb: int
    avail_ram_mb: int
    free_disk_gb: float
    hypervisor: str
    java_available: bool
    sdk_root: Path
    sdk_exists: bool
    avd_exists: bool
    recommended_avd_ram_mb: int
    recommended_avd_cores: int
    recommended_heap_mb: int


def get_ram_mb() -> tuple[int, int]:
    if IS_WIN:
        class MEMORYSTATUSEX(ctypes.Structure):
            _fields_ = [
                ("dwLength", ctypes.c_ulong),
                ("dwMemoryLoad", ctypes.c_ulong),
                ("ullTotalPhys", ctypes.c_ulonglong),
                ("ullAvailPhys", ctypes.c_ulonglong),
                ("ullTotalPageFile", ctypes.c_ulonglong),
                ("ullAvailPageFile", ctypes.c_ulonglong),
                ("ullTotalVirtual", ctypes.c_ulonglong),
                ("ullAvailVirtual", ctypes.c_ulonglong),
                ("sullAvailExtendedVirtual", ctypes.c_ulonglong),
            ]
        stat_ex = MEMORYSTATUSEX()
        stat_ex.dwLength = ctypes.sizeof(MEMORYSTATUSEX)
        if ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(stat_ex)):
            return int(stat_ex.ullTotalPhys // (1024 * 1024)), int(stat_ex.ullAvailPhys // (1024 * 1024))
    elif OS_NAME == "linux" and Path("/proc/meminfo").exists():
        info = {}
        for line in Path("/proc/meminfo").read_text(errors="ignore").splitlines():
            parts = line.split(":")
            if len(parts) == 2:
                val = parts[1].strip().split()[0]
                if val.isdigit():
                    info[parts[0]] = int(val) // 1024
        return info.get("MemTotal", 0), info.get("MemAvailable", info.get("MemFree", 0))
    return 0, 0


def detect_hypervisor() -> str:
    if IS_WIN:
        try:
            r = subprocess.run(
                ["powershell", "-NoProfile", "-Command",
                 "(Get-WindowsOptionalFeature -Online -FeatureName HypervisorPlatform -ErrorAction SilentlyContinue).State"],
                capture_output=True, text=True, encoding="utf-8", errors="replace", timeout=8
            )
            if "Enabled" in r.stdout:
                return "WHPX (Enabled)"
        except Exception:
            pass
        return "Unknown/Check BIOS VT-x"
    if OS_NAME == "linux":
        return "KVM" if Path("/dev/kvm").exists() else "No /dev/kvm"
    return "HVF (macOS)"


def discover_sdk_root() -> Path:
    candidates: list[Path] = []
    for env_key in ("ANDROID_HOME", "ANDROID_SDK_ROOT"):
        val = os.environ.get(env_key)
        if val:
            candidates.append(Path(val))
    if IS_WIN:
        local_app = os.environ.get("LOCALAPPDATA")
        if local_app:
            candidates.append(Path(local_app) / "Android" / "Sdk")
        candidates.append(Path("C:/Android/Sdk"))
    candidates.append(HOME / ".antidetect-cloud-android" / "sdk")
    candidates.append(HOME / "android-sdk-shopee")
    candidates.append(HOME / "Android" / "Sdk")

    for p in candidates:
        if (p / "platform-tools").exists() or (p / "cmdline-tools").exists():
            return p
    for p in candidates:
        if p.parent.exists():
            return p
    return HOME / "android-sdk-shopee"


def probe_host() -> HostProfile:
    total_ram, avail_ram = get_ram_mb()
    cores = os.cpu_count() or 2
    sdk_root = discover_sdk_root()
    sdk_exists = (sdk_root / "platform-tools" / f"adb{EXE_EXE}").exists() and (sdk_root / "emulator" / f"emulator{EXE_EXE}").exists()

    avd_ini = HOME / ".android" / "avd" / f"{AVD_NAME}.ini"
    avd_exists = avd_ini.exists()

    disk_target = sdk_root if sdk_root.exists() else HOME
    free_gb = shutil.disk_usage(disk_target).free / (1024 ** 3)

    # Adaptive sizing for 8 GB vs 16+ GB PCs
    if total_ram > 0 and total_ram <= 9000:
        rec_ram, rec_cores, rec_heap = 2048, min(2, max(1, cores // 2)), 256
    else:
        rec_ram, rec_cores, rec_heap = 4096, min(4, max(2, cores // 2)), 512

    return HostProfile(
        os_name=OS_NAME,
        arch=platform.machine(),
        cpu_cores=cores,
        total_ram_mb=total_ram,
        avail_ram_mb=avail_ram,
        free_disk_gb=free_gb,
        hypervisor=detect_hypervisor(),
        java_available=shutil.which("java") is not None,
        sdk_root=sdk_root,
        sdk_exists=sdk_exists,
        avd_exists=avd_exists,
        recommended_avd_ram_mb=rec_ram,
        recommended_avd_cores=rec_cores,
        recommended_heap_mb=rec_heap,
    )


def print_gap_analysis(host: HostProfile, sysimg: str) -> dict[str, bool]:
    section("Kiem tra moi truong & phan tich thieu sot (Smart Check)")
    print(f"  OS / Arch       : {host.os_name} ({host.arch}), {host.cpu_cores} cores")
    print(f"  RAM             : {host.avail_ram_mb:,} MB free / {host.total_ram_mb:,} MB total")
    print(f"  Disk Free       : {host.free_disk_gb:.1f} GB")
    print(f"  Hypervisor      : {host.hypervisor}")
    print(f"  Adaptive AVD    : {host.recommended_avd_cores} vCPU, {host.recommended_avd_ram_mb} MB RAM (Heap {host.recommended_heap_mb} MB)")
    print(f"  SDK Root        : {host.sdk_root}")
    print()

    sysimg_dir = host.sdk_root / Path(*sysimg.split(";"))
    has_sysimg = sysimg_dir.exists()
    has_cmdline = find_sdkmanager(host.sdk_root) is not None

    checks = {
        "python": sys.version_info >= (3, 8),
        "java": host.java_available,
        "cmdline_tools": has_cmdline,
        "sdk_core": host.sdk_exists,
        "system_image": has_sysimg,
        "avd": host.avd_exists,
        "disk_ok": host.free_disk_gb >= 6.0,
    }
    for k, passed in checks.items():
        tag = "[OK]   " if passed else "[THIEU]"
        print(f"  {tag} {k}")
    return checks

# ---- State & Shell Helpers ----

def load_state() -> dict:
    if STATE_FILE.exists():
        try:
            return json.loads(STATE_FILE.read_text(encoding="utf-8-sig"))
        except Exception:
            return {}
    return {}

def save_state(state: dict) -> None:
    CACHE_HOME.mkdir(parents=True, exist_ok=True)
    STATE_FILE.write_text(json.dumps(state, indent=2), encoding="utf-8")

def mark(key: str, val: bool = True) -> None:
    st = load_state()
    st[key] = val
    save_state(st)

def done(key: str) -> bool:
    return bool(load_state().get(key))

def run(cmd, check: bool = True, timeout: int = None, env: dict = None, cwd: Path = None,
        stdin: str = None, quiet: bool = False) -> subprocess.CompletedProcess:
    if not quiet:
        log(f"$ {' '.join(str(x) for x in cmd)}")
    r = subprocess.run(
        [str(x) for x in cmd],
        capture_output=True, text=True,
        encoding="utf-8", errors="replace",
        check=False, timeout=timeout,
        env=env or os.environ, cwd=cwd, input=stdin,
    )
    if r.stdout.strip() and not quiet:
        print(r.stdout.rstrip())
    if r.stderr.strip() and not quiet:
        print(r.stderr.rstrip(), file=sys.stderr)
    if check and r.returncode != 0:
        die(f"command failed (exit {r.returncode}): {' '.join(str(x) for x in cmd)}")
    return r

def run_async(cmd, env: dict = None) -> subprocess.Popen:
    log(f"$ {' '.join(str(x) for x in cmd)} &")
    return subprocess.Popen(
        [str(x) for x in cmd],
        stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
        env=env or os.environ,
    )

def download(url: str, out: Path, min_bytes: int = 1024) -> Path:
    if out.exists() and out.stat().st_size >= min_bytes:
        ok(f"cached: {out.name} ({out.stat().st_size:,} bytes)")
        return out
    out.parent.mkdir(parents=True, exist_ok=True)
    log(f"download {url}")
    tmp = out.with_suffix(out.suffix + ".part")
    req = urllib.request.Request(url, headers={"User-Agent": "Mozilla/5.0"})
    try:
        with urllib.request.urlopen(req, timeout=180) as resp, open(tmp, "wb") as f:
            shutil.copyfileobj(resp, f)
    except Exception as e:
        if tmp.exists():
            tmp.unlink()
        die(f"download failed: {e}")
    size = tmp.stat().st_size
    if size < min_bytes:
        tmp.unlink()
        die(f"download too small ({size} bytes): {url}")
    tmp.replace(out)
    ok(f"saved: {out.name} ({size:,} bytes)")
    return out

def resolve_module(url: str, cache_name: str, min_bytes: int) -> Path:
    local_candidate = LOCAL_MODULES_DIR / Path(url).name
    if local_candidate.exists() and local_candidate.stat().st_size >= min_bytes:
        ok(f"using local module: {local_candidate.name}")
        return local_candidate
    return download(url, CACHE_HOME / cache_name, min_bytes)

# ---- SDK / AVD / ADB ----

def find_sdkmanager(sdk_root: Path) -> Path | None:
    for rel in ("cmdline-tools/latest/bin", "cmdline-tools/bin", "tools/bin"):
        p = sdk_root / rel / f"sdkmanager{EXE_BAT}"
        if p.exists():
            return p
    return None

def find_avdmanager(sdk_root: Path) -> Path | None:
    for rel in ("cmdline-tools/latest/bin", "cmdline-tools/bin", "tools/bin"):
        p = sdk_root / rel / f"avdmanager{EXE_BAT}"
        if p.exists():
            return p
    return None

def adb_bin(sdk_root: Path) -> Path:
    p = sdk_root / "platform-tools" / f"adb{EXE_EXE}"
    if p.exists():
        return p
    sys_adb = shutil.which("adb")
    if sys_adb:
        return Path(sys_adb)
    die(f"adb not found at {p} or PATH")

def adb(sdk_root: Path, args: list[str], check: bool = True, timeout: int = 60) -> subprocess.CompletedProcess:
    return run([str(adb_bin(sdk_root))] + args, check=check, timeout=timeout, quiet=True)

def list_devices(sdk_root: Path) -> list[tuple[str, str]]:
    r = adb(sdk_root, ["devices"], check=False)
    out = []
    for line in r.stdout.splitlines()[1:]:
        parts = line.strip().split()
        if len(parts) >= 2:
            out.append((parts[0], parts[1]))
    return out

def pick_device(sdk_root: Path) -> str:
    devs = [d for d, st in list_devices(sdk_root) if st == "device"]
    if not devs:
        die("Khong co device/emulator nao dang online.")
    return devs[0]

def is_rooted(sdk_root: Path, dev: str) -> bool:
    r = adb(sdk_root, ["-s", dev, "shell", "su", "-c", "id"], check=False, timeout=10)
    return r.returncode == 0 and "uid=0" in r.stdout

# ---- Setup Flows ----

def flow_sdk(host: HostProfile, sysimg: str) -> None:
    section("Buoc 1: Thiet lap Android SDK & System Image")
    sdk_root = host.sdk_root
    sdk_root.mkdir(parents=True, exist_ok=True)

    if not find_sdkmanager(sdk_root):
        url = CMDLINE_TOOLS_URL.get(OS_NAME)
        if not url:
            die(f"Unsupported OS: {OS_NAME}")
        zpath = download(url, CACHE_HOME / f"cmdline-tools-{OS_NAME}.zip", 50 * 1024 * 1024)
        tmp_extract = CACHE_HOME / "cmdline_extract"
        if tmp_extract.exists():
            shutil.rmtree(tmp_extract)
        with zipfile.ZipFile(zpath) as z:
            z.extractall(tmp_extract)
        latest = sdk_root / "cmdline-tools" / "latest"
        latest.parent.mkdir(parents=True, exist_ok=True)
        if latest.exists():
            shutil.rmtree(latest)
        shutil.move(str(tmp_extract / "cmdline-tools"), str(latest))
        ok(f"extracted cmdline-tools -> {latest}")

    sm = find_sdkmanager(sdk_root)
    if not sm:
        die("sdkmanager not found after extraction.")

    env = os.environ.copy()
    env["ANDROID_HOME"] = str(sdk_root)
    env["ANDROID_SDK_ROOT"] = str(sdk_root)

    packages = ["platform-tools", "emulator", "platforms;android-34", sysimg]
    missing = [p for p in packages if not (sdk_root / Path(*p.split(";"))).exists()]
    if not missing:
        ok("Tat ca SDK packages da co san, skip.")
        mark("sdk_installed")
        return

    log("accepting SDK licenses...")
    run([str(sm), f"--sdk_root={sdk_root}", "--licenses"], stdin="y\n" * 16, check=False, env=env, quiet=True)
    log(f"installing missing packages: {', '.join(missing)}")
    run([str(sm), f"--sdk_root={sdk_root}", "--install"] + missing, env=env)
    mark("sdk_installed")
    ok("SDK ready")


def flow_avd(host: HostProfile, sysimg: str) -> None:
    section(f"Buoc 2: Kiem tra & Tao AVD '{AVD_NAME}'")
    avd_dir = HOME / ".android" / "avd" / f"{AVD_NAME}.avd"
    if avd_dir.exists() and (avd_dir / "config.ini").exists():
        ok(f"AVD '{AVD_NAME}' da ton tai, skip.")
        mark("avd_created")
        return

    am = find_avdmanager(host.sdk_root)
    if not am:
        die("avdmanager not found.")
    env = os.environ.copy()
    env["ANDROID_HOME"] = str(host.sdk_root)
    env["ANDROID_SDK_ROOT"] = str(host.sdk_root)

    run([str(am), "create", "avd", "-n", AVD_NAME, "-k", sysimg, "-d", AVD_DEVICE, "--force"],
        stdin="no\n", env=env)

    cfg = avd_dir / "config.ini"
    if cfg.exists():
        txt = cfg.read_text(encoding="utf-8", errors="replace")
        updates = {
            "hw.ramSize": str(host.recommended_avd_ram_mb),
            "vm.heapSize": str(host.recommended_heap_mb),
            "hw.cpu.ncore": str(host.recommended_avd_cores),
            "hw.gpu.enabled": "yes",
            "hw.gpu.mode": "auto",
            "disk.dataPartition.size": "8192M",
        }
        lines = txt.splitlines()
        seen = set()
        out_lines = []
        for ln in lines:
            if "=" in ln:
                k = ln.split("=", 1)[0].strip()
                if k in updates:
                    out_lines.append(f"{k}={updates[k]}")
                    seen.add(k)
                    continue
            out_lines.append(ln)
        for k, v in updates.items():
            if k not in seen:
                out_lines.append(f"{k}={v}")
        cfg.write_text("\n".join(out_lines) + "\n", encoding="utf-8")
        ok(f"configured AVD: {host.recommended_avd_cores} cores, {host.recommended_avd_ram_mb} MB RAM")

    mark("avd_created")


def start_emulator(sdk_root: Path, timeout: int = 180) -> str:
    devs = [d for d, st in list_devices(sdk_root) if st == "device" and "emulator" in d]
    if devs:
        ok(f"emulator dang chay: {devs[0]}")
        return devs[0]
    emu_bin = sdk_root / "emulator" / f"emulator{EXE_EXE}"
    if not emu_bin.exists():
        die(f"emulator binary not found: {emu_bin}")
    env = os.environ.copy()
    env["ANDROID_HOME"] = str(sdk_root)
    env["ANDROID_SDK_ROOT"] = str(sdk_root)
    run_async([str(emu_bin), "-avd", AVD_NAME, "-no-snapshot-load", "-writable-system", "-no-boot-anim"], env=env)
    log(f"waiting for boot (timeout {timeout}s)...")
    start = time.time()
    while time.time() - start < timeout:
        for s, st in list_devices(sdk_root):
            if st == "device" and "emulator" in s:
                r = adb(sdk_root, ["-s", s, "shell", "getprop", "sys.boot_completed"], check=False)
                if r.stdout.strip() == "1":
                    ok(f"boot complete: {s}")
                    return s
        time.sleep(5)
    die("boot timeout")


def flow_install_stack(host: HostProfile) -> None:
    section("Buoc 3: Cai dat Stack (Magisk + Shopee + modmenu + gmsfix + modules)")
    dev = start_emulator(host.sdk_root)

    files = {
        "Magisk.apk":         download(MAGISK_URL, CACHE_HOME / "Magisk.apk", 5 * 1024 * 1024),
        "LSPosed.zip":        download(VECTOR_URL, CACHE_HOME / "LSPosed.zip", 1 * 1024 * 1024),
        "modmenu.apk":        resolve_module(MODMENU_URL, "shopee-modmenu.apk", 50 * 1024),
        "gmsfix.apk":         resolve_module(GMSFIX_URL, "shopee-gmsfix.apk", 5 * 1024),
        "emu-mask.zip":       resolve_module(EMUMASK_URL, "shopee-emu-mask.zip", 500),
        "shopee-patched.apk": download(SHOPEE_APK_URL, CACHE_HOME / "shopee-patched.apk", 50 * 1024 * 1024),
    }

    for apk_key in ("Magisk.apk", "shopee-patched.apk", "modmenu.apk", "gmsfix.apk"):
        log(f"adb install {apk_key}")
        adb(host.sdk_root, ["-s", dev, "install", "-r", str(files[apk_key])], check=False, timeout=180)

    if is_rooted(host.sdk_root, dev):
        for zip_key in ("LSPosed.zip", "emu-mask.zip"):
            adb(host.sdk_root, ["-s", dev, "push", str(files[zip_key]), f"/data/local/tmp/{zip_key}"], check=False)
            adb(host.sdk_root, ["-s", dev, "shell", "su", "-c",
                                f"magisk --install-module /data/local/tmp/{zip_key}"], check=False, timeout=60)
            ok(f"magisk module installed: {zip_key}")
    else:
        warn("Emulator chua rooted — skip LSPosed/emu-mask (cac app APK da cai xong).")

    mark("apps_installed")
    ok("stack install done")


def install_package_smart(sdk_root: Path, dev: str, pkg_path: Path) -> bool:
    """Install .apk, .xapk, or .apks dynamically matching the target device's ABI."""
    if not pkg_path.exists():
        warn(f"Khong tim thay file: {pkg_path}")
        return False

    suffix = pkg_path.suffix.lower()
    if suffix == ".apk":
        log(f"adb install -r {pkg_path.name}")
        r = adb(sdk_root, ["-s", dev, "install", "-r", str(pkg_path)], check=False, timeout=180)
        return r.returncode == 0

    if suffix in (".xapk", ".apks"):
        abilist = adb(sdk_root, ["-s", dev, "shell", "getprop", "ro.product.cpu.abilist"], check=False).stdout.strip()
        abis = [a.strip() for a in abilist.split(",") if a.strip()]
        extract_dir = CACHE_HOME / "split_tmp" / pkg_path.stem
        if extract_dir.exists():
            shutil.rmtree(extract_dir)
        extract_dir.mkdir(parents=True, exist_ok=True)
        with zipfile.ZipFile(pkg_path) as z:
            for member in z.namelist():
                if member.lower().endswith(".apk"):
                    z.extract(member, extract_dir)

        all_apks = sorted(extract_dir.rglob("*.apk"))
        known_abis = ("arm64_v8a", "arm64-v8a", "armeabi_v7a", "armeabi-v7a", "x86_64", "x86")
        selected: list[Path] = []
        for apk in all_apks:
            name_lower = apk.name.lower()
            matched_abi = next((a for a in known_abis if a in name_lower), None)
            if matched_abi is None:
                selected.append(apk)
            else:
                norm = matched_abi.replace("_", "-")
                if norm in abis:
                    selected.append(apk)

        if not selected:
            selected = all_apks
        log(f"adb install-multiple -r {pkg_path.name} ({len(selected)} splits, ABI={abilist})")
        r = adb(sdk_root, ["-s", dev, "install-multiple", "-r"] + [str(p) for p in selected], check=False, timeout=300)
        shutil.rmtree(extract_dir, ignore_errors=True)
        return r.returncode == 0

    warn(f"Dinh dang khong ho tro: {pkg_path.name}")
    return False


def flow_install_local_apks(host: HostProfile) -> None:
    section("Buoc 3b: Cai dat APK/XAPK trong thu muc apks/ & Mo Shopee VN")
    apks_dir = next((d for d in (SCRIPT_DIR.parent / "apks", SCRIPT_DIR / "apks") if d.exists()), None)
    if not apks_dir:
        warn("Khong tim thay thu muc apks/, bo qua.")
        return

    dev = start_emulator(host.sdk_root)
    abilist = adb(host.sdk_root, ["-s", dev, "shell", "getprop", "ro.product.cpu.abilist"], check=False).stdout.strip()
    is_64 = "arm64-v8a" in abilist

    # Install HideMyEmulator if present
    for hme in sorted(apks_dir.glob("HideMyEmulator*.apk")):
        if install_package_smart(host.sdk_root, dev, hme):
            ok(f"Installed {hme.name}")

    # Pick best Shopee VN package dynamically by device ABI
    shopee_candidates = [
        apks_dir / "Shopee-3.87.12-npatched-v174.xapk",
        apks_dir / ("Shopee_VN_v3.86.40_arm64_AVD.apks" if is_64 else "Shopee_VN_v3.86.40_USB_A02s_armeabi_v7a.apks"),
    ]
    for cand in shopee_candidates:
        if cand.exists():
            if install_package_smart(host.sdk_root, dev, cand):
                ok(f"Installed {cand.name}")
                break

    # Launch Shopee VN
    log("Khoi chay Shopee VN (com.shopee.vn)...")
    adb(host.sdk_root, ["-s", dev, "shell", "monkey", "-p", "com.shopee.vn", "-c", "android.intent.category.LAUNCHER", "1"], check=False)
    time.sleep(3)
    pid = adb(host.sdk_root, ["-s", dev, "shell", "pidof", "com.shopee.vn"], check=False).stdout.strip()
    if pid:
        ok(f"Shopee VN dang chay (PID={pid})")
    else:
        warn("Chua thay PID com.shopee.vn; kiem tra man hinh emulator.")


def flow_verify(host: HostProfile) -> None:
    section("Buoc 4: Kiem chung trang thai thiet bi")
    dev = pick_device(host.sdk_root)
    model = adb(host.sdk_root, ["-s", dev, "shell", "getprop", "ro.product.model"], check=False).stdout.strip()
    sdk_v = adb(host.sdk_root, ["-s", dev, "shell", "getprop", "ro.build.version.sdk"], check=False).stdout.strip()
    print(f"  Device : {dev}  Model: {model}  SDK: {sdk_v}")
    print(f"  Rooted : {'YES' if is_rooted(host.sdk_root, dev) else 'NO'}")
    pkgs = adb(host.sdk_root, ["-s", dev, "shell", "pm", "list", "packages"], check=False).stdout
    for p, label in [
        ("com.shopee.vn", "Shopee VN"),
        ("com.shopee.id", "Shopee ID"),
        ("id.reverser.modmenu", "modmenu"),
        ("id.reverser.gmsfix", "gmsfix"),
        ("com.topjohnwu.magisk", "Magisk Manager"),
    ]:
        print(f"  {label:16s}: {'OK' if p in pkgs else 'MISSING'}")


def flow_auto_all(sysimg: str) -> None:
    host = probe_host()
    checks = print_gap_analysis(host, sysimg)
    if not checks["disk_ok"]:
        warn(f"Dung luong o dia thap ({host.free_disk_gb:.1f} GB < 6 GB khuyen nghi).")
    flow_sdk(host, sysimg)
    host = probe_host()
    flow_avd(host, sysimg)
    flow_install_stack(host)
    flow_install_local_apks(host)
    flow_verify(host)


def interactive_menu(sysimg: str) -> None:
    while True:
        host = probe_host()
        section("Unified Emulator Setup Menu")
        print(f"  PC: {host.os_name}/{host.arch} · RAM {host.total_ram_mb} MB · SDK: {host.sdk_root}")
        print("  1. Auto Setup All (Check thieu -> Tai -> Cai tuan tu)")
        print("  2. Check moi truong & thieu sot (--check)")
        print("  3. Setup SDK & System Image")
        print("  4. Tao / Kiem tra AVD")
        print("  5. Cai Stack (Magisk + Shopee + modmenu + gmsfix)")
        print("  6. Verify thiet bi dang chay")
        print("  8. Reset checkpoint")
        print("  0. Thoat")
        choice = input("\nChon (0-8): ").strip()
        if choice == "0":
            break
        elif choice == "1":
            flow_auto_all(sysimg)
        elif choice == "2":
            print_gap_analysis(host, sysimg)
        elif choice == "3":
            flow_sdk(host, sysimg)
        elif choice == "4":
            flow_avd(host, sysimg)
        elif choice == "5":
            flow_install_stack(host)
        elif choice == "6":
            flow_verify(host)
        elif choice == "8":
            if STATE_FILE.exists():
                STATE_FILE.unlink()
            ok("Checkpoint reset.")


def main() -> None:
    ap = argparse.ArgumentParser(description="Portable Smart Android Emulator Setup Tool")
    ap.add_argument("--auto", action="store_true", help="Auto-detect missing components and setup sequentially")
    ap.add_argument("--check", action="store_true", help="Only inspect PC hardware, SDK, AVD and missing items")
    ap.add_argument("--verify", action="store_true", help="Verify running emulator state")
    ap.add_argument("--sysimg", default=DEFAULT_SYSIMG, help="System image package ID")
    args = ap.parse_args()

    if args.check:
        host = probe_host()
        print_gap_analysis(host, args.sysimg)
        return
    if args.verify:
        host = probe_host()
        flow_verify(host)
        return
    if args.auto:
        flow_auto_all(args.sysimg)
        return
    interactive_menu(args.sysimg)


if __name__ == "__main__":
    main()

