"""Cross-platform host, hardware, OS, and virtualization detection."""

from __future__ import annotations

from dataclasses import asdict, dataclass
import ctypes
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import sysconfig
from typing import Callable, Dict, List, Optional, Tuple


def _host_os_name() -> str:
    if sys.platform.startswith("win"):
        return "Windows"
    if sys.platform.startswith("linux"):
        return "Linux"
    if sys.platform == "darwin":
        return "Darwin"
    return sys.platform


def _host_machine() -> str:
    if sys.platform.startswith("win"):
        return os.environ.get("PROCESSOR_ARCHITEW6432") or os.environ.get("PROCESSOR_ARCHITECTURE") or "AMD64"
    if hasattr(os, "uname"):
        return os.uname().machine
    return sysconfig.get_platform().split("-")[-1]


def _default_run(cmd: List[str], timeout: int = 10) -> Tuple[int, str, str]:
    try:
        proc = subprocess.run(cmd, capture_output=True, text=True, timeout=timeout, check=False)
        return proc.returncode, proc.stdout or "", proc.stderr or ""
    except (OSError, subprocess.SubprocessError) as exc:
        return -1, "", str(exc)


@dataclass
class VirtualizationStatus:
    cpu_capable: bool
    firmware_enabled: bool
    backend: str
    runtime_usable: bool
    kvm_accessible: Optional[bool]
    details: str
    remediation: str = ""


@dataclass
class PlatformSnapshot:
    os_name: str
    os_version: str
    cpu_arch: str
    cpu_model: str
    physical_cores: int
    logical_cores: int
    total_ram_mb: int
    available_ram_mb: int
    total_disk_gb: float
    available_disk_gb: float
    gpu_info: List[str]
    user_is_admin: bool
    python_version: str
    java_version: Optional[str]
    detected_sdks: List[str]
    virtualization: VirtualizationStatus

    def to_dict(self) -> Dict[str, object]:
        return asdict(self)


