"""Phase 3 — Idempotent AVD management with atomic config, backup, drift & rollback."""

from __future__ import annotations

import os
from pathlib import Path
import shutil
import subprocess
from typing import Callable, Dict, List, Optional, Tuple

from config.settings import AvdProfile
from utils.fs import atomic_write_text


class AvdError(RuntimeError):
    def __init__(self, code: str, message: str) -> None:
        super().__init__(message)
        self.code = code


class AvdManager:
    """Creates, validates, updates, lists, and deletes AVDs safely."""

    def __init__(
        self,
        avdmanager_exe: Optional[Path],
        *,
        avd_home: Optional[Path] = None,
        run_cmd: Optional[Callable[[List[str], Optional[str], int], Tuple[int, str, str]]] = None,
    ) -> None:
        self.avdmanager_exe = Path(avdmanager_exe) if avdmanager_exe else None
        self.avd_home = Path(avd_home or os.environ.get("ANDROID_AVD_HOME") or (Path.home() / ".android" / "avd"))
        self._run = run_cmd or self._default_run

    @staticmethod
    def _default_run(cmd: List[str], stdin_text: Optional[str], timeout: int) -> Tuple[int, str, str]:
        try:
            proc = subprocess.run(cmd, input=stdin_text, capture_output=True, text=True, timeout=timeout, check=False)
            return proc.returncode, proc.stdout or "", proc.stderr or ""
        except (OSError, subprocess.SubprocessError) as exc:
            return -1, "", str(exc)

    def avd_dir(self, name: str) -> Path:
        return self.avd_home / f"{name}.avd"

    def avd_ini(self, name: str) -> Path:
        return self.avd_home / f"{name}.ini"

    def config_ini(self, name: str) -> Path:
        return self.avd_dir(name) / "config.ini"

    def exists(self, name: str) -> bool:
        return self.config_ini(name).exists() and self.avd_ini(name).exists()

    def list_avds(self) -> List[str]:
        if not self.avd_home.exists():
            return []
        return sorted(p.stem for p in self.avd_home.glob("*.ini") if self.config_ini(p.stem).exists())

    def read_config(self, name: str) -> Dict[str, str]:
        cfg_path = self.config_ini(name)
        if not cfg_path.exists():
            return {}
        out: Dict[str, str] = {}
        for line in cfg_path.read_text(encoding="utf-8", errors="ignore").splitlines():
            s = line.strip()
            if not s or s.startswith("#") or "=" not in s:
                continue
            k, v = s.split("=", 1)
            out[k.strip()] = v.strip()  # deduplicates keys deterministically
        return out

    def desired_config(self, profile: AvdProfile) -> Dict[str, str]:
        cfg = {
            "hw.cpu.ncore": str(profile.vcpu),
            "hw.ramSize": str(profile.ram_mb),
            "vm.heapSize": str(profile.vm_heap_mb),
            "disk.dataPartition.size": f"{profile.data_partition_mb}M",
            "hw.lcd.width": str(profile.display_width),
            "hw.lcd.height": str(profile.display_height),
            "hw.lcd.density": str(profile.display_density),
            "hw.gpu.enabled": "yes",
            "hw.gpu.mode": profile.gpu_mode,
            "hw.audioInput": "yes" if profile.audio else "no",
            "hw.audioOutput": "yes" if profile.audio else "no",
            "hw.keyboard": "yes" if profile.keyboard else "no",
            "fastboot.forceColdBoot": "no" if profile.snapshot else "yes",
            "hw.camera.back": "emulated" if profile.camera else "none",
            "hw.camera.front": "emulated" if profile.camera else "none",
        }
        if profile.play_store:
            cfg["PlayStore.enabled"] = "true"
        return cfg

    def detect_drift(self, name: str, profile: AvdProfile) -> Dict[str, Tuple[Optional[str], str]]:
        current = self.read_config(name)
        desired = self.desired_config(profile)
        return {k: (current.get(k), v) for k, v in desired.items() if current.get(k) != v}

    def backup_config(self, name: str) -> Optional[Path]:
        cfg = self.config_ini(name)
        if not cfg.exists():
            return None
        orig = cfg.with_suffix(".ini.orig")
        if not orig.exists():
            shutil.copy2(cfg, orig)
        bak = cfg.with_suffix(".ini.bak")
        shutil.copy2(cfg, bak)
        return bak

    def rollback_config(self, name: str) -> bool:
        cfg = self.config_ini(name)
        bak = cfg.with_suffix(".ini.bak")
        if not bak.exists():
            return False
        shutil.copy2(bak, cfg)
        return True

    def apply_config(self, name: str, profile: AvdProfile) -> None:
        self.backup_config(name)
        merged = self.read_config(name)
        merged.update(self.desired_config(profile))
        content = "\n".join(f"{k}={v}" for k, v in sorted(merged.items())) + "\n"
        atomic_write_text(self.config_ini(name), content)
        drift = self.detect_drift(name, profile)
        if drift:
            self.rollback_config(name)
            raise AvdError("AVD_CONFIG_VALIDATION_FAILED", f"Config drift remained after write: {drift}")

    def create_or_ensure(
        self,
        name: str,
        profile: AvdProfile,
        host_arch: str,
        *,
        force: bool = False,
        dry_run: bool = False,
    ) -> Dict[str, object]:
        if self.exists(name) and not force:
            drift = self.detect_drift(name, profile)
            if drift and not dry_run:
                self.apply_config(name, profile)
            return {"name": name, "created": False, "reused": True, "drift_fixed": bool(drift)}

        if dry_run:
            return {"name": name, "created": True, "reused": False, "dry_run": True}

        if not self.avdmanager_exe or not self.avdmanager_exe.exists():
            raise AvdError("AVDMANAGER_MISSING", "avdmanager executable not found.")

        self.avd_home.mkdir(parents=True, exist_ok=True)
        sysimg = profile.system_image_package(host_arch)
        cmd = [
            str(self.avdmanager_exe),
            "create",
            "avd",
            "-n",
            name,
            "-k",
            sysimg,
            "-d",
            profile.device_profile,
        ]
        if force:
            cmd.append("--force")

        rc, out, err = self._run(cmd, "no\n", 120)
        if rc != 0:
            raise AvdError("AVD_CREATE_FAILED", f"avdmanager create failed: {err or out}")

        self.apply_config(name, profile)
        return {"name": name, "created": True, "reused": False, "system_image": sysimg}

    def delete(self, name: str, *, confirmed: bool = False) -> None:
        if not confirmed:
            raise AvdError("CONFIRMATION_REQUIRED", "Deleting an AVD requires explicit confirmation.")
        if not self.exists(name):
            return
        if self.avdmanager_exe and self.avdmanager_exe.exists():
            rc, out, err = self._run([str(self.avdmanager_exe), "delete", "avd", "-n", name], None, 60)
            if rc != 0:
                raise AvdError("AVD_DELETE_FAILED", err or out)

