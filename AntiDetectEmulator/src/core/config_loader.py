"""Centralized configuration and chipset profile loader (Zero Hardcoding)."""
from __future__ import annotations

import json
import os
from dataclasses import dataclass
from pathlib import Path
from typing import Any


PROJECT_ROOT = Path(__file__).resolve().parents[2]
DEFAULT_SETTINGS_PATH = PROJECT_ROOT / "config" / "settings.json"


@dataclass(frozen=True)
class ChipsetProfile:
    profile_id: str
    chipset_family: str
    soc_model: str
    soc_marketing: str
    brand: str
    manufacturer: str
    model: str
    device: str
    board: str
    hardware: str
    android_version: str
    sdk_int: int
    build_fingerprint: str
    cpu: dict[str, Any]
    gpu: dict[str, str]
    camera: dict[str, Any]
    sensor_noise: dict[str, Any]
    raw: dict[str, Any]


class ConfigLoader:
    def __init__(self, settings_path: Path | str = DEFAULT_SETTINGS_PATH):
        self.settings_path = Path(settings_path).resolve()
        self.project_root = self.settings_path.parents[1]
        self.settings = self._read_json(self.settings_path)

    @staticmethod
    def _read_json(path: Path) -> dict[str, Any]:
        with path.open("r", encoding="utf-8") as fp:
            return json.load(fp)

    def resolve_path(self, key: str) -> Path:
        raw = self.settings["paths"][key]
        expanded = os.path.expandvars(raw)
        p = Path(expanded)
        return p if p.is_absolute() else (self.project_root / p).resolve()

    def expand_candidates(self, key: str) -> list[Path]:
        result: list[Path] = []
        for item in self.settings["paths"].get(key, []):
            expanded = os.path.expandvars(item)
            if "%" in expanded:
                continue
            p = Path(expanded)
            result.append(p if p.is_absolute() else (self.project_root / p).resolve())
        return result

    def list_profiles(self) -> list[str]:
        pdir = self.resolve_path("profiles_dir")
        if not pdir.exists():
            return []
        return sorted(p.stem for p in pdir.glob("*.json"))

    def list_generated_profiles(self) -> list[str]:
        gdir = self.resolve_path("profiles_dir") / "generated"
        if not gdir.exists():
            return []
        return sorted(p.stem for p in gdir.glob("*.json") if not p.name.startswith("_"))

    def load_profile(self, profile_name: str) -> ChipsetProfile:
        pdir = self.resolve_path("profiles_dir")
        fname = profile_name if profile_name.endswith(".json") else f"{profile_name}.json"
        candidates = [pdir / fname, pdir / "generated" / fname, Path(profile_name)]
        path = next((c for c in candidates if c.is_file()), None)
        if path is None:
            raise FileNotFoundError(f"Profile not found in {pdir} or {pdir / 'generated'}: {profile_name}")
        data = self._read_json(path)
        required = (
            "profile_id", "chipset_family", "soc_model", "soc_marketing",
            "brand", "manufacturer", "model", "device", "board", "hardware",
            "android_version", "sdk_int", "build_fingerprint", "cpu", "gpu",
            "camera", "sensor_noise",
        )
        missing = [k for k in required if k not in data]
        if missing:
            raise ValueError(f"Profile '{profile_name}' missing required fields: {missing}")
        return ChipsetProfile(
            profile_id=data["profile_id"],
            chipset_family=data["chipset_family"],
            soc_model=data["soc_model"],
            soc_marketing=data["soc_marketing"],
            brand=data["brand"],
            manufacturer=data["manufacturer"],
            model=data["model"],
            device=data["device"],
            board=data["board"],
            hardware=data["hardware"],
            android_version=str(data["android_version"]),
            sdk_int=int(data["sdk_int"]),
            build_fingerprint=data["build_fingerprint"],
            cpu=data["cpu"],
            gpu=data["gpu"],
            camera=data["camera"],
            sensor_noise=data["sensor_noise"],
            raw=data,
        )

