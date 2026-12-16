"""Real Windows host environment probe (GPU, CPU/RAM, Android SDK, OBS, Repos)."""
from __future__ import annotations

import json
import subprocess
from dataclasses import dataclass, asdict
from pathlib import Path
from typing import Any

from .config_loader import ConfigLoader


@dataclass
class HostReport:
    gpus: list[dict[str, Any]]
    recommended_gpu_mode: str
    android_sdk_path: str | None
    sdkmanager_exe: str | None
    emulator_exe: str | None
    obs_exe: str | None
    canonical_adb_exists: bool
    cloned_repos: list[str]
    available_profiles: list[str]
    generated_profiles_count: int

    def to_dict(self) -> dict[str, Any]:
        return asdict(self)


class HostProbe:
    def __init__(self, loader: ConfigLoader):
        self.loader = loader

    @staticmethod
    def _query_gpus() -> list[dict[str, Any]]:
        cmd = [
            "powershell", "-NoProfile", "-Command",
            "Get-CimInstance Win32_VideoController | Select-Object Name,DriverVersion | ConvertTo-Json -Compress",
        ]
        try:
            proc = subprocess.run(cmd, capture_output=True, text=True, timeout=10)
            if proc.returncode != 0 or not proc.stdout.strip():
                return []
            parsed = json.loads(proc.stdout)
            return parsed if isinstance(parsed, list) else [parsed]
        except Exception:
            return []

    def _find_first_existing(self, candidates: list[Path]) -> Path | None:
        for p in candidates:
            if p.exists():
                return p
        return None

    def probe(self) -> HostReport:
        gpus = self._query_gpus()
        gpu_names = " ".join(str(g.get("Name", "")).lower() for g in gpus)
        recommended_gpu = "host" if any(k in gpu_names for k in ("nvidia", "radeon", "rtx", "gtx")) else "angle_indirect"

        sdk_path = self._find_first_existing(self.loader.expand_candidates("sdk_search_candidates"))
        sdkmanager_exe = None
        emulator_exe = None
        if sdk_path:
            sm_cand = sdk_path / "cmdline-tools" / "latest" / "bin" / "sdkmanager.bat"
            if sm_cand.exists():
                sdkmanager_exe = str(sm_cand)
            cand = sdk_path / "emulator" / "emulator.exe"
            if cand.exists():
                emulator_exe = str(cand)

        obs_path = self._find_first_existing(self.loader.expand_candidates("obs_search_candidates"))
        adb_path = self.loader.resolve_path("canonical_adb")
        repos_dir = self.loader.resolve_path("repos_dir")
        repos = sorted(p.name for p in repos_dir.iterdir() if p.is_dir()) if repos_dir.exists() else []

        return HostReport(
            gpus=gpus,
            recommended_gpu_mode=recommended_gpu,
            android_sdk_path=str(sdk_path) if sdk_path else None,
            sdkmanager_exe=sdkmanager_exe,
            emulator_exe=emulator_exe,
            obs_exe=str(obs_path) if obs_path else None,
            canonical_adb_exists=adb_path.exists(),
            cloned_repos=repos,
            available_profiles=self.loader.list_profiles(),
            generated_profiles_count=len(self.loader.list_generated_profiles()),
        )

