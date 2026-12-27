#!/usr/bin/env python3
"""CLI entry point for the cross-platform Android Emulator Provisioning Framework."""

from __future__ import annotations

import argparse
import json
import os
from pathlib import Path
import sys
import time
from typing import Any, Dict, List, Optional

ROOT_DIR = Path(__file__).resolve().parent.parent
SRC_DIR = ROOT_DIR / "src"
if str(SRC_DIR) not in sys.path:
    sys.path.insert(0, str(SRC_DIR))

from adb.controller import AdbController  # noqa: E402
from avd.manager import AvdManager  # noqa: E402
from config.settings import DEFAULT_CONFIG, load_profile  # noqa: E402
from monitoring.logger import StructuredLogger  # noqa: E402
from platform.detector import PlatformDetector  # noqa: E402
from preflight.engine import PreflightEngine, PreflightStatus  # noqa: E402
from recovery.manager import RecoveryManager  # noqa: E402
from reporting.generator import write_diagnostic_reports  # noqa: E402
from runtime.engine import ManagedInstance, RuntimeEngine, RuntimeErrorState  # noqa: E402
from runtime.scheduler import AdaptiveScheduler  # noqa: E402
from sdk.provisioner import DownloadManager, SdkError, SdkProvisioner  # noqa: E402
from state.manager import PHASES, StateManager  # noqa: E402


def build_parser() -> argparse.ArgumentParser:
    p = argparse.ArgumentParser(
        prog="setup-android-emulator.py",
        description="Cross-platform Android Emulator Provisioning Framework",
    )
    act = p.add_mutually_exclusive_group()
    act.add_argument("--doctor", action="store_true", help="Run host preflight & readiness checks")
    act.add_argument("--phase", choices=list(PHASES), help="Run a specific provisioning phase")
    act.add_argument("--status", action="store_true", help="Show persisted checkpoint state")
    act.add_argument("--list", action="store_true", help="List existing AVDs and connected ADB devices")
    act.add_argument("--stop", action="store_true", help="Stop managed emulator instance")
    act.add_argument("--restart", action="store_true", help="Restart managed emulator instance")
    act.add_argument("--resume", action="store_true", help="Verify checkpoints and resume pending phases")
    act.add_argument("--verify", action="store_true", help="Verify SDK, AVD, and checkpoint integrity")
    act.add_argument("--repair", action="store_true", help="Clean temp artifacts and run recovery")
    act.add_argument("--report", action="store_true", help="Generate JSON & Markdown diagnostic reports")
    act.add_argument("--reset", action="store_true", help="Reset provisioning state (requires --yes)")

    p.add_argument("--profile", default="standard", choices=["light", "standard", "performance", "aosp"])
    p.add_argument("--headless", dest="headless", action="store_true", default=False)
    p.add_argument("--windowed", dest="headless", action="store_false")
    p.add_argument("--accept-licenses", action="store_true", help="Explicitly accept Android SDK licenses")
    p.add_argument("--dry-run", action="store_true", help="Simulate without mutating host or SDK/AVD")
    p.add_argument("--yes", action="store_true", help="Confirm destructive operations")
    p.add_argument("--sdk-path", type=Path, default=None, help="Custom Android SDK path")
    p.add_argument("--state-dir", type=Path, default=None, help="Custom state directory")
    p.add_argument("--json", action="store_true", help="Output machine-readable JSON")
    p.add_argument("--verbose", action="store_true", help="Enable verbose logging")
    return p


def resolve_sdk_root(explicit: Optional[Path], detector: PlatformDetector) -> Path:
    if explicit:
        return Path(explicit)
    sdks = detector.discover_sdks()
    if sdks:
        return Path(sdks[0])
    for key in ("ANDROID_HOME", "ANDROID_SDK_ROOT"):
        if os.environ.get(key):
            return Path(os.environ[key])
    return Path.home() / "android-sdk"


