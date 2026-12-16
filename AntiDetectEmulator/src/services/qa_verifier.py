"""Automated Anti-Detect QA Gate (SC-11/SC-12: Real State Only, No Fake Success)."""
from __future__ import annotations

from dataclasses import dataclass, asdict
from typing import Any

from ..core.adb_client import AdbClient
from ..core.config_loader import ConfigLoader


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

    def run_all(self, serial: str) -> VerificationReport:
        checks: list[CheckItem] = []

        # QA-01: SELinux Enforcing
        se = self.adb.shell(serial, "getenforce").stdout.strip()
        checks.append(CheckItem("QA-SELINUX", se == "Enforcing", se or "UNKNOWN", "Enforcing"))

        # QA-02: No emulator strings in model/fingerprint/hardware
        props_blob = " | ".join([
            self.adb.getprop(serial, "ro.product.model"),
            self.adb.getprop(serial, "ro.build.fingerprint"),
            self.adb.getprop(serial, "ro.hardware"),
        ])
        leaked_props = self._has_forbidden(props_blob)
        checks.append(CheckItem("QA-PROPS", len(leaked_props) == 0 and bool(props_blob.strip(" |")), props_blob, "No forbidden emulator strings"))

        # QA-03: uname clean
        uname = self.adb.shell(serial, "uname -a").stdout.strip()
        leaked_uname = self._has_forbidden(uname)
        checks.append(CheckItem("QA-UNAME", len(leaked_uname) == 0 and bool(uname), uname, "No goldfish/ranchu/emulator in uname"))

        # QA-04: cpufreq > 0 (fixes 0 MHz in CPU-Z)
        freq = self.adb.shell(serial, "cat /sys/devices/system/cpu/cpu0/cpufreq/scaling_cur_freq 2>/dev/null").stdout.strip()
        freq_ok = freq.isdigit() and int(freq) > 0
        checks.append(CheckItem("QA-CPUFREQ", freq_ok, freq or "0/MISSING", "Integer kHz > 0"))

        # QA-05: qemu_pipe hidden from unprivileged shell
        qpipe = self.adb.shell(serial, "ls /dev/qemu_pipe 2>&1").stdout.strip()
        checks.append(CheckItem("QA-QEMU-PIPE", "No such file" in qpipe or "Permission denied" in qpipe, qpipe, "Hidden via SUSFS"))

        return VerificationReport(serial=serial, checks=checks)

