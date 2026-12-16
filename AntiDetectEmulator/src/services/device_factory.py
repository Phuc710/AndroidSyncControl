"""Smart unlimited Android device profile factory with Luhn IMEI, brand OUI MAC, and deduplication."""
from __future__ import annotations

import json
import random
import secrets
import uuid
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

from ..core.config_loader import ConfigLoader


def _luhn_checksum(digits: str) -> str:
    total = 0
    for i, ch in enumerate(digits):
        d = int(ch)
        if i % 2 == 1:
            d *= 2
            if d > 9:
                d -= 9
        total += d
    return str((10 - (total % 10)) % 10)


class DeviceFactory:
    def __init__(self, loader: ConfigLoader):
        self.loader = loader
        self.catalog_path = loader.project_root / "config" / "device_catalog.json"
        self.catalog = json.loads(self.catalog_path.read_text(encoding="utf-8"))
        self.generated_dir = loader.resolve_path("profiles_dir") / "generated"
        self.history_path = self.generated_dir / "_identity_history.json"

    def _load_history(self) -> set[str]:
        if not self.history_path.exists():
            return set()
        try:
            return set(json.loads(self.history_path.read_text(encoding="utf-8")))
        except Exception:
            return set()

    def _save_history(self, used: set[str]) -> None:
        self.generated_dir.mkdir(parents=True, exist_ok=True)
        self.history_path.write_text(json.dumps(sorted(used), indent=2), encoding="utf-8")

    def generate_valid_imei(self, tac: str) -> str:
        body = tac[:8] + "".join(str(secrets.randbelow(10)) for _ in range(6))
        return body + _luhn_checksum(body)

    def generate_brand_mac(self, brand: str) -> str:
        ouis = self.catalog.get("oui_prefixes", {}).get(brand, ["02:1a:2b"])
        prefix = secrets.choice(ouis)
        tail = ":".join(f"{secrets.randbelow(256):02x}" for _ in range(3))
        return f"{prefix}:{tail}".lower()

    def spawn(self, chipset: str = "random", save: bool = True) -> dict[str, Any]:
        templates = self.catalog["templates"]
        if chipset.lower() != "random":
            filtered = [t for t in templates if t["chipset_family"].lower() == chipset.lower()]
            if not filtered:
                raise ValueError(f"Unsupported chipset '{chipset}'. Choose: random, Snapdragon, MediaTek, Exynos")
            tpl = secrets.choice(filtered)
        else:
            tpl = secrets.choice(templates)

        used = self._load_history()
        for _ in range(50):
            ssaid = secrets.token_hex(8)
            imei = self.generate_valid_imei(tpl["tac"])
            if ssaid not in used and imei not in used:
                break
        used.update({ssaid, imei})

        suffix = f"{secrets.choice('ABCDEFGHJK')}{secrets.randbelow(9) + 1}"
        build_inc = f"{tpl['build_inc_prefix']}{suffix}"
        fingerprint = f"{tpl['brand']}/{tpl['device']}xxx/{tpl['device']}:{tpl['android_version']}/{tpl['build_id']}/{build_inc}:user/release-keys"
        pid = f"{tpl['chipset_family'].lower()}_{tpl['device']}_{ssaid[:6]}"

        profile = {
            "profile_id": pid,
            "created_at": datetime.now(timezone.utc).astimezone().isoformat(),
            "chipset_family": tpl["chipset_family"],
            "soc_model": tpl["soc_model"],
            "soc_marketing": tpl["soc_marketing"],
            "brand": tpl["brand"],
            "manufacturer": tpl["manufacturer"],
            "model": tpl["model"],
            "device": tpl["device"],
            "board": tpl["board"],
            "hardware": tpl["hardware"],
            "android_version": tpl["android_version"],
            "sdk_int": tpl["sdk_int"],
            "build_fingerprint": fingerprint,
            "cpu": tpl["cpu"],
            "gpu": tpl["gpu"],
            "camera": {
                "back_resolution": "1920x1080",
                "front_resolution": "1280x720",
                "fps": 30,
                "source": "obs_virtual_camera",
            },
            "sensor_noise": {
                "accel_base": [round(random.uniform(-0.15, 0.15), 3), round(random.uniform(9.74, 9.83), 3), round(random.uniform(-0.3, 0.35), 3)],
                "accel_jitter": round(random.uniform(0.03, 0.05), 3),
                "gyro_jitter": round(random.uniform(0.005, 0.009), 4),
            },
            "identity": {
                "ssaid": ssaid,
                "gaid": str(uuid.uuid4()),
                "imei": imei,
                "serial": f"R{secrets.token_hex(5).upper()}",
                "wifi_mac": self.generate_brand_mac(tpl["brand"]),
                "bt_mac": self.generate_brand_mac(tpl["brand"]),
                "widevine_id": secrets.token_hex(32),
            },
        }

        if save:
            self.generated_dir.mkdir(parents=True, exist_ok=True)
            out_file = self.generated_dir / f"{pid}.json"
            out_file.write_text(json.dumps(profile, indent=2, ensure_ascii=False), encoding="utf-8")
            self._save_history(used)
            profile["_saved_path"] = str(out_file)

        return profile

