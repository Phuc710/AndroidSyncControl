"""Negative and regression tests covering all failure modes and invariants."""

from __future__ import annotations

from pathlib import Path
import sys
import tempfile
import unittest
import zipfile

ROOT_DIR = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT_DIR / "src"))

from adb.controller import AdbController, AdbError  # noqa: E402
from applications.installer import AppInstallError, AppInstaller, AppManifestEntry  # noqa: E402
from avd.manager import AvdError, AvdManager  # noqa: E402
from config.settings import load_profile  # noqa: E402
from platform.detector import PlatformDetector, PlatformSnapshot, VirtualizationStatus  # noqa: E402
from preflight.engine import PreflightEngine, PreflightStatus  # noqa: E402
from recovery.manager import RecoveryManager  # noqa: E402
from runtime.engine import ManagedInstance, RuntimeEngine, RuntimeErrorState  # noqa: E402
from runtime.scheduler import AdaptiveScheduler  # noqa: E402
from state.manager import StateLockError, StateManager  # noqa: E402


class TestNegativeAndRegression(unittest.TestCase):
    def test_insufficient_ram_and_disk(self) -> None:
        sched = AdaptiveScheduler(avail_ram_fn=lambda: 1000, logical_cpu_fn=lambda: 4)
        self.assertEqual(sched.request("a", 2048, 2).reason, "INSUFFICIENT_HOST_MEMORY")
        sched2 = AdaptiveScheduler(avail_ram_fn=lambda: 16000, logical_cpu_fn=lambda: 4)
        self.assertEqual(sched2.request("b", 2048, 2, available_disk_gb=1.0, min_disk_gb=5.0).reason, "INSUFFICIENT_DISK_SPACE")

    def test_missing_virtualization_blocks_preflight(self) -> None:
        snap = PlatformSnapshot(
            "Windows", "11", "x86_64", "AMD", 6, 12, 16384, 10000, 100.0, 50.0,
            [], False, "3.12", "java 17", [],
            VirtualizationStatus(False, False, "WHPX", False, None, "disabled"),
        )
        rep = PreflightEngine(PlatformDetector(), network_probe=lambda h, p: True).run(snapshot=snap)
        self.assertEqual(rep.overall_status, PreflightStatus.BLOCKED)

    def test_offline_and_unauthorized_device(self) -> None:
        adb_off = AdbController(Path("adb"), run_cmd=lambda c, t: (1, "", "error: device offline"))
        with self.assertRaises(AdbError) as c1:
            adb_off.run_scoped("emulator-5554", ["shell", "id"])
        self.assertEqual(c1.exception.code, "ADB_OFFLINE")

        adb_unauth = AdbController(Path("adb"), run_cmd=lambda c, t: (1, "", "error: device unauthorized"))
        with self.assertRaises(AdbError) as c2:
            adb_unauth.run_scoped("emulator-5554", ["shell", "id"])
        self.assertEqual(c2.exception.code, "ADB_UNAUTHORIZED")

    def test_invalid_apk_and_unsupported_abi(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            bad_apk = Path(td) / "corrupt.apk"
            bad_apk.write_bytes(b"not a zip")
            inst = AppInstaller(AdbController(Path("adb")))
            with self.assertRaises(AppInstallError) as c1:
                inst.install("emulator-5554", AppManifestEntry("Bad", "com.bad", str(bad_apk)), guest_abis=["x86_64"])
            self.assertEqual(c1.exception.code, "INVALID_APK")

            arm_apk = Path(td) / "arm.apk"
            with zipfile.ZipFile(arm_apk, "w") as zf:
                zf.writestr("lib/arm64-v8a/liba.so", b"elf")
            with self.assertRaises(AppInstallError) as c2:
                inst.install("emulator-5554", AppManifestEntry("Arm", "com.arm", str(arm_apk)), guest_abis=["x86_64"])
            self.assertEqual(c2.exception.code, "ABI_INCOMPATIBLE")

    def test_corrupted_state_and_concurrent_lock(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            mgr = StateManager(Path(td))
            mgr.state_file.write_text("{broken", encoding="utf-8")
            st = mgr.load()
            self.assertEqual(st["last_error"]["code"], "CORRUPTED_STATE_RESET")

            with mgr.operation_lock(timeout_sec=1.0):
                with self.assertRaises(StateLockError):
                    with mgr.operation_lock(timeout_sec=0.3):
                        pass

    def test_avd_delete_requires_confirmation_and_recovery_bounded(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            mgr = AvdManager(None, avd_home=Path(td))
            with self.assertRaises(AvdError) as ctx:
                mgr.delete("AppQA_API34", confirmed=False)
            self.assertEqual(ctx.exception.code, "CONFIRMATION_REQUIRED")

            rec = RecoveryManager().recover("INSUFFICIENT_HOST_MEMORY")
            self.assertFalse(rec.recovered)

    def test_boot_timeout_and_crash_release_resources(self) -> None:
        class CrashProc:
            pid = 777
            returncode = 1
            def poll(self): return 1

        sched = AdaptiveScheduler(avail_ram_fn=lambda: 16000, logical_cpu_fn=lambda: 8)
        grant = sched.request("c1", 2048, 2)
        eng = RuntimeEngine(Path("emu"), AdbController(Path("adb")), sched, popen_fn=lambda *a, **k: CrashProc(), sleep_fn=lambda _: None)
        with tempfile.TemporaryDirectory() as td:
            inst = ManagedInstance("c1", "Avd", 5554, "emulator-5554", Path(td) / "c.log")
            with self.assertRaises(RuntimeErrorState) as ctx:
                eng.start(inst, grant, boot_timeout_sec=5)
            self.assertEqual(ctx.exception.code, "EMULATOR_CRASHED")
            self.assertEqual(len(sched.active_grants()), 0)


if __name__ == "__main__":
    unittest.main()

