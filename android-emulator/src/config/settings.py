"""Configuration models, defaults, and profile loading."""

from __future__ import annotations

from dataclasses import dataclass
import json
from pathlib import Path
from typing import Any, Dict

DEFAULT_CONFIG: Dict[str, Any] = {
    "schema_version": 1,
    "default_profile": "standard",
    "host_reserve_ram_mb": 1536,
    "qemu_overhead_ram_mb": 512,
    "min_disk_gb": 10.0,
    "estimated_sdk_install_gb": 4.5,
    "console_port_start": 5554,
    "console_port_end": 5584,
    "timeouts": {
        "connect_sec": 15,
        "read_sec": 120,
        "boot_sec": 180,
        "adb_sec": 30,
        "apk_install_sec": 120,
        "shutdown_sec": 20,
    },
    "retry": {
        "max_attempts": 3,
        "initial_delay_sec": 1.0,
        "backoff_factor": 2.0,
        "max_delay_sec": 15.0,
    },
    "sdk_endpoints": {
        "windows": "https://dl.google.com/android/repository/commandlinetools-win-11076708_latest.zip",
        "linux": "https://dl.google.com/android/repository/commandlinetools-linux-11076708_latest.zip",
        "darwin_x86_64": "https://dl.google.com/android/repository/commandlinetools-mac-11076708_latest.zip",
        "darwin_arm64": "https://dl.google.com/android/repository/commandlinetools-mac-11076708_latest.zip",
    },
}

PROFILE_MAP = {
    "light": "LIGHT",
    "standard": "AppQA_API34",
    "performance": "PERFORMANCE",
    "aosp": "AOSP_DEVELOPMENT",
}


@dataclass
class AvdProfile:
    name: str
    tier: str
    purpose: str
    device_profile: str
    api_level: int
    tag: str
    abi: str
    ram_mb: int
    vcpu: int
    vm_heap_mb: int
    data_partition_mb: int
    display_width: int
    display_height: int
    display_density: int
    gpu_mode: str
    audio: bool = False
    keyboard: bool = True
    snapshot: bool = True
    camera: bool = False
    network: str = "standard"
    play_store: bool = False

    def resolved_abi(self, host_arch: str) -> str:
        if self.abi != "auto":
            return self.abi
        return "arm64-v8a" if host_arch == "arm64" else "x86_64"

    def system_image_package(self, host_arch: str) -> str:
        return f"system-images;android-{self.api_level};{self.tag};{self.resolved_abi(host_arch)}"

    def platform_package(self) -> str:
        return f"platforms;android-{self.api_level}"


def load_profile(profiles_dir: Path, profile_key: str) -> AvdProfile:
    filename = PROFILE_MAP.get(profile_key.lower(), profile_key)
    path = Path(profiles_dir) / f"{filename}.json"
    if not path.exists():
        raise FileNotFoundError(f"AVD profile not found: {path}")
    data = json.loads(path.read_text(encoding="utf-8"))
    return AvdProfile(**data)

