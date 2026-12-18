"""Automated 14-Gate Local QA Verifier (SC-11/SC-12: Real State & Quantitative Physics Checks)."""
from __future__ import annotations

import math
import re
import statistics
import time
from dataclasses import dataclass, asdict
from typing import Any, Sequence

from ..core.adb_client import AdbClient
from ..core.config_loader import ConfigLoader
from .sensor_battery_daemon import MotionSample, compute_ocv_voltage_mv


@dataclass(frozen=True)
class CheckItem:
    code: str
    passed: bool
    observed: str
    expected: str


@dataclass
class VerificationReport:
    serial: str
    checks: list[CheckItem]

    @property
    def all_passed(self) -> bool:
        return bool(self.checks) and all(c.passed for c in self.checks)

    def to_dict(self) -> dict[str, Any]:
        return {
            "serial": self.serial,
            "all_passed": self.all_passed,
            "passed_count": sum(1 for c in self.checks if c.passed),
            "total_count": len(self.checks),
            "checks": [asdict(c) for c in self.checks],
        }


class QaVerifier:
    def __init__(self, loader: ConfigLoader, adb: AdbClient):
        self.loader = loader
        self.adb = adb
        self.forbidden = [s.lower() for s in loader.settings["antidetect"]["forbidden_strings"]]

    def _has_forbidden(self, text: str) -> list[str]:
        low = text.lower()
        return [w for w in self.forbidden if w in low]

    @staticmethod
    def _vec_norm(v: tuple[float, float, float]) -> float:
        return math.sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2])

    @classmethod
    def validate_motion_series(cls, samples: Sequence[MotionSample]) -> CheckItem:
        """Quantitative time-series validator for 6-DOF motion (N >= 10 samples)."""
        n = len(samples)
        if n < 10:
            return CheckItem(
                "QA-MOTION-TIMESERIES",
                False,
                f"n={n} (<10 samples)",
                "N>=10 samples, |a| in [9.40,10.20], std in (0.002,0.60), max_da<1.5, |m| in [35,52]",
            )

        a_norms = [cls._vec_norm(s.accel) for s in samples]
        mean_a = statistics.fmean(a_norms)
        std_a = statistics.pstdev(a_norms)
        max_da = max(
            cls._vec_norm((
                samples[i].accel[0] - samples[i - 1].accel[0],
                samples[i].accel[1] - samples[i - 1].accel[1],
                samples[i].accel[2] - samples[i - 1].accel[2],
            ))
            for i in range(1, n)
        )
        gyro_norms = [cls._vec_norm(s.gyro) for s in samples]
        gyro_std = statistics.pstdev(gyro_norms)
        mag_norms = [cls._vec_norm(s.magnetic) for s in samples]
        mean_m = statistics.fmean(mag_norms)

        ok = (
            (9.40 <= mean_a <= 10.20)
            and (0.002 < std_a < 0.60)
            and (max_da < 1.50)
            and (gyro_std > 0.0)
            and (35.0 <= mean_m <= 52.0)
        )
        obs = f"n={n}, |a|={mean_a:.3f}±{std_a:.4f}, max_da={max_da:.3f}, gyro_std={gyro_std:.5f}, |m|={mean_m:.2f}uT"
        return CheckItem(
            "QA-MOTION-TIMESERIES",
            ok,
            obs,
            "N>=10, |a| in [9.40,10.20], std in (0.002,0.60), max_da<1.5, gyro_std>0, |m| in [35,52]",
        )

    @staticmethod
    def _parse_emu_vec(raw: str) -> tuple[float, float, float] | None:
        nums = re.findall(r"-?\d+(?:\.\d+)?", raw)
        if len(nums) >= 3:
            return (float(nums[0]), float(nums[1]), float(nums[2]))
        return None

    def _collect_live_motion_samples(self, serial: str, count: int = 10, interval_sec: float = 0.25) -> list[MotionSample]:
        samples: list[MotionSample] = []
        for idx in range(count):
            a_raw = self.adb.emu(serial, "sensor", "get", "acceleration").stdout
            g_raw = self.adb.emu(serial, "sensor", "get", "gyroscope").stdout
            m_raw = self.adb.emu(serial, "sensor", "get", "magnetic-field").stdout
            a_vec = self._parse_emu_vec(a_raw)
            g_vec = self._parse_emu_vec(g_raw)
            m_vec = self._parse_emu_vec(m_raw)
            if a_vec and g_vec and m_vec:
                samples.append(MotionSample(a_vec, g_vec, m_vec, 200.0, 5.0, 1013.0, "LIVE"))
            if idx + 1 < count and interval_sec > 0:
                time.sleep(interval_sec)
        return samples

    def _check_battery_physics(self, serial: str) -> CheckItem:
        raw = self.adb.shell(serial, "dumpsys battery 2>/dev/null").stdout
        m_lvl = re.search(r"level:\s*(\d+)", raw)
        m_volt = re.search(r"voltage:\s*(\d+)", raw)
        m_temp = re.search(r"temperature:\s*(\d+)", raw)
        m_usb = re.search(r"USB powered:\s*(true|false)", raw, re.IGNORECASE)
        m_stat = re.search(r"status:\s*(\d+)", raw)
        if not (m_lvl and m_volt and m_temp):
            return CheckItem("QA-BATTERY-PHYSICS", False, "UNAVAILABLE", "level, voltage within ±35mV OCV, temp 30-39C, usb=false")

        level = int(m_lvl.group(1))
        voltage = int(m_volt.group(1))
        temp_c = int(m_temp.group(1)) / 10.0
        usb_powered = bool(m_usb and m_usb.group(1).lower() == "true")
        charging = bool(m_stat and int(m_stat.group(1)) == 2)
        expected_v = compute_ocv_voltage_mv(level, charging=charging)
        volt_err = abs(voltage - expected_v)

        ok = (1 <= level <= 100) and (volt_err <= 35) and (30.0 <= temp_c <= 39.0) and (charging or not usb_powered)
        obs = f"level={level}%, V={voltage}mV (ocv={expected_v}mV, err={volt_err}mV), T={temp_c:.1f}C, usb={usb_powered}"
        return CheckItem("QA-BATTERY-PHYSICS", ok, obs, "V within ±35mV OCV, T in [30.0,39.0]C, usb=false when discharging")

    def run_all(
        self,
        serial: str,
        motion_samples: Sequence[MotionSample] | None = None,
        sample_interval_sec: float = 0.25,
    ) -> VerificationReport:
        checks: list[CheckItem] = []

        # QA-01: SELinux Enforcing
        se = self.adb.shell(serial, "getenforce").stdout.strip()
        checks.append(CheckItem("QA-SELINUX", se == "Enforcing", se or "UNKNOWN", "Enforcing"))

        # QA-02: No emulator strings in model/fingerprint/hardware
        props_blob = " | ".join([
            self.adb.getprop(serial, "ro.product.model"),
            self.adb.getprop(serial, "ro.build.fingerprint"),
            self.adb.getprop(serial, "ro.hardware"),
            self.adb.getprop(serial, "ro.boot.hardware"),
        ])
        leaked_props = self._has_forbidden(props_blob)
        checks.append(CheckItem("QA-PROPS", len(leaked_props) == 0 and bool(props_blob.strip(" |")), props_blob, "No forbidden emulator strings"))

        # QA-03: Anti-emulator kernel/debug/release-keys properties (qemu keys MUST be deleted/empty)
        qemu_k = self.adb.getprop(serial, "ro.kernel.qemu").strip()
        qemu_b = self.adb.getprop(serial, "ro.boot.qemu").strip()
        dbg = self.adb.getprop(serial, "ro.debuggable").strip()
        tags = self.adb.getprop(serial, "ro.build.tags").strip()
        qemu_props_ok = (qemu_k == "") and (qemu_b == "") and (dbg == "0") and (tags == "release-keys")
        checks.append(CheckItem(
            "QA-QEMU-PROPS",
            qemu_props_ok,
            f"qemu={qemu_k or 'deleted'}/{qemu_b or 'deleted'}, debuggable={dbg or 'unset'}, tags={tags or 'unset'}",
            "qemu=deleted, debuggable=0, tags=release-keys",
        ))

        # QA-04: Verified Boot & Locked Bootloader state
        vboot = self.adb.getprop(serial, "ro.boot.verifiedbootstate").strip()
        locked = self.adb.getprop(serial, "ro.boot.flash.locked").strip()
        checks.append(CheckItem(
            "QA-BOOT-VERIFIED",
            vboot == "green" and locked == "1",
            f"verifiedbootstate={vboot or 'unset'}, flash.locked={locked or 'unset'}",
            "verifiedbootstate=green, flash.locked=1",
        ))

        # QA-05: uname clean
        uname = self.adb.shell(serial, "uname -a").stdout.strip()
        leaked_uname = self._has_forbidden(uname)
        checks.append(CheckItem("QA-UNAME", len(leaked_uname) == 0 and bool(uname), uname, "No goldfish/ranchu/emulator in uname"))

        # QA-06: cpufreq > 0 (fixes 0 MHz in CPU-Z)
        freq = self.adb.shell(serial, "cat /sys/devices/system/cpu/cpu0/cpufreq/scaling_cur_freq 2>/dev/null").stdout.strip()
        freq_ok = freq.isdigit() and int(freq) > 0
        checks.append(CheckItem("QA-CPUFREQ", freq_ok, freq or "0/MISSING", "Integer kHz > 0"))

        # QA-07: qemu_pipe hidden from unprivileged shell
        qpipe = self.adb.shell(serial, "ls /dev/qemu_pipe 2>&1").stdout.strip()
        checks.append(CheckItem("QA-QEMU-PIPE", "No such file" in qpipe or "Permission denied" in qpipe, qpipe, "Hidden via SUSFS"))

        # QA-08: GPU Renderer & HAL clean of PC GPUs (NVIDIA/AMD/Intel) and emulator renderers
        gles = self.adb.shell(serial, "dumpsys SurfaceFlinger | grep -i 'GLES:' | head -n 1").stdout.strip()
        egl_hw = self.adb.getprop(serial, "ro.hardware.egl").strip()
        vk_hw = self.adb.getprop(serial, "ro.hardware.vulkan").strip()
        gpu_blob = f"{gles} | egl={egl_hw} | vk={vk_hw}"
        gpu_forbidden = [
            s.lower()
            for s in self.loader.settings.get("antidetect", {}).get(
                "forbidden_gpu_strings",
                ["nvidia", "geforce", "rtx", "gtx", "radeon", "amd", "intel", "llvmpipe", "mesa", "swiftshader", "ranchu", "goldfish", "emulator"],
            )
        ]
        gpu_low = gpu_blob.lower()
        leaked_gpu = [w for w in gpu_forbidden if w in gpu_low]
        gpu_ok = bool(gles) and len(leaked_gpu) == 0
        checks.append(CheckItem("QA-GPU-RENDERER", gpu_ok, gpu_blob, "Mobile GPU only (Adreno 610), zero PC GPU/emulator strings"))

        # QA-09: Dynamic native GPU hook config deployed
        gpu_cfg_raw = self.adb.shell(serial, "cat /data/local/tmp/antidetect_gpu.json 2>/dev/null").stdout.strip()
        gpu_cfg_ok = "gl_renderer" in gpu_cfg_raw and len(self._has_forbidden(gpu_cfg_raw)) == 0
        checks.append(CheckItem("QA-GPU-CONFIG", gpu_cfg_ok, "LOADED" if gpu_cfg_ok else (gpu_cfg_raw[:80] or "MISSING"), "Valid antidetect_gpu.json deployed"))

        # QA-10: /proc/cpuinfo clean of hypervisor / QEMU / x86 host CPU vendors
        cpuinfo = self.adb.shell(serial, "cat /proc/cpuinfo 2>/dev/null").stdout
        cpu_low = cpuinfo.lower()
        bad_cpu = [w for w in ("qemu", "hypervisor", "goldfish", "ranchu", "authenticamd", "genuineintel") if w in cpu_low]
        checks.append(CheckItem("QA-CPUINFO", bool(cpuinfo.strip()) and not bad_cpu, "CLEAN_ARM64" if (cpuinfo.strip() and not bad_cpu) else f"LEAK:{bad_cpu or 'EMPTY'}", "No QEMU/hypervisor/x86 vendor in /proc/cpuinfo"))

        # QA-11: ADB stealth (no qemu adb pubkey, usb state != adb, no debug TCP ports listening)
        adb_pub = self.adb.getprop(serial, "ro.boot.qemu.adb.pubkey").strip()
        usb_state = self.adb.getprop(serial, "sys.usb.state").strip().lower()
        tcp_raw = self.adb.shell(serial, "cat /proc/net/tcp /proc/net/tcp6 2>/dev/null").stdout.upper()
        debug_ports = self.loader.settings.get("antidetect", {}).get("adb_debug_ports_hex", ["15B2", "15B3", "13AD", "69A2"])
        leaked_ports = [p for p in debug_ports if f":{p.upper()} " in tcp_raw]
        adb_stealth_ok = (adb_pub == "") and ("adb" not in usb_state) and (len(leaked_ports) == 0)
        checks.append(CheckItem(
            "QA-ADB-STEALTH",
            adb_stealth_ok,
            f"pubkey={'set' if adb_pub else 'deleted'}, usb={usb_state or 'unset'}, tcp_ports={leaked_ports}",
            "pubkey=deleted, usb!=adb, no debug ports in /proc/net/tcp",
        ))

        # QA-12: Realistic cellular carrier (not empty / not AVD default 'Android' or 'T-Mobile')
        carrier = self.adb.getprop(serial, "gsm.sim.operator.alpha").strip()
        carrier_ok = bool(carrier) and carrier.lower() not in ("android", "t-mobile", "fake")
        checks.append(CheckItem("QA-CARRIER", carrier_ok, carrier or "EMPTY", "Real local mobile carrier (e.g. Viettel/VINAPHONE/MobiFone)"))

        # QA-13: Li-ion Battery Physics (level-voltage OCV curve, temperature range, USB off)
        checks.append(self._check_battery_physics(serial))

        # QA-14: 6-DOF Motion Time-Series Physics (N >= 10 samples)
        series = motion_samples if motion_samples is not None else self._collect_live_motion_samples(
            serial, count=10, interval_sec=sample_interval_sec
        )
        checks.append(self.validate_motion_series(series))

        return VerificationReport(serial=serial, checks=checks)