class PlatformDetector:
    """Dynamically detects Windows, Linux, and macOS host capabilities."""

    def __init__(
        self,
        *,
        run_cmd: Callable[[List[str], int], Tuple[int, str, str]] = _default_run,
        target_path: Optional[Path] = None,
    ) -> None:
        self._run = run_cmd
        self._target_path = target_path

    @staticmethod
    def normalize_arch(machine: str) -> str:
        m = (machine or "").strip().lower()
        if m in ("amd64", "x86_64", "x64"):
            return "x86_64"
        if m in ("arm64", "aarch64"):
            return "arm64"
        if m in ("x86", "i386", "i686"):
            return "x86"
        return m or "unknown"

    def _ram_mb(self) -> Tuple[int, int]:
        try:
            import psutil  # type: ignore

            vm = psutil.virtual_memory()
            return int(vm.total // (1024 * 1024)), int(vm.available // (1024 * 1024))
        except ImportError:
            pass
        sys_name = _host_os_name()
        if sys_name == "Windows":
            class MEMSTAT(ctypes.Structure):
                _fields_ = [
                    ("dwLength", ctypes.c_ulong),
                    ("dwMemoryLoad", ctypes.c_ulong),
                    ("ullTotalPhys", ctypes.c_ulonglong),
                    ("ullAvailPhys", ctypes.c_ulonglong),
                    ("ullTotalPageFile", ctypes.c_ulonglong),
                    ("ullAvailPageFile", ctypes.c_ulonglong),
                    ("ullTotalVirtual", ctypes.c_ulonglong),
                    ("ullAvailVirtual", ctypes.c_ulonglong),
                    ("ullAvailExtendedVirtual", ctypes.c_ulonglong),
                ]

            st = MEMSTAT()
            st.dwLength = ctypes.sizeof(MEMSTAT)
            if ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(st)):  # type: ignore[attr-defined]
                return int(st.ullTotalPhys // (1024 * 1024)), int(st.ullAvailPhys // (1024 * 1024))
        elif sys_name == "Linux" and Path("/proc/meminfo").exists():
            vals: Dict[str, int] = {}
            for line in Path("/proc/meminfo").read_text(encoding="utf-8", errors="ignore").splitlines():
                if ":" in line:
                    k, v = line.split(":", 1)
                    num = v.strip().split()[0]
                    if num.isdigit():
                        vals[k.strip()] = int(num)
            return vals.get("MemTotal", 0) // 1024, vals.get("MemAvailable", vals.get("MemFree", 0)) // 1024
        elif sys_name == "Darwin":
            rc, out, _ = self._run(["sysctl", "-n", "hw.memsize"], 5)
            tot = int(out.strip()) // (1024 * 1024) if rc == 0 and out.strip().isdigit() else 0
            return tot, tot // 2
        return 0, 0

    def _cpu(self) -> Tuple[str, str, int, int]:
        arch = self.normalize_arch(_host_machine())
        model = os.environ.get("PROCESSOR_IDENTIFIER", "unknown")
        phys = os.cpu_count() or 1
        logical = os.cpu_count() or 1
        try:
            import psutil  # type: ignore

            phys = psutil.cpu_count(logical=False) or phys
            logical = psutil.cpu_count(logical=True) or logical
        except ImportError:
            pass
        sys_name = _host_os_name()
        if sys_name == "Linux" and Path("/proc/cpuinfo").exists():
            m = re.search(
                r"model name\s*:\s*(.+)",
                Path("/proc/cpuinfo").read_text(encoding="utf-8", errors="ignore"),
            )
            if m:
                model = m.group(1).strip()
        elif sys_name == "Darwin":
            rc, out, _ = self._run(["sysctl", "-n", "machdep.cpu.brand_string"], 5)
            if rc == 0 and out.strip():
                model = out.strip()
        return arch, model, phys, logical

    def _is_admin(self) -> bool:
        if _host_os_name() == "Windows":
            try:
                return bool(ctypes.windll.shell32.IsUserAnAdmin())  # type: ignore[attr-defined]
            except Exception:
                return False
        return hasattr(os, "geteuid") and os.geteuid() == 0  # type: ignore[attr-defined]

    def _gpu(self) -> List[str]:
        sys_name = _host_os_name()
        if sys_name == "Windows":
            rc, out, _ = self._run(
                ["powershell", "-NoProfile", "-Command", "(Get-CimInstance Win32_VideoController).Name"], 8
            )
            return [l.strip() for l in out.splitlines() if l.strip()] if rc == 0 else []
        if sys_name == "Linux":
            rc, out, _ = self._run(["lspci"], 5)
            return [l.strip() for l in out.splitlines() if any(k in l.upper() for k in ("VGA", "3D", "DISPLAY"))] if rc == 0 else []
        if sys_name == "Darwin":
            rc, out, _ = self._run(["system_profiler", "SPDisplaysDataType"], 8)
            return [l.split(":", 1)[1].strip() for l in out.splitlines() if "Chipset Model:" in l] if rc == 0 else []
        return []

    def _java(self) -> Optional[str]:
        rc, out, err = self._run(["java", "-version"], 5)
        txt = f"{out}\n{err}".strip()
        return txt.splitlines()[0].strip() if rc == 0 and txt else None

    def discover_sdks(self) -> List[str]:
        cands: List[Path] = []
        if self._target_path:
            cands.append(self._target_path)
        for key in ("ANDROID_HOME", "ANDROID_SDK_ROOT"):
            if os.environ.get(key):
                cands.append(Path(os.environ[key]))
        sys_name = _host_os_name()
        if sys_name == "Windows":
            if os.environ.get("LOCALAPPDATA"):
                cands.append(Path(os.environ["LOCALAPPDATA"]) / "Android" / "Sdk")
            cands.extend([Path("C:/Android/Sdk"), Path.home() / "Android" / "Sdk"])
        elif sys_name == "Darwin":
            cands.append(Path.home() / "Library" / "Android" / "sdk")
        else:
            cands.extend([Path.home() / "Android" / "Sdk", Path("/opt/android-sdk")])

        found: List[str] = []
        seen = set()
        for p in cands:
            s = str(p.resolve()) if p.exists() else str(p)
            if s in seen:
                continue
            seen.add(s)
            if p.exists() and any((p / d).exists() for d in ("platform-tools", "cmdline-tools", "emulator", "platforms")):
                found.append(s)
        return found

    def _virtualization(self, sdks: List[str]) -> VirtualizationStatus:
        sys_name = _host_os_name()
        for sdk in sdks:
            exe = Path(sdk) / "emulator" / ("emulator.exe" if sys_name == "Windows" else "emulator")
            if exe.exists():
                rc, out, err = self._run([str(exe), "-accel-check"], 10)
                combined = f"{out}\n{err}".strip()
                if rc == 0 and ("usable" in combined.lower() or "installed" in combined.lower()):
                    backend = "AEHD" if "AEHD" in combined else ("WHPX" if "WHPX" in combined else ("KVM" if sys_name == "Linux" else "Hypervisor.Framework"))
                    return VirtualizationStatus(
                        cpu_capable=True,
                        firmware_enabled=True,
                        backend=backend,
                        runtime_usable=True,
                        kvm_accessible=(os.access("/dev/kvm", os.R_OK | os.W_OK) if sys_name == "Linux" else None),
                        details=combined.replace("\r", ""),
                    )

        if sys_name == "Windows":
            rc, out, _ = self._run(
                ["powershell", "-NoProfile", "-Command", "(Get-CimInstance Win32_Processor).VirtualizationFirmwareEnabled"], 8
            )
            fw = "true" in out.lower()
            rc_w, out_w, _ = self._run(
                ["powershell", "-NoProfile", "-Command", "(Get-WindowsOptionalFeature -Online -FeatureName HypervisorPlatform -ErrorAction SilentlyContinue).State"], 8
            )
            whpx = rc_w == 0 and "enabled" in out_w.lower()
            return VirtualizationStatus(
                cpu_capable=fw or whpx,
                firmware_enabled=fw,
                backend="WHPX" if whpx else "WHPX/AEHD",
                runtime_usable=whpx,
                kvm_accessible=None,
                details=f"firmware_vt={fw}, whpx_enabled={whpx}",
                remediation="" if whpx else "Enable Windows Hypervisor Platform (WHPX) or install AEHD.",
            )
        if sys_name == "Linux":
            kvm = Path("/dev/kvm")
            acc = kvm.exists() and os.access(str(kvm), os.R_OK | os.W_OK)
            return VirtualizationStatus(
                cpu_capable=kvm.exists(),
                firmware_enabled=kvm.exists(),
                backend="KVM",
                runtime_usable=acc,
                kvm_accessible=acc,
                details=f"/dev/kvm exists={kvm.exists()} rw={acc}",
                remediation="" if acc else "Ensure KVM module is loaded and user is in 'kvm' group.",
            )
        if sys_name == "Darwin":
            rc, out, _ = self._run(["sysctl", "-n", "kern.hv_support"], 5)
            hv = rc == 0 and out.strip() == "1"
            return VirtualizationStatus(
                cpu_capable=hv,
                firmware_enabled=hv,
                backend="Hypervisor.Framework",
                runtime_usable=hv,
                kvm_accessible=None,
                details=f"kern.hv_support={out.strip() if rc == 0 else 'unavailable'}",
                remediation="" if hv else "macOS Hypervisor.Framework unavailable.",
            )
        return VirtualizationStatus(False, False, "unknown", False, None, f"Unsupported OS: {sys_name}")

    def collect(self) -> PlatformSnapshot:
        arch, model, phys, logical = self._cpu()
        tot_ram, avail_ram = self._ram_mb()
        disk_target = self._target_path if self._target_path and self._target_path.exists() else Path.cwd()
        du = shutil.disk_usage(str(disk_target))
        sdks = self.discover_sdks()
        return PlatformSnapshot(
            os_name=_host_os_name(),
            os_version=sys.getwindowsversion().major.__str__() if sys.platform.startswith("win") else (os.uname().release if hasattr(os, "uname") else sys.platform),
            cpu_arch=arch,
            cpu_model=model,
            physical_cores=phys,
            logical_cores=logical,
            total_ram_mb=tot_ram,
            available_ram_mb=avail_ram,
            total_disk_gb=round(du.total / (1024 ** 3), 2),
            available_disk_gb=round(du.free / (1024 ** 3), 2),
            gpu_info=self._gpu(),
            user_is_admin=self._is_admin(),
            python_version=sys.version.split()[0],
            java_version=self._java(),
            detected_sdks=sdks,
            virtualization=self._virtualization(sdks),
        )

