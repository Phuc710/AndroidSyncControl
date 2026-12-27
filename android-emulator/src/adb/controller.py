"""Phase 6 — Device-scoped ADB controller and 10-gate readiness verifier."""

from __future__ import annotations

from dataclasses import dataclass
from pathlib import Path
import subprocess
from typing import Any, Callable, Dict, List, Optional, Tuple


class AdbError(RuntimeError):
    def __init__(self, code: str, message: str, *, retryable: bool = False) -> None:
        super().__init__(message)
        self.code = code
        self.retryable = retryable


@dataclass
class ConnectedDevice:
    serial: str
    state: str
    is_emulator: bool
    model: str = ""


class AdbController:
    """Executes strict device-scoped ADB commands and readiness gates."""

    def __init__(
        self,
        adb_exe: Path,
        *,
        run_cmd: Optional[Callable[[List[str], int], Tuple[int, str, str]]] = None,
    ) -> None:
        self.adb_exe = Path(adb_exe)
        self._run = run_cmd or self._default_run

    @staticmethod
    def _default_run(cmd: List[str], timeout: int) -> Tuple[int, str, str]:
        try:
            proc = subprocess.run(cmd, capture_output=True, text=True, timeout=timeout, check=False)
            return proc.returncode, proc.stdout or "", proc.stderr or ""
        except subprocess.TimeoutExpired as exc:
            return -2, "", f"Timeout after {timeout}s: {exc}"
        except (OSError, subprocess.SubprocessError) as exc:
            return -1, "", str(exc)

    def enumerate_devices(self) -> List[ConnectedDevice]:
        rc, out, err = self._run([str(self.adb_exe), "devices", "-l"], 15)
        if rc != 0:
            raise AdbError("ADB_ENUM_FAILED", err or out, retryable=True)
        devices: List[ConnectedDevice] = []
        for line in out.splitlines():
            s = line.strip()
            if not s or s.startswith("List of devices"):
                continue
            parts = s.split()
            if len(parts) < 2:
                continue
            serial, state = parts[0], parts[1]
            model = ""
            for tok in parts[2:]:
                if tok.startswith("model:"):
                    model = tok.split(":", 1)[1]
            devices.append(
                ConnectedDevice(
                    serial=serial,
                    state=state,
                    is_emulator=serial.startswith("emulator-"),
                    model=model,
                )
            )
        return devices

    def device_state(self, serial: str) -> str:
        if not serial or not serial.strip():
            raise AdbError("AMBIGUOUS_TARGET", "Device serial is required.")
        for d in self.enumerate_devices():
            if d.serial == serial:
                return d.state
        return "absent"

    def run_scoped(self, serial: str, args: List[str], *, timeout: int = 30) -> Tuple[int, str, str]:
        if not serial or not serial.strip():
            raise AdbError("AMBIGUOUS_TARGET", "Refusing ambiguous ADB command without serial.")
        rc, out, err = self._run([str(self.adb_exe), "-s", serial] + args, timeout)
        if rc == -2:
            raise AdbError("ADB_TIMEOUT", err, retryable=True)
        low = err.lower()
        if "unauthorized" in low:
            raise AdbError("ADB_UNAUTHORIZED", f"Device {serial} is unauthorized.", retryable=False)
        if "offline" in low:
            raise AdbError("ADB_OFFLINE", f"Device {serial} is offline.", retryable=True)
        return rc, out, err

    def shell(self, serial: str, command: str, *, timeout: int = 30) -> str:
        rc, out, err = self.run_scoped(serial, ["shell", command], timeout=timeout)
        if rc != 0:
            raise AdbError("ADB_SHELL_FAILED", f"{command} -> {err or out}")
        return out.strip()

    def verify_readiness_gates(
        self,
        serial: str,
        *,
        process_alive: bool,
        expected_api: int,
        expected_abi: str,
        min_storage_mb: int = 256,
    ) -> Dict[str, Any]:
        """Evaluates all 10 Android readiness gates before ANDROID_READY."""
        gates: Dict[str, bool] = {
            "1_process_alive": process_alive,
            "2_adb_transport": False,
            "3_device_online": False,
            "4_boot_completed": False,
            "5_package_manager": False,
            "6_activity_manager": False,
            "7_userdata_available": False,
            "8_storage_sufficient": False,
            "9_api_level_match": False,
            "10_abi_match": False,
        }
        if not process_alive:
            return {"passed": False, "gates": gates}

        st = self.device_state(serial)
        gates["2_adb_transport"] = st in ("device", "offline", "unauthorized")
        gates["3_device_online"] = st == "device"
        if st != "device":
            return {"passed": False, "gates": gates}

        try:
            boot1 = self.shell(serial, "getprop sys.boot_completed")
            boot2 = self.shell(serial, "getprop dev.bootcomplete")
            gates["4_boot_completed"] = boot1 == "1" and boot2 == "1"

            pm = self.shell(serial, "pm path android")
            gates["5_package_manager"] = "package:" in pm

            am = self.shell(serial, "service check activity")
            gates["6_activity_manager"] = "found" in am.lower()

            df_out = self.shell(serial, "df -k /data")
            avail_mb = 0
            for line in df_out.splitlines()[1:]:
                cols = line.split()
                if len(cols) >= 4 and cols[3].isdigit():
                    avail_mb = int(cols[3]) // 1024
                    gates["7_userdata_available"] = True
                    break
            gates["8_storage_sufficient"] = avail_mb >= min_storage_mb

            api_str = self.shell(serial, "getprop ro.build.version.sdk")
            gates["9_api_level_match"] = api_str.isdigit() and int(api_str) == expected_api

            abilist = self.shell(serial, "getprop ro.product.cpu.abilist")
            abis = [a.strip() for a in abilist.split(",") if a.strip()]
            gates["10_abi_match"] = expected_abi in abis
        except AdbError:
            pass

        return {"passed": all(gates.values()), "gates": gates}

