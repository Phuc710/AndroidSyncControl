"""Unified CLI entrypoint for Single Master Phone AntiDetectEmulator (Zero Hardcoding)."""
from __future__ import annotations

import argparse
import json
import time

from .core.adb_client import AdbClient
from .core.config_loader import ConfigLoader
from .core.host_probe import HostProbe
from .services.avd_manager import AvdManager
from .services.gpu_spoof_service import GpuSpoofService
from .services.instance_manager import AvdInstanceManager
from .services.profile_applier import ProfileApplier
from .services.qa_verifier import QaVerifier
from .services.sensor_battery_daemon import SensorBatteryDaemon
from .services.vcam_manager import VCamManager


def main() -> int:
    ap = argparse.ArgumentParser(prog="antidetect-emu", description="Single Master Phone Anti-Detect Android Emulator CLI")
    sub = ap.add_subparsers(dest="cmd", required=True)

    sub.add_parser("probe", help="Probe Windows host hardware, GPU, SDK, OBS, and cloned repos")
    sub.add_parser("profiles", help="Show the active Master Phone profile")

    p_gen = sub.add_parser("gen-scripts", help="Preview config.ini patch, resetprop, cpufreq & camera spec")
    p_gen.add_argument("--profile", default=None, help="Defaults to master_profile in settings.json")

    p_apply = sub.add_parser("apply-profile", help="Apply Master Phone profile & fresh CSPRNG identity to connected emulator")
    p_apply.add_argument("--serial", required=True)
    p_apply.add_argument("--profile", default=None, help="Defaults to master_profile in settings.json")

    p_daemon = sub.add_parser("sensor-daemon", help="Run realistic motion sensor & battery discharge daemon")
    p_daemon.add_argument("--serial", required=True)
    p_daemon.add_argument("--profile", default=None, help="Defaults to master_profile in settings.json")

    p_qa = sub.add_parser("verify", help="Run 12-Gate Anti-Detect QA Verifier on connected emulator")
    p_qa.add_argument("--serial", required=True)

    p_gpu = sub.add_parser("gen-gpu-stack", help="Generate Guest Mobile GPU spoof config (OpenGL ES, Vulkan, HAL rename, ANGLE)")
    p_gpu.add_argument("--profile", default=None, help="Defaults to master_profile in settings.json")

    p_inst = sub.add_parser("create-instance", help="Create Master AVD instance from the shared Base System Image")
    p_inst.add_argument("--id", default="01", help="Instance ID, default 01")
    p_inst.add_argument("--profile", default=None, help="Defaults to master_profile in settings.json")
    p_inst.add_argument("--ram", type=int, default=4096)
    p_inst.add_argument("--cpu", type=int, default=4)
    p_inst.add_argument("--proxy", default="")

    p_clone = sub.add_parser("clone-real-device", help="Capture Golden Master Profile from a USB-connected real Android phone")
    p_clone.add_argument("--serial", required=True)

    sub.add_parser("ui", help="Launch portable PC Desktop Control UI")

    args = ap.parse_args()
    loader = ConfigLoader()
    adb = AdbClient(loader.resolve_path("canonical_adb"), timeout_sec=loader.settings["timeouts"]["adb_command_sec"])

    def _get_profile(name: str | None):
        return loader.load_profile(name) if name else loader.load_master_profile()

    if args.cmd == "probe":
        report = HostProbe(loader).probe()
        print(json.dumps(report.to_dict(), indent=2, ensure_ascii=False))
        return 0

    if args.cmd == "profiles":
        p = loader.load_master_profile()
        out = [{
            "file": loader.master_profile_name(),
            "profile_id": p.profile_id,
            "chipset": p.chipset_family,
            "soc": p.soc_marketing,
            "model": p.model,
            "gpu": p.gpu["gl_renderer"],
        }]
        print(json.dumps(out, indent=2, ensure_ascii=False))
        return 0

    if args.cmd == "gen-scripts":
        prof = _get_profile(args.profile)
        avd = AvdManager(loader, adb)
        applier = ProfileApplier(loader, adb)
        ident = applier.generate_identity()
        out = {
            "profile_id": prof.profile_id,
            "identity": ident.to_dict(),
            "config_ini_patch": avd.build_config_ini_patch(prof),
            "resetprop_commands": applier.build_resetprop_commands(prof, ident),
            "camera_spec": VCamManager.describe_camera_spec(prof),
            "cpufreq_script_preview": applier.build_cpufreq_script(prof)[:400],
        }
        print(json.dumps(out, indent=2, ensure_ascii=False))
        return 0

    if args.cmd == "apply-profile":
        prof = _get_profile(args.profile)
        res = ProfileApplier(loader, adb).apply_to_device(args.serial, prof)
        print(json.dumps(res, indent=2, ensure_ascii=False))
        return 0 if res.get("ssaid_verified") else 1

    if args.cmd == "sensor-daemon":
        prof = _get_profile(args.profile)
        daemon = SensorBatteryDaemon(loader, adb, args.serial, prof)
        daemon.start()
        print(f"[+] Sensor/Battery daemon running for {args.serial} ({prof.profile_id}). Ctrl+C to stop.")
        try:
            while True:
                time.sleep(1)
        except KeyboardInterrupt:
            daemon.stop()
        return 0

    if args.cmd == "verify":
        rep = QaVerifier(loader, adb).run_all(args.serial)
        print(json.dumps(rep.to_dict(), indent=2, ensure_ascii=False))
        return 0 if rep.all_passed else 1

    if args.cmd == "gen-gpu-stack":
        prof = _get_profile(args.profile)
        gpu_svc = GpuSpoofService(loader, adb)
        out = {
            "profile_id": prof.profile_id,
            "runtime_gpu_config": gpu_svc.build_runtime_gpu_config(prof),
            "angle_override_commands": gpu_svc.build_angle_override_commands(prof),
            "hal_rename_script": gpu_svc.build_hal_rename_script(prof),
        }
        print(json.dumps(out, indent=2, ensure_ascii=False))
        return 0

    if args.cmd == "create-instance":
        mgr = AvdInstanceManager(loader, adb)
        prof_name = args.profile or loader.master_profile_name()
        rec = mgr.create_instance(
            args.id,
            prof_name,
            overrides={"hardware": {"ram_mb": args.ram, "cpu_cores": args.cpu}, "runtime": {"proxy": args.proxy}},
        )
        print(json.dumps(rec.to_dict(), indent=2, ensure_ascii=False))
        return 0

    if args.cmd == "clone-real-device":
        mgr = AvdInstanceManager(loader, adb)
        prof = mgr.capture_real_device_profile(args.serial, save=True)
        print(json.dumps(prof, indent=2, ensure_ascii=False))
        return 0

    if args.cmd == "ui":
        from .ui.desktop_app import launch_ui
        launch_ui()
        return 0

    return 0


if __name__ == "__main__":
    raise SystemExit(main())

