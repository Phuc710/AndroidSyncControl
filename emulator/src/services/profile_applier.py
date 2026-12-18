"""CSPRNG device identity generator & chipset profile applier (resetprop + SUSFS + cpufreq + SSAID)."""
from __future__ import annotations

import json
import posixpath
import secrets
import uuid
from dataclasses import dataclass, asdict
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

    def pick_carrier(self) -> dict[str, str]:
        carriers = self.ad_cfg.get("vn_carriers") or [
            {"alpha": "Viettel", "numeric": "45204", "iso": "vn", "network_type": "LTE"}
        ]
        return secrets.choice(carriers)

    def build_resetprop_commands(
        self,
        profile: ChipsetProfile,
        identity: DeviceIdentity,
        carrier: dict[str, str] | None = None,
    ) -> list[str]:
        cmds: list[str] = []
        # 1. Delete emulator-only properties completely (real phones do not have these keys)
        for key in self.ad_cfg.get("delete_props", []):
            cmds.append(f"resetprop --delete {key}")

        # 2. Set coherent chipset, build, anti-emulator, USB/ADB stealth & cellular carrier props
        c = carrier or self.pick_carrier()
        props: dict[str, str] = {
            "ro.product.brand": profile.brand,
            "ro.product.manufacturer": profile.manufacturer,
            "ro.product.model": profile.model,
            "ro.product.device": profile.device,
            "ro.product.board": profile.board,
            "ro.product.system.brand": profile.brand,
            "ro.product.system.manufacturer": profile.manufacturer,
            "ro.product.system.model": profile.model,
            "ro.product.system.device": profile.device,
            "ro.product.vendor.brand": profile.brand,
            "ro.product.vendor.manufacturer": profile.manufacturer,
            "ro.product.vendor.model": profile.model,
            "ro.product.vendor.device": profile.device,
            "ro.hardware": profile.hardware,
            "ro.boot.hardware": profile.hardware,
            "ro.board.platform": profile.hardware,
            "ro.soc.manufacturer": profile.chipset_family,
            "ro.soc.model": profile.soc_model,
            "ro.build.fingerprint": profile.build_fingerprint,
            "ro.serialno": identity.serial,
            "ro.boot.serialno": identity.serial,
            # Cellular / Telephony carrier identity (avoids "Android" / "T-Mobile" AVD leak)
            "gsm.sim.state": "READY",
            "gsm.sim.operator.alpha": c["alpha"],
            "gsm.sim.operator.numeric": c["numeric"],
            "gsm.sim.operator.iso-country": c["iso"],
            "gsm.operator.alpha": c["alpha"],
            "gsm.operator.numeric": c["numeric"],
            "gsm.operator.iso-country": c["iso"],
            "gsm.network.type": c.get("network_type", "LTE"),
        }
        for k, v in self.ad_cfg.get("anti_emulator_props", {}).items():
            props[k] = str(v)

        cmds.extend(f'resetprop -n {k} "{v}"' for k, v in props.items())
        return cmds

    def build_arm64_cpuinfo(self, profile: ChipsetProfile) -> str:
        """Generate realistic ARM64 /proc/cpuinfo matching the chipset profile (no QEMU/hypervisor flags)."""
        cores = max(1, int(profile.cpu.get("cores", 8)))
        hw_name = f"{profile.soc_marketing} ({profile.soc_model})"
        blocks: list[str] = []
        for idx in range(cores):
            blocks.append(
                "\n".join([
                    f"processor\t: {idx}",
                    "BogoMIPS\t: 38.40",
                    "Features\t: fp asimd evtstrm aes pmull sha1 sha2 crc32 atomics fphp asimdhp cpuid asimdrdm lrcpc dcpop asimddp",
                    "CPU implementer\t: 0x41",
                    "CPU architecture: 8",
                    "CPU variant\t: 0x1",
                    "CPU part\t: 0xd46" if idx < 4 else "CPU part\t: 0xd47",
                    "CPU revision\t: 0",
                ])
            )
        blocks.append(f"Hardware\t: {hw_name}")
        return "\n\n".join(blocks) + "\n"

    def build_cpufreq_script(self, profile: ChipsetProfile) -> str:
        mod_dir = self.ad_cfg.get("cpufreq_module_dir", "/data/adb/modules/antidetect_cpu")
        batt_parent = self.ad_cfg.get("battery_sysfs_parent", "/sys/devices/platform/GFSH0001:00/power_supply")
        lines = [
            "#!/system/bin/sh",
            f"BASE={mod_dir}/cpufreq",
            "mkdir -p \"$BASE\"",
        ]
        gov = profile.cpu.get("governor", "schedutil")
        for cluster in profile.cpu.get("clusters", []):
            min_khz = int(cluster["min_khz"])
            max_khz = int(cluster["max_khz"])
            mid_khz = (min_khz + max_khz) // 2
            for cpu_idx in cluster["cpus"]:
                lines += [
                    f"mkdir -p \"$BASE/cpu{cpu_idx}\"",
                    f"echo {min_khz} > \"$BASE/cpu{cpu_idx}/cpuinfo_min_freq\"",
                    f"echo {max_khz} > \"$BASE/cpu{cpu_idx}/cpuinfo_max_freq\"",
                    f"echo {mid_khz} > \"$BASE/cpu{cpu_idx}/scaling_cur_freq\"",
                    f"echo {gov} > \"$BASE/cpu{cpu_idx}/scaling_governor\"",
                    f"SYS_CPU=/sys/devices/system/cpu/cpu{cpu_idx}/cpufreq",
                    "if [ -d \"$SYS_CPU\" ]; then",
                    f"  for node in cpuinfo_min_freq cpuinfo_max_freq scaling_cur_freq scaling_governor; do",
                    f"    [ -e \"$SYS_CPU/$node\" ] && chmod 444 \"$BASE/cpu{cpu_idx}/$node\" && mount --bind \"$BASE/cpu{cpu_idx}/$node\" \"$SYS_CPU/$node\" 2>/dev/null",
                    "  done",
                    "fi",
                ]
        # Bind-mount clean ARM64 /proc/cpuinfo if staged
        lines += [
            f"[ -f \"{mod_dir}/cpuinfo_arm64\" ] && chmod 444 \"{mod_dir}/cpuinfo_arm64\" && mount --bind \"{mod_dir}/cpuinfo_arm64\" /proc/cpuinfo 2>/dev/null",
            # Relabel AVD battery sysfs parent so apps can stat /sys/class/power_supply/battery
            f"[ -d \"{batt_parent}\" ] && chcon u:object_r:sysfs:s0 \"{batt_parent}\" 2>/dev/null",
        ]
        return "\n".join(lines) + "\n"

    def build_boot_service_script(self, profile: ChipsetProfile) -> str:
        """Generate KSU service.sh: delete virtiowifi, persist device_name, and run dynamic cpufreq OPP loop."""
        dev_name = f"{profile.brand} {profile.model}".strip()
        mod_dir = self.ad_cfg.get("cpufreq_module_dir", "/data/adb/modules/antidetect_cpu")
        lines = [
            "#!/system/bin/sh",
            "# Runs after boot_completed — covers NoEmulator LIMITATIONS.md gaps + dynamic cpufreq",
            "i=0",
            "while [ $i -lt 30 ]; do",
            "  ip link show wlan0 >/dev/null 2>&1 && break",
            "  sleep 1",
            "  i=$((i + 1))",
            "done",
            "resetprop --delete ro.boot.qemu.virtiowifi 2>/dev/null",
            f"settings put global device_name '{dev_name}' 2>/dev/null",
            f"settings put secure bluetooth_name '{dev_name}' 2>/dev/null",
            f"BASE={mod_dir}/cpufreq",
            f"PIDFILE={mod_dir}/cpufreq_loop.pid",
            "if [ -d \"$BASE\" ] && { [ ! -f \"$PIDFILE\" ] || ! kill -0 \"$(cat \"$PIDFILE\" 2>/dev/null)\" 2>/dev/null; }; then",
            "  (",
            "    step=0",
            "    while true; do",
        ]
        for cluster in profile.cpu.get("clusters", []):
            lo = int(cluster["min_khz"])
            hi = int(cluster["max_khz"])
            opps = [
                lo,
                lo + (hi - lo) // 4,
                lo + (hi - lo) // 2,
                lo + (3 * (hi - lo)) // 4,
                hi,
            ]
            cpus_str = " ".join(str(c) for c in cluster["cpus"])
            lines += [
                f"      case $((step % 5)) in",
                f"        0) f={opps[1]} ;; 1) f={opps[2]} ;; 2) f={opps[3]} ;; 3) f={opps[2]} ;; *) f={opps[0]} ;;",
                "      esac",
                f"      for c in {cpus_str}; do [ -w \"$BASE/cpu$c/scaling_cur_freq\" ] && echo $f > \"$BASE/cpu$c/scaling_cur_freq\"; done",
            ]
        lines += [
            "      step=$((step + 1))",
            "      sleep 3",
            "    done",
            "  ) >/dev/null 2>&1 &",
            "  echo $! > \"$PIDFILE\"",
            "fi",
            "",
        ]
        return "\n".join(lines)

    def apply_to_device(
        self,
        serial: str,
        profile: ChipsetProfile,
        identity: DeviceIdentity | None = None,
        deploy_cpufreq_module: bool = True,
        cleanup_ssaid_packages: list[str] | None = None,
        stealth_disable_dev_settings: bool = False,
    ) -> dict[str, Any]:
        ident = identity or self.generate_identity()
        carrier = self.pick_carrier()
        payload = {**profile.raw, "identity": ident.to_dict(), "carrier": carrier}

        remote_json = self.ad_cfg["remote_profile_path"]
        push_res = self.adb.push_text(
            serial,
            json.dumps(payload, indent=2, ensure_ascii=False),
            remote_json,
            as_root=True,
            chmod="644",
        )

        # Apply resetprop (delete emulator props + set profile/carrier/ADB stealth props)
        rp_cmd = " && ".join(self.build_resetprop_commands(profile, ident, carrier=carrier))
        rp_res = self.adb.shell(serial, rp_cmd, as_root=True)
        self.adb.shell(serial, f"settings put secure android_id {ident.ssaid}")
        dev_name = f"{profile.brand} {profile.model}".strip()
        self.adb.shell(serial, f"settings put global device_name '{dev_name}'")
        self.adb.shell(serial, f"settings put secure bluetooth_name '{dev_name}'")

        if stealth_disable_dev_settings:
            self.adb.shell(serial, "settings put global development_settings_enabled 0", as_root=True)

        # Per-app SSAID XML cleanup on API 26+ (Android 8+) so target apps regenerate SSAID
        ssaid_xml = self.ad_cfg.get("ssaid_xml_path", "/data/system/users/0/settings_ssaid.xml")
        pkgs = cleanup_ssaid_packages if cleanup_ssaid_packages is not None else self.ad_cfg.get("cleanup_packages", [])
        ssaid_xml_cleaned = False
        if pkgs:
            sed_ops = " && ".join(f"sed -i '/{pkg}/d' '{ssaid_xml}' 2>/dev/null" for pkg in pkgs)
            ssaid_xml_cleaned = self.adb.shell(serial, f"[ -f '{ssaid_xml}' ] && {sed_ops}", as_root=True).ok

        # Write safe SUSFS hidden paths + safe redirect rules (never hide /dev/goldfish_sync!)
        sus_paths = "\n".join(self.ad_cfg["susfs_hidden_paths"]) + "\n"
        self.adb.push_text(serial, sus_paths, self.ad_cfg["susfs_path_file"], as_root=True, chmod="644")

        redirect_entries = self.ad_cfg.get("susfs_redirect_paths", [])
        if redirect_entries:
            redirect_lines = "\n".join(
                f"{e['target']} {e['replacement']} {e.get('uid_scheme', 2)}" for e in redirect_entries
            ) + "\n"
            redirect_file = self.ad_cfg.get("susfs_redirect_file", "/data/adb/susfs4ksu/sus_redirect.txt")
            self.adb.push_text(serial, redirect_lines, redirect_file, as_root=True, chmod="644")

        # Deploy & execute cpufreq + ARM64 cpuinfo + battery relabel module
        cpufreq_deployed = False
        if deploy_cpufreq_module:
            mod_dir = self.ad_cfg.get("cpufreq_module_dir", "/data/adb/modules/antidetect_cpu")
            script_path = posixpath.join(mod_dir, "post-fs-data.sh")
            mod_prop = (
                "id=antidetect_cpu\n"
                "name=AntiDetect CPUFreq & CPUInfo Spoofer\n"
                "version=v1.1\n"
                "versionCode=2\n"
                "author=AntiDetectEmulator\n"
                "description=Bind-mounts realistic cpufreq, ARM64 cpuinfo, and battery sysfs label\n"
            )
            self.adb.push_text(serial, mod_prop, posixpath.join(mod_dir, "module.prop"), as_root=True, chmod="644")
            self.adb.push_text(serial, self.build_arm64_cpuinfo(profile), posixpath.join(mod_dir, "cpuinfo_arm64"), as_root=True, chmod="444")
            self.adb.push_text(serial, self.build_boot_service_script(profile), posixpath.join(mod_dir, "service.sh"), as_root=True, chmod="755")
            script_res = self.adb.push_text(serial, self.build_cpufreq_script(profile), script_path, as_root=True, chmod="755")
            if script_res.ok:
                cpufreq_deployed = self.adb.shell(serial, f"sh '{script_path}'", as_root=True).ok

        # Verify SSAID actually took effect (SC-12.10 Real Verification)
        observed_ssaid = self.adb.shell(serial, "settings get secure android_id").stdout.strip()
        return {
            "profile_id": profile.profile_id,
            "identity": ident.to_dict(),
            "carrier": carrier,
            "push_ok": push_res.ok,
            "resetprop_ok": rp_res.ok,
            "cpufreq_deployed": cpufreq_deployed,
            "ssaid_xml_cleaned": ssaid_xml_cleaned,
            "ssaid_verified": observed_ssaid == ident.ssaid,
            "observed_ssaid": observed_ssaid,
        }

