"""Unit tests for AntiDetectEmulator core & services (SC-12.3 isolated test fixtures)."""
from __future__ import annotations

import socket
import sys
import tempfile
import threading
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

from src.core.adb_client import AdbClient, CommandResult
from src.core.config_loader import ConfigLoader
from src.services.avd_manager import AvdManager
from src.services.gpu_spoof_service import GpuSpoofService
from src.services.instance_manager import AvdInstanceManager
from src.services.profile_applier import ProfileApplier
from src.services.qa_verifier import QaVerifier
from src.services.sensor_battery_daemon import (
    EmulatorConsoleTransport,
    MotionSample,
    SensorBatteryDaemon,
    compute_ocv_voltage_mv,
)
from src.services.vcam_manager import VCamManager


class FakeAdbClient(AdbClient):
    """Test-only fake ADB client isolated strictly inside tests/ (SC-12.3)."""

    def __init__(self, responses: dict[str, str] | None = None):
        super().__init__(Path("nonexistent_adb"))
        self.responses = responses or {}
        self.calls: list[tuple[str, tuple[str, ...]]] = []
        self.pushed: dict[str, str] = {}

    def shell(self, serial: str, command: str, as_root: bool = False) -> CommandResult:
        self.calls.append(("shell", (serial, command)))
        for k, v in self.responses.items():
            if k in command:
                return CommandResult(0, v, "")
        return CommandResult(0, "", "")

    def emu(self, serial: str, *emu_args: str) -> CommandResult:
        self.calls.append(("emu", (serial, *emu_args)))
        return CommandResult(0, "OK", "")

    def push(self, serial: str, local_path: Path | str, remote_path: str) -> CommandResult:
        self.calls.append(("push", (serial, str(local_path), remote_path)))
        p = Path(local_path)
        self.pushed[remote_path] = p.read_text(encoding="utf-8", errors="replace") if p.is_file() else ""
        return CommandResult(0, "1 file pushed", "")

    def getprop(self, serial: str, prop: str) -> str:
        return self.responses.get(prop, "")


