"""Virtual Camera (VCam) manager: OBS Virtual Camera webcam discovery & LSPosed MP4 push."""
from __future__ import annotations

import subprocess
from pathlib import Path
from typing import Any

from ..core.adb_client import AdbClient, CommandResult
from ..core.config_loader import ChipsetProfile


class VCamManager:
    def __init__(self, adb: AdbClient):
        self.adb = adb

    @staticmethod
    def list_emulator_webcams(emulator_exe: str, avd_name: str) -> list[str]:
        try:
            proc = subprocess.run(
                [emulator_exe, "-avd", avd_name, "-webcam-list"],
                capture_output=True,
                text=True,
                timeout=15,
            )
            return [l.strip() for l in proc.stdout.splitlines() if "webcam" in l.lower() or "obs" in l.lower()]
        except Exception:
            return []

    @staticmethod
    def select_obs_webcam(webcam_lines: list[str], fallback: str = "webcam0") -> str:
        for line in webcam_lines:
            if "obs" in line.lower():
                token = line.split("'")[1] if "'" in line else line.split()[0]
                if token.startswith("webcam"):
                    return token
        return fallback

    def push_virtual_mp4(self, serial: str, local_mp4: Path | str, remote_path: str = "/sdcard/DCIM/Camera1/virtual.mp4") -> CommandResult:
        mp4 = Path(local_mp4)
        if not mp4.exists():
            return CommandResult(2, "", f"Video file not found: {mp4}")
        self.adb.shell(serial, "mkdir -p /sdcard/DCIM/Camera1")
        return self.adb.push(serial, mp4, remote_path)

    @staticmethod
    def describe_camera_spec(profile: ChipsetProfile) -> dict[str, Any]:
        return {
            "profile_id": profile.profile_id,
            "back_resolution": profile.camera.get("back_resolution", "1920x1080"),
            "front_resolution": profile.camera.get("front_resolution", "1280x720"),
            "fps": profile.camera.get("fps", 30),
            "source": profile.camera.get("source", "obs_virtual_camera"),
        }

