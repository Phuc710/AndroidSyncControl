"""Phase 7 — Idempotent, authorized application installer."""

from __future__ import annotations

from dataclasses import dataclass
from pathlib import Path
from typing import Any, Dict, List, Optional
import zipfile

from adb.controller import AdbController, AdbError


class AppInstallError(RuntimeError):
    def __init__(self, code: str, message: str) -> None:
        super().__init__(message)
        self.code = code


@dataclass
class AppManifestEntry:
    name: str
    package: str
    source: str
    required: bool = True
    launch_after_install: bool = True
    expected_version_code: Optional[str] = None


class AppInstaller:
    """Installs authorized local APKs idempotently with ABI & version checks."""

    def __init__(self, adb: AdbController) -> None:
        self.adb = adb

    def inspect_apk_abis(self, apk_path: Path) -> List[str]:
        if not apk_path.exists() or not apk_path.is_file():
            raise AppInstallError("APK_NOT_FOUND", f"APK not found: {apk_path}")
        try:
            with zipfile.ZipFile(apk_path, "r") as zf:
                abis = sorted(
                    {
                        n.split("/")[1]
                        for n in zf.namelist()
                        if n.startswith("lib/") and n.count("/") >= 2
                    }
                )
            return abis
        except zipfile.BadZipFile as exc:
            raise AppInstallError("INVALID_APK", f"Corrupt APK archive: {exc}")

    def installed_version_code(self, serial: str, package: str) -> Optional[str]:
        try:
            out = self.adb.shell(serial, f"dumpsys package {package}")
        except AdbError:
            return None
        if f"Package [{package}]" not in out and "versionCode=" not in out:
            return None
        for token in out.split():
            if token.startswith("versionCode="):
                return token.split("=", 1)[1].strip()
        return None

    def install(
        self,
        serial: str,
        entry: AppManifestEntry,
        *,
        guest_abis: List[str],
    ) -> Dict[str, Any]:
        apk_path = Path(entry.source)
        apk_abis = self.inspect_apk_abis(apk_path)
        if apk_abis and guest_abis and not any(a in guest_abis for a in apk_abis):
            raise AppInstallError(
                "ABI_INCOMPATIBLE",
                f"APK ABIs {apk_abis} incompatible with guest ABIs {guest_abis}",
            )

        existing_ver = self.installed_version_code(serial, entry.package)
        if existing_ver and entry.expected_version_code and existing_ver == entry.expected_version_code:
            return {
                "name": entry.name,
                "package": entry.package,
                "status": "SKIPPED",
                "reason": f"Exact versionCode={existing_ver} already installed",
                "version_code": existing_ver,
            }

        rc, out, err = self.adb.run_scoped(serial, ["install", "-r", str(apk_path)], timeout=120)
        combined = f"{out}\n{err}".strip()
        if rc != 0 or "Success" not in combined:
            raise AppInstallError("PM_INSTALL_FAILED", combined)

        pm_check = self.adb.shell(serial, f"pm path {entry.package}")
        if "package:" not in pm_check:
            raise AppInstallError("POST_INSTALL_MISSING", f"{entry.package} missing after install")

        return {
            "name": entry.name,
            "package": entry.package,
            "status": "INSTALLED",
            "version_code": self.installed_version_code(serial, entry.package),
        }