class TestAntiDetectEmulator(unittest.TestCase):
    def setUp(self):
        self.loader = ConfigLoader()

    def test_load_single_master_profile(self):
        profiles = self.loader.list_profiles()
        self.assertEqual(profiles, ["real_redmi_note13_sapphire"])
        p = self.loader.load_master_profile()
        self.assertEqual(p.profile_id, "real_redmi_note13_sapphire")
        self.assertEqual(p.cpu["cores"], 8)
        self.assertEqual(p.gpu["gl_renderer"], "Adreno (TM) 610")
        self.assertNotIn("swiftshader", p.gpu["gl_renderer"].lower())

    def test_avd_manager_ini_patch_and_launch_cmd(self):
        prof = self.loader.load_master_profile()
        mgr = AvdManager(self.loader, FakeAdbClient())
        with tempfile.TemporaryDirectory() as td:
            ini = Path(td) / "config.ini"
            mgr.apply_ini_patch(ini, mgr.build_config_ini_patch(prof))
            txt = ini.read_text(encoding="utf-8")
            self.assertIn("hw.gpu.mode=angle_indirect", txt)
            self.assertIn("hw.camera.back=emulated", txt)

            adv = mgr.write_advanced_features(Path(td))
            self.assertIn("HostComposition=on", adv.read_text(encoding="utf-8"))

        cmd = mgr.build_launch_command("emulator.exe", "TestAVD", kernel_path="bzImage", headless=True)
        self.assertIn("-kernel", cmd)
        self.assertIn("-no-window", cmd)
        self.assertIn("angle_indirect", cmd)
        self.assertEqual(mgr.resolve_gpu_mode("host"), "host")
        self.assertEqual(mgr.resolve_gpu_mode("angle_indirect"), "angle_indirect")

    def test_profile_applier_csprng_and_cpufreq(self):
        prof = self.loader.load_master_profile()
        applier = ProfileApplier(self.loader, FakeAdbClient())
        id1 = applier.generate_identity()
        id2 = applier.generate_identity()
        self.assertEqual(len(id1.ssaid), 16)
        self.assertNotEqual(id1.ssaid, id2.ssaid)
        self.assertNotEqual(id1.wifi_mac, id2.wifi_mac)

        rp = applier.build_resetprop_commands(prof, id1)
        self.assertTrue(any("ro.soc.model" in c and "SM6225" in c for c in rp))

        script = applier.build_cpufreq_script(prof)
        self.assertIn("cpuinfo_max_freq", script)
        self.assertIn("2803200", script)

        svc_script = applier.build_boot_service_script(prof)
        self.assertIn("ro.boot.qemu.virtiowifi", svc_script)
        self.assertIn("Redmi 23129RAA4G", svc_script)
        self.assertIn("cpufreq_loop.pid", svc_script)
        self.assertIn("scaling_cur_freq", svc_script)

    def test_sensor_and_battery_daemon_simulation(self):
        prof = self.loader.load_master_profile()
        fake_adb = FakeAdbClient()
        daemon = SensorBatteryDaemon(self.loader, fake_adb, "emulator-5554", prof, use_console_socket=False)
        a1, g1 = daemon.sample_sensors()
        a2, g2 = daemon.sample_sensors()
        self.assertNotEqual(a1, a2)
        self.assertNotEqual(g1, g2)

        daemon.push_tick(include_battery=True)
        emu_cmds = [c[1] for c in fake_adb.calls if c[0] == "emu"]
        shell_cmds = [c[1][1] for c in fake_adb.calls if c[0] == "shell"]
        self.assertTrue(any("acceleration" in c for c in emu_cmds))
        self.assertTrue(any("magnetic-field" in c for c in emu_cmds))
        self.assertTrue(any("light" in c for c in emu_cmds))
        self.assertTrue(any("proximity" in c for c in emu_cmds))
        self.assertTrue(any("pressure" in c for c in emu_cmds))
        self.assertTrue(any("usb" in c and "off" in c for c in emu_cmds))
        self.assertTrue(any("capacity" in c for c in emu_cmds))
        self.assertTrue(any("dumpsys battery set temp" in c for c in shell_cmds))
        self.assertTrue(any("dumpsys battery set voltage" in c for c in shell_cmds))

        # Quantitative 6-DOF time-series check (25 ticks) + Li-ion OCV monotonicity + touch/diurnal physics
        daemon.trigger_touch_impulse(0.20)
        self.assertLess(daemon._touch_impulse_z, 0.0)
        series = [daemon.sample_kinematics(dt_sec=0.06) for _ in range(25)]
        self.assertAlmostEqual(daemon._touch_impulse_z, 0.0, places=2)
        self.assertLess(SensorBatteryDaemon.diurnal_light_target(2), SensorBatteryDaemon.diurnal_light_target(12))
        motion_gate = QaVerifier.validate_motion_series(series)
        self.assertTrue(motion_gate.passed, motion_gate)
        self.assertLess(compute_ocv_voltage_mv(15, False), compute_ocv_voltage_mv(50, False))
        self.assertLess(compute_ocv_voltage_mv(50, False), compute_ocv_voltage_mv(95, False))
        self.assertGreater(compute_ocv_voltage_mv(50, True), compute_ocv_voltage_mv(50, False))

    def test_persistent_tcp_console_socket_zero_adb_spawn(self):
        received: list[str] = []
        srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        srv.bind(("127.0.0.1", 0))
        port = srv.getsockname()[1]
        srv.listen(1)

        def _mock_console():
            conn, _ = srv.accept()
            with conn:
                conn.sendall(b"Android Console: type 'help'\r\nOK\r\n")
                rfile = conn.makefile("r", encoding="utf-8")
                for line in rfile:
                    line = line.strip()
                    if not line:
                        continue
                    received.append(line)
                    conn.sendall(b"OK\r\n")
                    if len(received) >= 7:  # 1 auth + 6 sensor cmds
                        break
            srv.close()

        t = threading.Thread(target=_mock_console, daemon=True)
        t.start()

        with tempfile.TemporaryDirectory() as td:
            tok = Path(td) / ".emulator_console_auth_token"
            tok.write_text("test_secret_token", encoding="utf-8")

            fake_adb = FakeAdbClient()
            prof = self.loader.load_master_profile()
            daemon = SensorBatteryDaemon(self.loader, fake_adb, f"emulator-{port}", prof, use_console_socket=True)
            daemon._console = EmulatorConsoleTransport(f"emulator-{port}", token_path=tok)
            daemon.push_tick(include_battery=False)
            daemon.stop()

        t.join(timeout=3)
        self.assertEqual(received[0], "auth test_secret_token")
        self.assertEqual(len(received), 7)
        self.assertTrue(any(r.startswith("sensor set acceleration ") for r in received))
        self.assertTrue(any(r.startswith("sensor set pressure ") for r in received))
        # Zero adb.emu process spawns when TCP socket succeeds!
        self.assertEqual([c for c in fake_adb.calls if c[0] == "emu"], [])

    def test_vcam_obs_selection(self):
        lines = ["Camera 'webcam0' is connected to device 'Integrated Webcam'", "Camera 'webcam1' is connected to device 'OBS Virtual Camera'"]
        self.assertEqual(VCamManager.select_obs_webcam(lines), "webcam1")

    def test_qa_verifier_detects_pass_and_fail(self):
        prof = self.loader.load_master_profile()
        daemon = SensorBatteryDaemon(self.loader, FakeAdbClient(), "emulator-5554", prof)
        valid_series = [daemon.sample_kinematics(dt_sec=0.35) for _ in range(15)]

        clean_adb = FakeAdbClient({
            "getenforce": "Enforcing",
            "ro.product.model": "SM-S918B",
            "ro.build.fingerprint": "samsung/dm3qxxx/dm3q:14/UP1A:user/release-keys",
            "ro.hardware": "qcom",
            "ro.boot.hardware": "qcom",
            "ro.kernel.qemu": "",
            "ro.boot.qemu": "",
            "ro.debuggable": "0",
            "ro.build.tags": "release-keys",
            "ro.boot.verifiedbootstate": "green",
            "ro.boot.flash.locked": "1",
            "uname -a": "Linux localhost 5.15.123-android13-8 #1 SMP PREEMPT",
            "scaling_cur_freq": "1804800",
            "ls /dev/qemu_pipe": "ls: /dev/qemu_pipe: No such file or directory",
            "SurfaceFlinger": "GLES: Qualcomm, Adreno (TM) 740, OpenGL ES 3.2",
            "ro.hardware.egl": "adreno",
            "ro.hardware.vulkan": "adreno",
            "antidetect_gpu.json": '{"gl_renderer": "Adreno (TM) 740"}',
            "/proc/cpuinfo": "processor\t: 0\nFeatures\t: fp asimd evtstrm aes\nHardware\t: Qualcomm SM8550",
            "ro.boot.qemu.adb.pubkey": "",
            "sys.usb.state": "mtp",
            "/proc/net/tcp": "  sl  local_address rem_address   st\n",
            "gsm.sim.operator.alpha": "Viettel",
            "dumpsys battery": "  USB powered: false\n  status: 3\n  level: 50\n  voltage: 3885\n  temperature: 332\n",
        })
        rep_pass = QaVerifier(self.loader, clean_adb).run_all("emulator-5554", motion_samples=valid_series)
        self.assertTrue(rep_pass.all_passed, rep_pass.to_dict())
        self.assertEqual(rep_pass.to_dict()["total_count"], 14)

        frozen_series = [MotionSample((0.0, 0.0, 9.8), (0.0, 0.0, 0.0), (0.0, 0.0, 0.0), 200.0, 5.0, 1013.0, "FROZEN")] * 12
        leaky_adb = FakeAdbClient({
            "getenforce": "Permissive",
            "ro.product.model": "sdk_gphone64_x86_64",
            "ro.hardware": "ranchu",
            "ro.kernel.qemu": "1",
            "ro.debuggable": "1",
            "ro.build.tags": "test-keys",
            "ro.boot.verifiedbootstate": "orange",
            "ro.boot.flash.locked": "0",
            "uname -a": "Linux goldfish",
            "scaling_cur_freq": "0",
            "ls /dev/qemu_pipe": "/dev/qemu_pipe",
            "SurfaceFlinger": "GLES: Google, Android Emulator OpenGL ES Translator (SwiftShader)",
            "ro.hardware.egl": "emulation",
            "ro.hardware.vulkan": "ranchu",
            "antidetect_gpu.json": "",
            "/proc/cpuinfo": "vendor_id : AuthenticAMD\nflags : fpu hypervisor",
            "ro.boot.qemu.adb.pubkey": "QAAA...",
            "sys.usb.state": "adb",
            "/proc/net/tcp": "  0: 00000000:15B3 00000000:0000 0A",
            "gsm.sim.operator.alpha": "Android",
            "dumpsys battery": "  USB powered: true\n  status: 3\n  level: 100\n  voltage: 5000\n  temperature: 250\n",
        })
        rep_fail = QaVerifier(self.loader, leaky_adb).run_all("emulator-5554", motion_samples=frozen_series)
        self.assertFalse(rep_fail.all_passed)
        self.assertEqual(rep_fail.to_dict()["passed_count"], 0)

        # Explicitly verify PC GPU leak (NVIDIA RTX 3050) fails QA-GPU-RENDERER
        pc_gpu_adb = FakeAdbClient({
            "SurfaceFlinger": "GLES: NVIDIA Corporation, NVIDIA GeForce RTX 3050 Laptop GPU/PCIe/SSE2, OpenGL ES 3.2",
            "ro.hardware.egl": "adreno",
            "ro.hardware.vulkan": "adreno",
        })
        pc_gpu_rep = QaVerifier(self.loader, pc_gpu_adb).run_all("emulator-5554", motion_samples=valid_series)
        gpu_gate = next(c for c in pc_gpu_rep.checks if c.code == "QA-GPU-RENDERER")
        self.assertFalse(gpu_gate.passed)

    def test_profile_and_gpu_apply_to_device_wiring(self):
        prof = self.loader.load_master_profile()
        ident = ProfileApplier.generate_identity()
        fake_adb = FakeAdbClient({
            "settings get secure android_id": ident.ssaid,
            "cat /data/local/tmp/antidetect_gpu.json": f'{{"gl_renderer": "{prof.gpu["gl_renderer"]}"}}',
        })

        applier = ProfileApplier(self.loader, fake_adb)
        res = applier.apply_to_device("emulator-5554", prof, identity=ident)
        self.assertTrue(res["push_ok"])
        self.assertTrue(res["resetprop_ok"])
        self.assertTrue(res["cpufreq_deployed"])
        self.assertTrue(res["ssaid_xml_cleaned"])
        self.assertTrue(res["ssaid_verified"])
        self.assertIn(res["carrier"]["alpha"], ("Viettel", "VINAPHONE", "MobiFone"))

        # Verify qemu props are DELETED (not set to "0"), carrier & ARM64 cpuinfo + battery relabel exist
        rp_cmds = applier.build_resetprop_commands(prof, ident)
        self.assertTrue(any("resetprop --delete ro.kernel.qemu" in c for c in rp_cmds))
        self.assertTrue(any("resetprop --delete ro.boot.qemu.adb.pubkey" in c for c in rp_cmds))
        self.assertTrue(any('ro.build.tags "release-keys"' in c for c in rp_cmds))
        self.assertTrue(any("gsm.sim.operator.numeric" in c for c in rp_cmds))

        cpuinfo = applier.build_arm64_cpuinfo(prof)
        self.assertIn("CPU architecture: 8", cpuinfo)
        self.assertNotIn("hypervisor", cpuinfo.lower())

        cpufreq_script = applier.build_cpufreq_script(prof)
        self.assertIn("mount --bind", cpufreq_script)
        self.assertIn("chcon u:object_r:sysfs:s0", cpufreq_script)

        # Verify safe SUSFS split: goldfish_sync must be in redirect, NOT hidden
        self.assertNotIn("/dev/goldfish_sync", self.loader.settings["antidetect"]["susfs_hidden_paths"])
        self.assertTrue(any(
            e["target"] == "/dev/goldfish_sync"
            for e in self.loader.settings["antidetect"]["susfs_redirect_paths"]
        ))

        gpu_svc = GpuSpoofService(self.loader, fake_adb)
        gpu_res = gpu_svc.apply_to_device("emulator-5554", prof)
        self.assertTrue(gpu_res["push_ok"])
        self.assertTrue(gpu_res["hal_module_deployed"])
        self.assertEqual(set(gpu_res["native_so_deployed"]), {"x86_64", "arm64-v8a"})
        self.assertTrue(gpu_res["gpu_config_verified"])
        self.assertEqual(gpu_res["angle_commands_ok"], 5)

    def test_expand_candidates_resolves_relative_portable_sdk(self):
        candidates = self.loader.expand_candidates("sdk_search_candidates")
        expected_portable = (self.loader.project_root / "runtime" / "android_sdk").resolve()
        self.assertEqual(candidates[0], expected_portable)

    def test_mobile_gpu_spoof_service_master_adreno_610(self):
        gpu_svc = GpuSpoofService(self.loader, FakeAdbClient())
        prof = self.loader.load_master_profile()
        cfg = gpu_svc.build_runtime_gpu_config(prof)
        self.assertEqual(cfg["gl_vendor"], "Qualcomm")
        self.assertEqual(cfg["gl_renderer"], "Adreno (TM) 610")
        self.assertEqual(cfg["vulkan_vendor_id"], 0x5143)
        self.assertEqual(cfg["egl_variant"], "adreno")

        hal_script = gpu_svc.build_hal_rename_script(prof)
        self.assertIn("vulkan.adreno.so", hal_script)
        self.assertIn("resetprop ro.hardware.egl 'adreno'", hal_script)
        self.assertIn("resetprop --delete ro.hardware.gralloc", hal_script)

        angle_cmds = gpu_svc.build_angle_override_commands(prof)
        self.assertTrue(any("debug.angle.gl_renderer" in c for c in angle_cmds))

    def test_instance_manager_three_tier_and_real_device_clone(self):
        fake_adb = FakeAdbClient({
            "ro.product.model": "23129RAA4G",
            "ro.product.brand": "Redmi",
            "ro.product.manufacturer": "Xiaomi",
            "ro.product.device": "sapphire",
            "ro.product.board": "bengal",
            "ro.hardware": "qcom",
            "ro.soc.model": "SM6225",
            "ro.build.version.sdk": "34",
            "ro.build.version.release": "14",
            "ro.build.fingerprint": "Redmi/sapphire_global/sapphire:14/UKQ1:user/release-keys",
            "wm size": "Physical size: 1080x2400",
            "wm density": "Physical density: 440",
            "SurfaceFlinger": "GLES: Qualcomm, Adreno (TM) 610, OpenGL ES 3.2 V@0615.77",
            "settings get global http_proxy": "127.0.0.1:8888",
        })
        mgr = AvdInstanceManager(self.loader, fake_adb)
        prof = self.loader.load_master_profile()
        hw, sw, rt = mgr.extract_three_tier_config(prof)
        self.assertEqual(hw["width"], 1080)
        self.assertEqual(hw["dpi"], 440)
        self.assertEqual(hw["ram_mb"], 4096)
        self.assertEqual(sw["timezone"], "Asia/Ho_Chi_Minh")

        ini_patch = mgr.build_instance_ini_patch(prof, hw, rt)
        self.assertEqual(ini_patch["hw.lcd.density"], "440")
        self.assertEqual(ini_patch["hw.ramSize"], "4096")

        rt["proxy"] = "127.0.0.1:8888"
        res = mgr.apply_software_and_runtime("emulator-5554", sw, rt)
        self.assertEqual(res["proxy_set"], "127.0.0.1:8888")

        cloned = mgr.capture_real_device_profile("94dbfe7f", save=False)
        self.assertEqual(cloned["model"], "23129RAA4G")
        self.assertEqual(cloned["gpu"]["gl_renderer"], "Adreno (TM) 610")


if __name__ == "__main__":
    unittest.main()

