"""CSPRNG device identity generator & chipset profile applier (resetprop + SUSFS + cpufreq)."""
from __future__ import annotations

import json
import secrets
import tempfile
import uuid
from dataclasses import dataclass, asdict
from pathlib import Path
from typing import Any

from ..core.adb_client import AdbClient
from ..core.config_loader import ChipsetProfile, ConfigLoader


@dataclass(frozen=True)
class DeviceIdentity:
    ssaid: str
    gaid: str
    serial: str
    wifi_mac: str
    bt_mac: str

    def to_dict(self) -> dict[str, str]:
        return asdict(self)


class ProfileApplier:
    def __init__(self, loader: ConfigLoader, adb: AdbClient):
        self.loader = loader
        self.adb = adb
        self.ad_cfg: dict[str, Any] = loader.settings["antidetect"]

    @staticmethod
    def generate_identity() -> DeviceIdentity:
        mac_bytes = [0x02, *(secrets.randbelow(256) for _ in range(5))]
        bt_bytes = [0x02, *(secrets.randbelow(256) for _ in range(5))]
        return DeviceIdentity(
            ssaid=secrets.token_hex(8),
            gaid=str(uuid.uuid4()),
            serial=f"R{secrets.token_hex(5).upper()}",
            wifi_mac=":".join(f"{b:02x}" for b in mac_bytes),
            bt_mac=":".join(f"{b:02x}" for b in bt_bytes),
        )

    def build_resetprop_commands(self, profile: ChipsetProfile, identity: DeviceIdentity) -> list[str]:
        props = {
            "ro.product.brand": profile.brand,
            "ro.product.manufacturer": profile.manufacturer,
            "ro.product.model": profile.model,
            "ro.product.device": profile.device,
            "ro.product.board": profile.board,
            "ro.hardware": profile.hardware,
            "ro.board.platform": profile.hardware,
            "ro.soc.manufacturer": profile.chipset_family,
            "ro.soc.model": profile.soc_model,
            "ro.build.fingerprint": profile.build_fingerprint,
            "ro.serialno": identity.serial,
            "ro.boot.serialno": identity.serial,
        }
        return [f'resetprop -n {k} "{v}"' for k, v in props.items()]

    def build_cpufreq_script(self, profile: ChipsetProfile) -> str:
        lines = [
            "#!/system/bin/sh",
            "BASE=/data/adb/modules/antidetect_cpu/cpufreq",
            "mkdir -p $BASE",
        ]
        gov = profile.cpu.get("governor", "schedutil")
        for cluster in profile.cpu.get("clusters", []):
            min_khz = int(cluster["min_khz"])
            max_khz = int(cluster["max_khz"])
            mid_khz = (min_khz + max_khz) // 2
            for cpu_idx in cluster["cpus"]:
                lines += [
                    f"mkdir -p $BASE/cpu{cpu_idx}",
                    f"echo {min_khz} > $BASE/cpu{cpu_idx}/cpuinfo_min_freq",
                    f"echo {max_khz} > $BASE/cpu{cpu_idx}/cpuinfo_max_freq",
                    f"echo {mid_khz} > $BASE/cpu{cpu_idx}/scaling_cur_freq",
                    f"echo {gov} > $BASE/cpu{cpu_idx}/scaling_governor",
                ]
        return "\n".join(lines) + "\n"

    def apply_to_device(self, serial: str, profile: ChipsetProfile, identity: DeviceIdentity | None = None) -> dict[str, Any]:
        ident = identity or self.generate_identity()
        payload = {**profile.raw, "identity": ident.to_dict()}

        with tempfile.NamedTemporaryFile("w", suffix=".json", delete=False, encoding="utf-8") as tmp:
            json.dump(payload, tmp, indent=2, ensure_ascii=False)
            tmp_path = Path(tmp.name)

        try:
            remote_json = self.ad_cfg["remote_profile_path"]
            self.adb.shell(serial, f"mkdir -p {Path(remote_json).parent.as_posix()}", as_root=True)
            push_res = self.adb.push(serial, tmp_path, "/data/local/tmp/current_profile.json")
            self.adb.shell(serial, f"mv /data/local/tmp/current_profile.json {remote_json}", as_root=True)

            # Apply resetprop + SSAID + SUSFS hidden paths
            rp_cmd = " && ".join(self.build_resetprop_commands(profile, ident))
            rp_res = self.adb.shell(serial, rp_cmd, as_root=True)
            ssaid_res = self.adb.shell(serial, f"settings put secure android_id {ident.ssaid}")

            sus_paths = "\\n".join(self.ad_cfg["susfs_hidden_paths"])
            sus_file = self.ad_cfg["susfs_path_file"]
            self.adb.shell(serial, f"mkdir -p $(dirname {sus_file}) && printf '{sus_paths}\\n' > {sus_file}", as_root=True)

            # Verify SSAID actually took effect (SC-12.10 Real Verification)
            observed_ssaid = self.adb.shell(serial, "settings get secure android_id").stdout.strip()
            return {
                "profile_id": profile.profile_id,
                "identity": ident.to_dict(),
                "push_ok": push_res.ok,
                "resetprop_ok": rp_res.ok,
                "ssaid_verified": observed_ssaid == ident.ssaid,
                "observed_ssaid": observed_ssaid,
            }
        finally:
            tmp_path.unlink(missing_ok=True)