def main(argv: Optional[List[str]] = None) -> int:
    args = build_parser().parse_args(argv)
    detector = PlatformDetector(target_path=args.sdk_path)
    sdk_root = resolve_sdk_root(args.sdk_path, detector)
    profile = load_profile(ROOT_DIR / "profiles", args.profile)

    state_mgr = StateManager(args.state_dir)
    logger = StructuredLogger(ROOT_DIR / "logs", verbose=args.verbose)
    dl_mgr = DownloadManager(ROOT_DIR / "cache")
    sdk_prov = SdkProvisioner(sdk_root, dl_mgr, DEFAULT_CONFIG["sdk_endpoints"])
    preflight = PreflightEngine(
        detector,
        host_reserve_ram_mb=DEFAULT_CONFIG["host_reserve_ram_mb"],
        min_disk_gb=DEFAULT_CONFIG["min_disk_gb"],
        estimated_install_gb=DEFAULT_CONFIG["estimated_sdk_install_gb"],
    )
    scheduler = AdaptiveScheduler(
        host_reserve_mb=DEFAULT_CONFIG["host_reserve_ram_mb"],
        qemu_overhead_mb=DEFAULT_CONFIG["qemu_overhead_ram_mb"],
        port_start=DEFAULT_CONFIG["console_port_start"],
        port_end=DEFAULT_CONFIG["console_port_end"],
    )
    recovery = RecoveryManager()

    try:
        if args.reset:
            st = state_mgr.reset(confirmed=args.yes)
            print(json.dumps({"reset": True, "state": st}, indent=2))
            return 0

        if args.status:
            print(json.dumps(state_mgr.load(args.profile, profile.name), indent=2))
            return 0

        if args.doctor:
            rep = preflight.run(requested_guest_ram_mb=profile.ram_mb)
            print(json.dumps(rep.to_dict(), indent=2))
            return 0 if rep.overall_status in (PreflightStatus.PASS, PreflightStatus.WARNING) else 2

        if args.list:
            avds = AvdManager(sdk_prov.avdmanager_exe()).list_avds()
            devs = (
                [d.__dict__ for d in AdbController(sdk_prov.adb_exe()).enumerate_devices()]
                if sdk_prov.adb_exe().exists()
                else []
            )
            print(json.dumps({"avds": avds, "adb_devices": devs}, indent=2))
            return 0

        if args.repair:
            cleaned = recovery.clean_temp_artifacts(ROOT_DIR / "cache", sdk_root)
            print(json.dumps({"repaired": True, "cleaned": cleaned}, indent=2))
            return 0

        if args.verify:
            st = state_mgr.load(args.profile, profile.name)
            inv = state_mgr.verify_checkpoints(
                st,
                {
                    "sdk": lambda _: sdk_prov.sdkmanager_exe() is not None,
                    "avd": lambda _: AvdManager(sdk_prov.avdmanager_exe()).exists(profile.name),
                },
            )
            print(json.dumps({"invalidated": inv, "sdk_bins": sdk_prov.validate_installation()}, indent=2))
            return 0

        if args.report:
            rep = preflight.run(requested_guest_ram_mb=profile.ram_mb)
            payload = {"preflight": rep.to_dict(), "state": state_mgr.load(args.profile, profile.name)}
            paths = write_diagnostic_reports(ROOT_DIR / "reports", payload)
            print(json.dumps({"reports": paths, **payload}, indent=2))
            return 0

        if args.stop or args.restart:
            adb = AdbController(sdk_prov.adb_exe())
            if sdk_prov.adb_exe().exists():
                for d in adb.enumerate_devices():
                    if d.is_emulator:
                        adb.run_scoped(d.serial, ["emu", "kill"], timeout=10)
            if args.stop:
                print(json.dumps({"stopped": True}, indent=2))
                return 0

        # Execute single phase or full pipeline
        phases_to_run: List[str] = [args.phase] if args.phase else list(PHASES)
        st = state_mgr.load(args.profile, profile.name)
        if args.resume:
            state_mgr.verify_checkpoints(
                st,
                {
                    "sdk": lambda _: sdk_prov.sdkmanager_exe() is not None,
                    "avd": lambda _: AvdManager(sdk_prov.avdmanager_exe()).exists(profile.name),
                },
            )
            phases_to_run = [p for p in PHASES if p not in st["completed_phases"]]

        results: Dict[str, Any] = {}
        with state_mgr.operation_lock():
            snap = detector.collect()
            for ph in phases_to_run:
                print(f"[phase] Running '{ph}' ...", file=sys.stderr, flush=True)
                t0 = time.monotonic()
                if ph == "preflight":
                    rep = preflight.run(requested_guest_ram_mb=profile.ram_mb, snapshot=snap)
                    results[ph] = rep.to_dict()
                    if rep.overall_status in (PreflightStatus.BLOCKED, PreflightStatus.FAILED):
                        state_mgr.mark_failed(st, ph, {"code": "PREFLIGHT_BLOCKED"})
                        print(json.dumps(results, indent=2))
                        return 2
                    state_mgr.mark_completed(st, ph)
                elif ph == "sdk":
                    pkgs = [
                        "platform-tools",
                        "emulator",
                        profile.platform_package(),
                        profile.system_image_package(snap.cpu_arch),
                    ]
                    results[ph] = sdk_prov.provision(
                        pkgs, accept_licenses=args.accept_licenses, dry_run=args.dry_run
                    )
                    if not args.dry_run:
                        state_mgr.mark_completed(st, ph, {"sdk_location": str(sdk_root)})
                elif ph == "avd":
                    avd_mgr = AvdManager(sdk_prov.avdmanager_exe())
                    results[ph] = avd_mgr.create_or_ensure(
                        profile.name, profile, snap.cpu_arch, dry_run=args.dry_run
                    )
                    if not args.dry_run:
                        state_mgr.mark_completed(st, ph, {"avd_name": profile.name})
                elif ph == "boot":
                    grant = scheduler.request(
                        "default",
                        profile.ram_mb,
                        profile.vcpu,
                        available_disk_gb=snap.available_disk_gb,
                    )
                    results[ph] = grant.to_dict()
                    if grant.status != "GRANTED":
                        state_mgr.mark_failed(st, ph, {"code": grant.reason, "grant": grant.to_dict()})
                        print(json.dumps(results, indent=2))
                        return 2
                    if not args.dry_run:
                        adb = AdbController(sdk_prov.adb_exe())
                        eng = RuntimeEngine(sdk_prov.emulator_exe(), adb, scheduler)
                        inst = ManagedInstance(
                            "default",
                            profile.name,
                            grant.console_port or 5554,
                            f"emulator-{grant.console_port or 5554}",
                            ROOT_DIR / "logs" / "default.emu.log",
                            headless=args.headless,
                        )
                        eng.start(
                            inst,
                            grant,
                            expected_api=profile.api_level,
                            expected_abi=profile.resolved_abi(snap.cpu_arch),
                            gpu_mode=profile.gpu_mode,
                        )
                        state_mgr.mark_completed(st, ph)
                else:
                    results[ph] = {"status": "SKIPPED_NO_MANIFEST_OR_DRY_RUN" if args.dry_run else "OK"}

                logger.log("INFO", "cli", ph, "DONE", duration_ms=(time.monotonic() - t0) * 1000.0)

        print(json.dumps(results, indent=2))
        return 0
    except (SdkError, RuntimeErrorState, Exception) as exc:
        code = getattr(exc, "code", "CLI_ERROR")
        logger.log("ERROR", "cli", "main", "FAILED", error_code=code, message=str(exc))
        print(json.dumps({"error_code": code, "message": str(exc)}, indent=2), file=sys.stderr)
        return 1
    finally:
        logger.close()


if __name__ == "__main__":
    raise SystemExit(main())

