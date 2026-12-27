"""Integration tests for SDK, AVD, Runtime 10-gate boot, App install/QA, and Resume."""

from __future__ import annotations

from pathlib import Path
import sys
import tempfile
import unittest
import zipfile

ROOT_DIR = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT_DIR / "src"))

from adb.controller import AdbController  # noqa: E402
from applications.health import AppHealthChecker  # noqa: E402
from applications.installer import AppInstaller, AppManifestEntry  # noqa: E402
from avd.manager import AvdManager  # noqa: E402
from config.settings import load_profile  # noqa: E402
from platform.detector import PlatformDetector  # noqa: E402
from preflight.engine import PreflightEngine  # noqa: E402
from runtime.engine import ManagedInstance, RuntimeEngine, RuntimeState  # noqa: E402
from runtime.scheduler import AdaptiveScheduler  # noqa: E402
from sdk.provisioner import DownloadManager, SdkProvisioner  # noqa: E402
from state.manager import StateManager  # noqa: E402


class TestIntegrationAll(unittest.TestCase):
    def test_real_host_preflight_and_sdk_discovery(self) -> None:
        """[REAL] Collects live host metrics and discovers installed SDKs."""
        det = PlatformDetector()
        rep = PreflightEngine(det).run(requested_guest_ram_mb=3072)
        self.assertIn(rep.overall_status.value, ("PASS", "WARNING", "FAILED", "BLOCKED"))
        self.assertEqual(rep.budget.required_guest_ram_mb, 3072)

    def test_sdk_avd_runtime_10_gates_and_app_qa(self) -> None:
        """[MOCKED SDK/ADB/PROC + REAL FS/APK] Full pipeline integration."""
        class FakeProc:
            pid = 4242
            returncode = None
            def poll(self): return None
            def terminate(self): self.returncode = 0
            def wait(self, timeout=None): return 0

        def fake_adb(cmd, timeout):
            s = " ".join(cmd)
            if "devices -l" in s:
                return 0, "List of devices attached\nemulator-5554 device model:Pixel_7\n", ""
            if "sys.boot_completed" in s or "dev.bootcomplete" in s:
                return 0, "1", ""
            if "pm path android" in s or "pm path com.example.qa" in s:
                return 0, "package:/data/app/base.apk", ""
            if "service check activity" in s:
                return 0, "Service activity: found", ""
            if "df -k /data" in s:
                return 0, "Filesystem 1K-blocks Used Available\n/dev/vda 4000000 1000000 2048000", ""
            if "ro.build.version.sdk" in s:
                return 0, "34", ""
            if "ro.product.cpu.abilist" in s:
                return 0, "x86_64,arm64-v8a", ""
            if "install -r" in s:
                return 0, "Success", ""
            if "dumpsys package com.example.qa" in s:
                return 0, "Package [com.example.qa]\n  versionCode=100", ""
            if "pm list packages -e com.example.qa" in s:
                return 0, "package:com.example.qa", ""
            if "pidof com.example.qa" in s:
                return 0, "5555", ""
            if "logcat" in s:
                return 0, "I/ActivityManager: Displayed com.example.qa", ""
            return 0, "", ""

        with tempfile.TemporaryDirectory() as td:
            td_p = Path(td)
            adb = AdbController(Path("adb"), run_cmd=fake_adb)
            sched = AdaptiveScheduler(avail_ram_fn=lambda: 16000, logical_cpu_fn=lambda: 8)
            grant = sched.request("qa1", 3072, 2)
            self.assertEqual(grant.status, "GRANTED")

            eng = RuntimeEngine(Path("emu"), adb, sched, popen_fn=lambda *a, **k: FakeProc(), sleep_fn=lambda _: None)
            inst = ManagedInstance("qa1", "AppQA_API34", 5554, "emulator-5554", td_p / "emu.log")
            eng.start(inst, grant, expected_api=34, expected_abi="x86_64", boot_timeout_sec=10)
            self.assertEqual(inst.state, RuntimeState.ANDROID_READY)

            apk = td_p / "qa.apk"
            with zipfile.ZipFile(apk, "w") as zf:
                zf.writestr("lib/x86_64/libqa.so", b"elf")

            installer = AppInstaller(adb)
            entry = AppManifestEntry("QA App", "com.example.qa", str(apk), expected_version_code="100")
            # Already installed versionCode=100 -> idempotent SKIPPED
            res_skip = installer.install("emulator-5554", entry, guest_abis=["x86_64"])
            self.assertEqual(res_skip["status"], "SKIPPED")

            # New version -> INSTALLED
            entry2 = AppManifestEntry("QA App", "com.example.qa", str(apk), expected_version_code="101")
            res_inst = installer.install("emulator-5554", entry2, guest_abis=["x86_64"])
            self.assertEqual(res_inst["status"], "INSTALLED")

            qa = AppHealthChecker(adb).check("emulator-5554", "QA App", "com.example.qa")
            self.assertEqual(qa.launch_result, "LAUNCHED")
            self.assertFalse(qa.crashed)

            eng.stop(inst)
            self.assertEqual(inst.state, RuntimeState.STOPPED)
            self.assertEqual(len(sched.active_grants()), 0)

    def test_checkpoint_resume_and_idempotent_sdk(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            td_p = Path(td)
            sdk_root = td_p / "sdk"
            sm = sdk_root / "cmdline-tools" / "latest" / "bin" / "sdkmanager.bat"
            sm.parent.mkdir(parents=True, exist_ok=True)
            sm.write_text("@echo off", encoding="utf-8")

            installed = set()
            def fake_sdk(cmd, stdin_t, timeout):
                if "--list_installed" in cmd:
                    return 0, "\n".join(installed), ""
                if "--install" in cmd:
                    installed.update(cmd[cmd.index("--install") + 1:])
                    return 0, "done", ""
                return 0, "ok", ""

            prov = SdkProvisioner(sdk_root, DownloadManager(td_p / "cache"), {}, run_cmd=fake_sdk)
            r1 = prov.provision(["platform-tools", "emulator"], accept_licenses=True)
            self.assertEqual(len(r1["newly_installed"]), 2)
            r2 = prov.provision(["platform-tools", "emulator"], accept_licenses=True)
            self.assertEqual(len(r2["newly_installed"]), 0)

            st_mgr = StateManager(td_p / "state")
            st = st_mgr.load()
            st_mgr.mark_completed(st, "sdk")
            inv = st_mgr.verify_checkpoints(st, {"sdk": lambda _: False})
            self.assertEqual(inv, ["sdk"])


if __name__ == "__main__":
    unittest.main()

