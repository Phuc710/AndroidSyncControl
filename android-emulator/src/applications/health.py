"""Phase 8 — Automated application health checks."""

from __future__ import annotations

from dataclasses import asdict, dataclass
import time
from typing import Any, Dict, Optional

from adb.controller import AdbController, AdbError


@dataclass
class AppHealthReport:
    app_name: str
    package: str
    installed_version: Optional[str]
    install_result: str
    launch_result: str
    crashed: bool
    duration_sec: float
    failure_reason: Optional[str] = None

    def to_dict(self) -> Dict[str, Any]:
        return asdict(self)


class AppHealthChecker:
    """Runs smoke health checks on installed authorized applications."""

    def __init__(self, adb: AdbController) -> None:
        self.adb = adb

    def check(
        self,
        serial: str,
        app_name: str,
        package: str,
        *,
        install_result: str = "INSTALLED",
        installed_version: Optional[str] = None,
    ) -> AppHealthReport:
        t0 = time.monotonic()
        try:
            pm = self.adb.shell(serial, f"pm path {package}")
            if "package:" not in pm:
                return AppHealthReport(
                    app_name, package, installed_version, install_result, "NOT_INSTALLED", False,
                    round(time.monotonic() - t0, 3), "Package not found in Package Manager",
                )

            enabled = self.adb.shell(serial, f"pm list packages -e {package}")
            if package not in enabled:
                return AppHealthReport(
                    app_name, package, installed_version, install_result, "DISABLED", False,
                    round(time.monotonic() - t0, 3), "Package is disabled",
                )

            self.adb.shell(serial, f"monkey -p {package} -c android.intent.category.LAUNCHER 1")
            pid = self.adb.shell(serial, f"pidof {package}")
            logcat = self.adb.shell(serial, "logcat -d -t 100")
            fatal = "FATAL EXCEPTION" in logcat and package in logcat

            if not pid.strip() or fatal:
                return AppHealthReport(
                    app_name, package, installed_version, install_result, "CRASHED", True,
                    round(time.monotonic() - t0, 3), "Process exited or FATAL EXCEPTION in logcat",
                )

            return AppHealthReport(
                app_name, package, installed_version, install_result, "LAUNCHED", False,
                round(time.monotonic() - t0, 3), None,
            )
        except AdbError as exc:
            return AppHealthReport(
                app_name, package, installed_version, install_result, "ERROR", False,
                round(time.monotonic() - t0, 3), str(exc),
            )

