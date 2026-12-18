"""Android Virtual Device Management Platform — Core Instance Engine & 3-Tier Profile Manager."""
from __future__ import annotations

import json
import os
import re
import subprocess
from dataclasses import dataclass, asdict
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

from ..core.adb_client import AdbClient
from ..core.config_loader import ChipsetProfile, ConfigLoader
from ..core.host_probe import HostProbe
from .avd_manager import AvdManager


BASE_SYSTEM_IMAGE = "system-images;android-34;google_apis_playstore;x86_64"


@dataclass
class AvdInstanceRecord:
    instance_id: str
    avd_name: str
    profile_name: str
    system_image: str
    hardware: dict[str, Any]
    software: dict[str, Any]
    runtime: dict[str, Any]
    created_at: str

    def to_dict(self) -> dict[str, Any]:
        return asdict(self)


class AvdInstanceManager:
    """Manages N independent AVD instances backed by 1 shared Android System Image."""

    def __init__(self, loader: ConfigLoader, adb: AdbClient):
        self.loader = loader
        self.adb = adb
        self.avd_mgr = AvdManager(loader, adb)
        self.avd_home = loader.resolve_path("avd_home")
        self.registry_path = loader.project_root / "runtime" / "instances.json"

    def _load_registry(self) -> dict[str, dict[str, Any]]:
        if not self.registry_path.exists():
            return {}
        try:
            return json.loads(self.registry_path.read_text(encoding="utf-8"))
        except Exception:
            return {}

    def _save_registry(self, data: dict[str, dict[str, Any]]) -> None:
        self.registry_path.parent.mkdir(parents=True, exist_ok=True)
        self.registry_path.write_text(json.dumps(data, indent=2, ensure_ascii=False), encoding="utf-8")

    def list_instances(self) -> list[dict[str, Any]]:
        return list(self._load_registry().values())

    def extract_three_tier_config(self, profile: ChipsetProfile) -> tuple[dict[str, Any], dict[str, Any], dict[str, Any]]:
        """Extract A. Virtual Hardware, B. Software Profile, C. Runtime Config from settings (KR-06)."""
        emu_def = self.loader.settings["avd_defaults"]
        hw = {
            "width": int(emu_def.get("width", 1080)),
            "height": int(emu_def.get("height", 2400)),
            "dpi": int(emu_def.get("dpi", 440)),
            "ram_mb": int(emu_def.get("ram_mb", 4096)),
            "cpu_cores": int(emu_def.get("cpu_cores", 4)),
            "storage_mb": int(emu_def.get("storage_mb", 8192)),
            "orientation": "portrait",
            **profile.raw.get("virtual_hardware", {}),
        }
        sw = {
            "android_version": profile.android_version,
            "api_level": profile.sdk_int,
            "locale": str(emu_def.get("locale", "vi-VN")),
            "timezone": str(emu_def.get("timezone", "Asia/Ho_Chi_Minh")),
            "target_packages": list(emu_def.get("target_packages", ["com.shopee.vn"])),
            **profile.raw.get("software_profile", {}),
        }
        rt = {
            "proxy": "",
            "camera_back": str(emu_def.get("camera_back", "emulated")),
            "camera_front": str(emu_def.get("camera_front", "emulated")),
            "sensor_simulation": True,
            "battery_simulation": True,
            "gpu_host_mode": str(emu_def.get("gpu_mode", "angle_indirect")),
            **profile.raw.get("runtime_config", {}),
        }
        return hw, sw, rt

    def build_instance_ini_patch(self, profile: ChipsetProfile, hw: dict[str, Any], rt: dict[str, Any]) -> dict[str, str]:
        patch = self.avd_mgr.build_config_ini_patch(profile)
        patch.update({
            "hw.lcd.width": str(hw["width"]),
            "hw.lcd.height": str(hw["height"]),
            "hw.lcd.density": str(hw["dpi"]),
            "hw.ramSize": str(hw["ram_mb"]),
            "hw.cpu.ncore": str(hw["cpu_cores"]),
            "disk.dataPartition.size": f"{hw['storage_mb']}M",
            "hw.initialOrientation": str(hw["orientation"]),
            "hw.gpu.mode": str(rt["gpu_host_mode"]),
            "hw.camera.back": str(rt["camera_back"]),
            "hw.camera.front": str(rt["camera_front"]),
        })
        return patch

    def create_instance(
        self,
        instance_id: str,
        profile_name: str,
        overrides: dict[str, Any] | None = None,
    ) -> AvdInstanceRecord:
        """Create an independent AVD instance using the single shared Android 14 System Image."""
        prof = self.loader.load_profile(profile_name)
        hw, sw, rt = self.extract_three_tier_config(prof)
        if overrides:
            hw.update(overrides.get("hardware", {}))
            sw.update(overrides.get("software", {}))
            rt.update(overrides.get("runtime", {}))

        safe_id = re.sub(r"[^A-Za-z0-9_.-]", "_", instance_id)
        avd_name = f"AVD_{safe_id}"
        rep = HostProbe(self.loader).probe()
        if not rep.android_sdk_path:
            raise RuntimeError("Portable Android SDK not found in runtime/android_sdk.")

        avdmanager = Path(rep.android_sdk_path) / "cmdline-tools" / "latest" / "bin" / "avdmanager.bat"
        if not avdmanager.exists():
            raise FileNotFoundError(f"avdmanager.bat not found: {avdmanager}")

        env = os.environ.copy()
        if not env.get("JAVA_HOME"):
            jdk_root = Path(os.environ.get("ProgramFiles", "C:/Program Files")) / "Java"
            if jdk_root.exists():
                jdks = sorted((p for p in jdk_root.iterdir() if p.is_dir()), reverse=True)
                if jdks:
                    env["JAVA_HOME"] = str(jdks[0])
        env["ANDROID_SDK_ROOT"] = rep.android_sdk_path
        env["ANDROID_AVD_HOME"] = str(self.avd_home)
        self.avd_home.mkdir(parents=True, exist_ok=True)

        avd_def = self.loader.settings["avd_defaults"]
        system_image = avd_def.get("system_image", BASE_SYSTEM_IMAGE)
        device_profile = avd_def.get("device_profile", "pixel_7")

        proc = subprocess.run(
            [str(avdmanager), "create", "avd", "-n", avd_name, "-k", system_image, "-d", device_profile, "--force"],
            input="no\n",
            capture_output=True,
            text=True,
            env=env,
            timeout=90,
        )
        if proc.returncode != 0:
            raise RuntimeError(f"avdmanager failed: {proc.stderr or proc.stdout}")

        avd_dir = self.avd_home / f"{avd_name}.avd"
        self.avd_mgr.apply_ini_patch(avd_dir / "config.ini", self.build_instance_ini_patch(prof, hw, rt))
        self.avd_mgr.write_advanced_features(avd_dir)

        rec = AvdInstanceRecord(
            instance_id=safe_id,
            avd_name=avd_name,
            profile_name=profile_name,
            system_image=system_image,
            hardware=hw,
            software=sw,
            runtime=rt,
            created_at=datetime.now(timezone.utc).astimezone().isoformat(),
        )
        reg = self._load_registry()
        reg[safe_id] = rec.to_dict()
        self._save_registry(reg)
        return rec

    def apply_software_and_runtime(self, serial: str, sw: dict[str, Any], rt: dict[str, Any]) -> dict[str, Any]:
        """Apply Tier B (Timezone/Locale) and Tier C (Proxy) to running emulator via ADB."""
        tz = sw.get("timezone", "Asia/Ho_Chi_Minh")
        locale = sw.get("locale", "vi-VN")
        proxy = rt.get("proxy", "").strip()

        cmds = [
            f"setprop persist.sys.timezone '{tz}'",
            f"setprop persist.sys.locale '{locale}'",
            f"settings put global http_proxy '{proxy if proxy else ':0'}'",
        ]
        ok_count = 0
        for c in cmds:
            if self.adb.shell(serial, c, as_root=True).ok or self.adb.shell(serial, c, as_root=False).ok:
                ok_count += 1

        actual_proxy = self.adb.shell(serial, "settings get global http_proxy").stdout.strip()
        return {"timezone": tz, "locale": locale, "proxy_set": actual_proxy, "commands_ok": ok_count}

    def capture_real_device_profile(self, serial: str, save: bool = True) -> dict[str, Any]:
        """Clone real hardware/software/GPU telemetry from a USB-connected physical Android phone."""
        props = [
            "ro.product.model", "ro.product.brand", "ro.product.manufacturer",
            "ro.product.device", "ro.product.board", "ro.hardware", "ro.soc.model",
            "ro.build.version.sdk", "ro.build.version.release", "ro.build.fingerprint",
            "persist.sys.timezone", "persist.sys.locale",
        ]
        vals = {p: self.adb.getprop(serial, p) for p in props}
        if not vals["ro.product.model"]:
            raise RuntimeError(f"Could not read device properties from '{serial}'. Is USB debugging authorized?")

        wm_size = self.adb.shell(serial, "wm size").stdout
        wm_den = self.adb.shell(serial, "wm density").stdout
        m_size = re.search(r"(\d+)x(\d+)", wm_size)
        m_den = re.search(r"(\d+)", wm_den)
        width, height = (int(m_size.group(1)), int(m_size.group(2))) if m_size else (1080, 2400)
        dpi = int(m_den.group(1)) if m_den else 440

        gles_raw = self.adb.shell(serial, "dumpsys SurfaceFlinger | grep -i 'GLES:' | head -n 1").stdout
        gles_parts = [x.strip() for x in gles_raw.replace("GLES:", "").split(",", 2)]
        gl_vendor = gles_parts[0] if len(gles_parts) >= 1 and gles_parts[0] else "Qualcomm"
        gl_renderer = gles_parts[1] if len(gles_parts) >= 2 else "Adreno (TM) 610"
        gl_version = gles_parts[2] if len(gles_parts) >= 3 else "OpenGL ES 3.2"

        hw_val = vals["ro.hardware"].lower()
        family = "Snapdragon" if "qcom" in hw_val else ("MediaTek" if "mt" in hw_val else "Exynos")
        pid = re.sub(r"[^a-z0-9_]", "_", f"real_{vals['ro.product.brand']}_{vals['ro.product.device']}".lower())

        profile = {
            "profile_id": pid,
            "source": f"captured_real_device_{serial}",
            "chipset_family": family,
            "soc_model": vals["ro.soc.model"] or vals["ro.product.board"],
            "soc_marketing": f"{family} {vals['ro.soc.model']}".strip(),
            "brand": vals["ro.product.brand"],
            "manufacturer": vals["ro.product.manufacturer"],
            "model": vals["ro.product.model"],
            "device": vals["ro.product.device"],
            "board": vals["ro.product.board"],
            "hardware": vals["ro.hardware"],
            "android_version": vals["ro.build.version.release"] or "14",
            "sdk_int": int(vals["ro.build.version.sdk"] or 34),
            "build_fingerprint": vals["ro.build.fingerprint"],
            "virtual_hardware": {
                "width": width, "height": height, "dpi": dpi,
                "ram_mb": 2048, "cpu_cores": 4, "storage_mb": 8192, "orientation": "portrait",
            },
            "software_profile": {
                "android_version": vals["ro.build.version.release"] or "14",
                "api_level": int(vals["ro.build.version.sdk"] or 34),
                "locale": vals["persist.sys.locale"] or "vi-VN",
                "timezone": vals["persist.sys.timezone"] or "Asia/Ho_Chi_Minh",
                "target_packages": ["com.shopee.vn"],
            },
            "runtime_config": {
                "proxy": "", "camera_back": "webcam0", "camera_front": "emulated",
                "sensor_simulation": True, "battery_simulation": True, "gpu_host_mode": "host",
            },
            "cpu": {
                "cores": 8,
                "clusters": [
                    {"name": "little", "cpus": [0, 1, 2, 3], "min_khz": 300000, "max_khz": 1900800},
                    {"name": "big", "cpus": [4, 5, 6, 7], "min_khz": 614400, "max_khz": 2803200},
                ],
                "governor": "schedutil",
            },
            "gpu": {"gl_vendor": gl_vendor, "gl_renderer": gl_renderer, "gl_version": gl_version},
            "camera": {"back_resolution": "1920x1080", "front_resolution": "1280x720", "fps": 30, "source": "obs_virtual_camera"},
            "sensor_noise": {"accel_base": [0.04, 9.79, 0.18], "accel_jitter": 0.038, "gyro_jitter": 0.0065},
        }
        if save:
            out_dir = self.loader.resolve_path("profiles_dir") / "generated"
            out_dir.mkdir(parents=True, exist_ok=True)
            out_file = out_dir / f"{pid}.json"
            out_file.write_text(json.dumps(profile, indent=2, ensure_ascii=False), encoding="utf-8")
            profile["_saved_path"] = str(out_file)
        return profile
