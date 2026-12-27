"""Unit tests covering platform, preflight, scheduler, SDK, AVD, FSM, ADB, state, redaction."""

from __future__ import annotations

from pathlib import Path
import sys
import tempfile
import unittest
import zipfile

ROOT_DIR = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT_DIR / "src"))

from adb.controller import AdbController, AdbError  # noqa: E402
from avd.manager import AvdManager  # noqa: E402
from config.settings import load_profile  # noqa: E402
from monitoring.logger import StructuredLogger  # noqa: E402
from platform.detector import PlatformDetector, PlatformSnapshot, VirtualizationStatus  # noqa: E402
from preflight.engine import PreflightEngine, PreflightStatus  # noqa: E402
from runtime.engine import ManagedInstance, RuntimeEngine, RuntimeErrorState, RuntimeState  # noqa: E402
from runtime.scheduler import AdaptiveScheduler  # noqa: E402
from sdk.provisioner import DownloadManager, SdkError, SdkProvisioner  # noqa: E402
from state.manager import StateManager  # noqa: E402
from utils.fs import redact_sensitive, safe_extract_zip  # noqa: E402


class TestUnitSuite(unittest.TestCase):
    def test_platform_and_arch_detection(self) -> None:
        self.assertEqual(PlatformDetector.normalize_arch("AMD64"), "x86_64")
        self.assertEqual(PlatformDetector.normalize_arch("aarch64"), "arm64")
        snap = PlatformDetector().collect()
        self.assertIn(snap.os_name, ("Windows", "Linux", "Darwin"))
        self.assertGreater(snap.total_ram_mb, 0)

    def test_preflight_budget_keeps_requested_ram_when_rejected(self) -> None:
        det = PlatformDetector()
        snap = PlatformSnapshot(
            "Linux", "6.1", "x86_64", "Intel", 4, 8, 8192, 3200, 100.0, 50.0,
            [], False, "3.12.0", "openjdk 17", [],
            VirtualizationStatus(True, True, "KVM", True, True, "ok"),
        )
        eng = PreflightEngine(det, host_reserve_ram_mb=1536, network_probe=lambda h, p: True)
        rep = eng.run(requested_guest_ram_mb=2048, snapshot=snap)
        self.assertEqual(rep.overall_status, PreflightStatus.BLOCKED)
        self.assertEqual(rep.budget.result, "REJECTED")
        self.assertEqual(rep.budget.required_guest_ram_mb, 2048)
        self.assertEqual(rep.budget.granted_guest_ram_mb, 0)

    def test_scheduler_grant_reject_and_release(self) -> None:
        sched = AdaptiveScheduler(avail_ram_fn=lambda: 5000, logical_cpu_fn=lambda: 8)
        g1 = sched.request("i1", 2048, 2)
        self.assertEqual(g1.status, "GRANTED")
        self.assertEqual(g1.console_port, 5554)
        g2 = sched.request("i2", 2048, 2)
        self.assertEqual(g2.status, "REJECTED")
        self.assertEqual(g2.reason, "INSUFFICIENT_HOST_MEMORY")
        sched.release("i1")
        g3 = sched.request("i3", 2048, 2)
        self.assertEqual(g3.status, "GRANTED")

    def test_fsm_forbids_invalid_transitions(self) -> None:
        adb = AdbController(Path("adb"))
        sched = AdaptiveScheduler(avail_ram_fn=lambda: 16000, logical_cpu_fn=lambda: 8)
        eng = RuntimeEngine(Path("emulator"), adb, sched)

        inst_stopped = ManagedInstance("a", "Avd", 5554, "emulator-5554", Path("a.log"), state=RuntimeState.STOPPED)
        with self.assertRaises(RuntimeErrorState):
            eng.transition(inst_stopped, RuntimeState.READY)

        inst_failed = ManagedInstance("b", "Avd", 5554, "emulator-5554", Path("b.log"), state=RuntimeState.FAILED)
        with self.assertRaises(RuntimeErrorState):
            eng.transition(inst_failed, RuntimeState.READY)

        inst_starting = ManagedInstance("c", "Avd", 5554, "emulator-5554", Path("c.log"), state=RuntimeState.STARTING)
        with self.assertRaises(RuntimeErrorState):
            eng.transition(inst_starting, RuntimeState.READY)

    def test_adb_parsing_and_strict_serial(self) -> None:
        adb = AdbController(
            Path("adb"),
            run_cmd=lambda c, t: (0, "List of devices attached\nemulator-5554 device model:Pixel_7\nR58M123 unauthorized\n", ""),
        )
        devs = adb.enumerate_devices()
        self.assertEqual(len(devs), 2)
        self.assertTrue(devs[0].is_emulator)
        self.assertFalse(devs[1].is_emulator)
        with self.assertRaises(AdbError):
            adb.run_scoped("", ["shell", "id"])

    def test_zip_slip_prevented(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            zpath = Path(td) / "evil.zip"
            with zipfile.ZipFile(zpath, "w") as zf:
                zf.writestr("../../outside.txt", b"pwn")
            with self.assertRaises(ValueError):
                safe_extract_zip(zpath, Path(td) / "out")

    def test_sdk_license_requires_explicit_flag(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            prov = SdkProvisioner(Path(td), DownloadManager(Path(td) / "cache"), {})
            with self.assertRaises(SdkError) as ctx:
                prov.accept_licenses(explicit_consent=False)
            self.assertEqual(ctx.exception.code, "LICENSE_ACCEPTANCE_REQUIRED")

    def test_avd_config_drift_and_rollback(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            avd_home = Path(td)
            (avd_home / "AppQA_API34.avd").mkdir()
            (avd_home / "AppQA_API34.ini").write_text("path=x\n", encoding="utf-8")
            (avd_home / "AppQA_API34.avd" / "config.ini").write_text("hw.ramSize=1024\n", encoding="utf-8")

            mgr = AvdManager(None, avd_home=avd_home)
            prof = load_profile(ROOT_DIR / "profiles", "standard")
            self.assertTrue(mgr.detect_drift("AppQA_API34", prof))
            mgr.apply_config("AppQA_API34", prof)
            self.assertFalse(mgr.detect_drift("AppQA_API34", prof))
            self.assertTrue(mgr.rollback_config("AppQA_API34"))
            self.assertEqual(mgr.read_config("AppQA_API34")["hw.ramSize"], "1024")

    def test_state_atomic_migration_and_redaction(self) -> None:
        self.assertIn("[REDACTED]", redact_sensitive("token=abc123secret password=hunter2"))
        with tempfile.TemporaryDirectory() as td:
            mgr = StateManager(Path(td))
            st = mgr.load()
            self.assertEqual(st["schema_version"], 1)
            mgr.mark_completed(st, "preflight")
            with StructuredLogger(Path(td) / "logs") as _:
                pass
            logger = StructuredLogger(Path(td) / "logs")
            entry = logger.log("INFO", "test", "op", "OK", message="Authorization: Bearer mysecrettoken")
            logger.close()
            self.assertNotIn("mysecrettoken", entry["message"])


if __name__ == "__main__":
    unittest.main()

