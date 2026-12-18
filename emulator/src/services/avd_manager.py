"""AVD lifecycle, GPU config.ini / advancedFeatures.ini, and snapshot manager."""
from __future__ import annotations

from pathlib import Path
from typing import Any

from ..core.adb_client import AdbClient, CommandResult
from ..core.config_loader import ChipsetProfile, ConfigLoader


class AvdManager:
    def __init__(self, loader: ConfigLoader, adb: AdbClient):
        self.loader = loader
        self.adb = adb
        self.defaults: dict[str, Any] = loader.settings["avd_defaults"]

    def resolve_gpu_mode(self, recommended_host_mode: str | None = None) -> str:
        """Prefer discrete host GPU (e.g. RTX 3050) for 60 FPS smoothness when available."""
        configured = str(self.defaults.get("gpu_mode", "angle_indirect"))
        if recommended_host_mode == "host" and self.defaults.get("prefer_discrete_host_gpu", True):
            return "host"
        return configured

    def build_config_ini_patch(self, profile: ChipsetProfile, gpu_mode: str | None = None) -> dict[str, str]:
        return {
            "hw.gpu.enabled": "yes",
            "hw.gpu.mode": gpu_mode or self.defaults["gpu_mode"],
            "hw.ramSize": str(self.defaults["ram_mb"]),
            "hw.cpu.ncore": str(min(int(profile.cpu.get("cores", 4)), int(self.defaults["cpu_cores"]))),
            "hw.sensors.orientation": "yes",
            "hw.sensors.proximity": "yes",
            "hw.accelerometer": "yes",
            "hw.gyroscope": "yes",
            "hw.camera.back": str(self.defaults["camera_back"]),
            "hw.camera.front": str(self.defaults["camera_front"]),
            "disk.dataPartition.size": str(self.defaults["data_partition_size"]),
        }

    def apply_ini_patch(self, ini_path: Path, updates: dict[str, str]) -> Path:
        existing: dict[str, str] = {}
        if ini_path.exists():
            for line in ini_path.read_text(encoding="utf-8", errors="ignore").splitlines():
                if "=" in line and not line.strip().startswith("#"):
                    k, v = line.split("=", 1)
                    existing[k.strip()] = v.strip()
        existing.update(updates)
        ini_path.parent.mkdir(parents=True, exist_ok=True)
        ini_path.write_text("\n".join(f"{k}={v}" for k, v in existing.items()) + "\n", encoding="utf-8")
        return ini_path

    def write_advanced_features(self, android_home_dir: Path) -> Path:
        adv_path = android_home_dir / "advancedFeatures.ini"
        return self.apply_ini_patch(adv_path, self.defaults["advanced_features"])

    def build_launch_command(
        self,
        emulator_exe: str,
        avd_name: str,
        kernel_path: str | None = None,
        gpu_mode: str | None = None,
        camera_back: str | None = None,
        headless: bool = False,
        snapshot: str | None = None,
        proxy: str | None = None,
        cold_boot: bool = False,
    ) -> list[str]:
        cmd = [
            emulator_exe,
            "-avd", avd_name,
            "-gpu", gpu_mode or self.defaults["gpu_mode"],
            "-camera-back", camera_back or self.defaults["camera_back"],
            "-camera-front", self.defaults["camera_front"],
            "-no-audio",
            "-no-metrics",
        ]
        if kernel_path:
            cmd += ["-kernel", kernel_path]
        if headless:
            cmd.append("-no-window")
        if snapshot:
            cmd += ["-snapshot", snapshot]
        elif cold_boot:
            cmd.append("-no-snapshot-load")
        if proxy:
            cmd += ["-http-proxy", proxy]
        return cmd

    def save_snapshot(self, serial: str, name: str) -> CommandResult:
        return self.adb.emu(serial, "avd", "snapshot", "save", name)

    def load_snapshot(self, serial: str, name: str) -> CommandResult:
        return self.adb.emu(serial, "avd", "snapshot", "load", name)

