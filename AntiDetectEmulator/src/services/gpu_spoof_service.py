"""Guest Mobile GPU Spoofing Service (HAL rename + OpenGL ES / Vulkan Hook Config + ANGLE)."""
from __future__ import annotations

import json
import tempfile
from pathlib import Path
from typing import Any

from ..core.adb_client import AdbClient
from ..core.config_loader import ChipsetProfile, ConfigLoader


class GpuSpoofService:
    """Configures Guest Android Mobile GPU identity (Adreno / Mali / Xclipse) independent of PC Host GPU."""

    def __init__(self, loader: ConfigLoader, adb: AdbClient):
        self.loader = loader
        self.adb = adb
        self.vendor_cfg_path = loader.project_root / "config" / "gpu_vendors.json"
        self.vendor_cfg = json.loads(self.vendor_cfg_path.read_text(encoding="utf-8"))

    def _family_spec(self, profile: ChipsetProfile) -> dict[str, Any]:
        defaults = self.vendor_cfg["chipset_gpu_defaults"]
        if profile.chipset_family not in defaults:
            raise ValueError(f"Unsupported chipset_family for GPU spoofing: {profile.chipset_family}")
        return defaults[profile.chipset_family]

    def build_runtime_gpu_config(self, profile: ChipsetProfile) -> dict[str, Any]:
        """Build dynamic JSON read by native Zygisk OpenGL ES / Vulkan hook (Zero Hardcoding)."""
        spec = self._family_spec(profile)
        renderer = profile.gpu["gl_renderer"]
        device_id = self.vendor_cfg["renderer_device_ids"].get(renderer, 117506048)
        return {
            "profile_id": profile.profile_id,
            "chipset_family": profile.chipset_family,
            "gl_vendor": profile.gpu["gl_vendor"],
            "gl_renderer": renderer,
            "gl_version": profile.gpu["gl_version"],
            "glsl_version": spec["glsl_version"],
            "vulkan_vendor_id": int(spec["vulkan_vendor_id"]),
            "vulkan_vendor_hex": spec["vulkan_vendor_hex"],
            "vulkan_device_id": int(device_id),
            "vulkan_device_type": int(spec["vulkan_device_type"]),
            "vulkan_device_name": renderer,
            "egl_variant": spec["egl_variant"],
            "vulkan_variant": spec["vulkan_variant"],
        }

    def build_hal_rename_script(self, profile: ChipsetProfile) -> str:
        """Generate KernelSU/Magisk post-fs-data script to replace ranchu/emulation HAL names in /proc/self/maps."""
        spec = self._family_spec(profile)
        egl_var = spec["egl_variant"]
        vk_var = spec["vulkan_variant"]
        return "\n".join([
            "#!/system/bin/sh",
            f"# Auto-generated Mobile GPU HAL rename for {profile.profile_id} ({profile.gpu['gl_renderer']})",
            "MODDIR=${0%/*}",
            "mkdir -p \"$MODDIR/system/vendor/lib64/hw\" \"$MODDIR/system/vendor/lib64/egl\"",
            "mkdir -p \"$MODDIR/system/vendor/lib/hw\" \"$MODDIR/system/vendor/lib/egl\"",
            f"[ -f /vendor/lib64/hw/vulkan.ranchu.so ] && cp -f /vendor/lib64/hw/vulkan.ranchu.so \"$MODDIR/system/vendor/lib64/hw/vulkan.{vk_var}.so\"",
            f"[ -f /vendor/lib/hw/vulkan.ranchu.so ] && cp -f /vendor/lib/hw/vulkan.ranchu.so \"$MODDIR/system/vendor/lib/hw/vulkan.{vk_var}.so\"",
            "for lib in libEGL libGLESv1_CM libGLESv2; do",
            f"  [ -f /vendor/lib64/egl/${{lib}}_emulation.so ] && cp -f /vendor/lib64/egl/${{lib}}_emulation.so \"$MODDIR/system/vendor/lib64/egl/${{lib}}_{egl_var}.so\"",
            f"  [ -f /vendor/lib/egl/${{lib}}_emulation.so ] && cp -f /vendor/lib/egl/${{lib}}_emulation.so \"$MODDIR/system/vendor/lib/egl/${{lib}}_{egl_var}.so\"",
            "done",
            f"resetprop ro.hardware.vulkan '{vk_var}'",
            f"resetprop ro.boot.hardware.vulkan '{vk_var}'",
            f"resetprop ro.hardware.egl '{egl_var}'",
            "resetprop --delete ro.hardware.gralloc",
            "",
        ])

    def build_angle_override_commands(
        self,
        profile: ChipsetProfile,
        target_packages: list[str] | None = None,
    ) -> list[str]:
        """Per-app ANGLE driver override + coherent GL 3.1 strings (fallback when Zygisk native hook is off)."""
        spec = self._family_spec(profile)
        pkgs = target_packages or self.vendor_cfg.get("default_angle_packages", [])
        pkg_csv = ",".join(pkgs)
        vals_csv = ",".join("angle" for _ in pkgs)
        return [
            f"settings put global angle_gl_driver_selection_pkgs '{pkg_csv}'",
            f"settings put global angle_gl_driver_selection_values '{vals_csv}'",
            f"resetprop debug.angle.gl_vendor '{profile.gpu['gl_vendor']}'",
            f"resetprop debug.angle.gl_renderer '{profile.gpu['gl_renderer']}'",
            f"resetprop debug.angle.gl_version '{spec['angle_gl_version']}'",
        ]

    def apply_to_device(
        self,
        serial: str,
        profile: ChipsetProfile,
        target_packages: list[str] | None = None,
        enable_angle_fallback: bool = True,
    ) -> dict[str, Any]:
        """Push dynamic GPU JSON config to emulator and verify applied properties (SC-12.10)."""
        gpu_cfg = self.build_runtime_gpu_config(profile)
        remote_path = self.vendor_cfg["runtime_config_device_path"]

        with tempfile.TemporaryDirectory() as td:
            local_json = Path(td) / "antidetect_gpu.json"
            local_json.write_text(json.dumps(gpu_cfg, indent=2), encoding="utf-8")
            push_res = self.adb.run("-s", serial, "push", str(local_json), remote_path)

        self.adb.shell(serial, f"chmod 644 {remote_path}", as_root=True)

        applied_angle = 0
        if enable_angle_fallback:
            for cmd in self.build_angle_override_commands(profile, target_packages):
                r = self.adb.shell(serial, cmd, as_root=True)
                if r.ok:
                    applied_angle += 1

        verify_cat = self.adb.shell(serial, f"cat {remote_path}")
        verified = verify_cat.ok and profile.gpu["gl_renderer"] in verify_cat.stdout

        return {
            "serial": serial,
            "profile_id": profile.profile_id,
            "guest_mobile_gpu": gpu_cfg,
            "remote_config_path": remote_path,
            "push_ok": push_res.ok,
            "angle_commands_ok": applied_angle,
            "gpu_config_verified": verified,
        }

