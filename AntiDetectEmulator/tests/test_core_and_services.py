"""Unit tests for AntiDetectEmulator core & services (SC-12.3 isolated test fixtures)."""
from __future__ import annotations

import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

from src.core.adb_client import AdbClient, CommandResult
from src.core.config_loader import ConfigLoader
from src.services.avd_manager import AvdManager
from src.services.device_factory import DeviceFactory, _luhn_checksum
from src.services.gpu_spoof_service import GpuSpoofService
from src.services.instance_manager import AvdInstanceManager
from src.services.profile_applier import ProfileApplier
from src.services.qa_verifier import QaVerifier
from src.services.sensor_battery_daemon import SensorBatteryDaemon
from src.services.vcam_manager import VCamManager


class FakeAdbClient(AdbClient):
    """Test-only fake ADB client isolated strictly inside tests/ (SC-12.3)."""

    def __init__(self, responses: dict[str, str] | None = None):
        super().__init__(Path("nonexistent_adb"))
        self.responses = responses or {}
        self.calls: list[tuple[str, tuple[str, ...]]] = []

    def shell(self, serial: str, command: str, as_root: bool = False) -> CommandResult:
        self.calls.append(("shell", (serial, command)))
        for k, v in self.responses.items():
            if k in command:
                return CommandResult(0, v, "")
        return CommandResult(0, "", "")

    def emu(self, serial: str, *emu_args: str) -> CommandResult:
        self.calls.append(("emu", (serial, *emu_args)))
        return CommandResult(0, "OK", "")

    def getprop(self, serial: str, prop: str) -> str:
        return self.responses.get(prop, "")


class TestAntiDetectEmulator(unittest.TestCase):
    def setUp(self):
        self.loader = ConfigLoader()

    def test_load_all_three_chipset_profiles(self):
        profiles = self.loader.list_profiles()
        self.assertTrue({"exynos_2400", "mediatek_dimensity9200", "snapdragon_sm8550", "real_redmi_note13_sapphire"}.issubset(set(profiles)))
        for name in profiles:
            p = self.loader.load_profile(name)
            self.assertTrue(p.gpu["gl_renderer"])
            self.assertNotIn("swiftshader", p.gpu["gl_renderer"].lower())
            self.assertGreaterEqual(len(p.cpu["clusters"]), 2)

    def test_avd_manager_ini_patch_and_launch_cmd(self):
        prof = self.loader.load_profile("snapdragon_sm8550")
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

    def test_profile_applier_csprng_and_cpufreq(self):
        prof = self.loader.load_profile("mediatek_dimensity9200")
        applier = ProfileApplier(self.loader, FakeAdbClient())
        id1 = applier.generate_identity()
        id2 = applier.generate_identity()
        self.assertEqual(len(id1.ssaid), 16)
        self.assertNotEqual(id1.ssaid, id2.ssaid)
        self.assertNotEqual(id1.wifi_mac, id2.wifi_mac)

        rp = applier.build_resetprop_commands(prof, id1)
        self.assertTrue(any("ro.soc.model" in c and "MT6985" in c for c in rp))

        script = applier.build_cpufreq_script(prof)
        self.assertIn("cpuinfo_max_freq", script)
        self.assertIn("3050000", script)

    def test_sensor_and_battery_daemon_simulation(self):
        prof = self.loader.load_profile("exynos_2400")
        fake_adb = FakeAdbClient()
        daemon = SensorBatteryDaemon(self.loader, fake_adb, "emulator-5554", prof)
        a1, g1 = daemon.sample_sensors()
        a2, g2 = daemon.sample_sensors()
        self.assertNotEqual(a1, a2)
        self.assertNotEqual(g1, g2)

        daemon.push_tick(include_battery=True)
        emu_cmds = [c[1] for c in fake_adb.calls if c[0] == "emu"]
        self.assertTrue(any("acceleration" in c for c in emu_cmds))
        self.assertTrue(any("capacity" in c for c in emu_cmds))

    def test_vcam_obs_selection(self):
        lines = ["Camera 'webcam0' is connected to device 'Integrated Webcam'", "Camera 'webcam1' is connected to device 'OBS Virtual Camera'"]
        self.assertEqual(VCamManager.select_obs_webcam(lines), "webcam1")

    def test_qa_verifier_detects_pass_and_fail(self):
        clean_adb = FakeAdbClient({
            "getenforce": "Enforcing",
            "ro.product.model": "SM-S918B",
            "ro.build.fingerprint": "samsung/dm3qxxx/dm3q:14/UP1A:user/release-keys",
            "ro.hardware": "qcom",
            "uname -a": "Linux localhost 5.15.123-android13-8 #1 SMP PREEMPT",
            "scaling_cur_freq": "1804800",
            "ls /dev/qemu_pipe": "ls: /dev/qemu_pipe: No such file or directory",
        })
        rep_pass = QaVerifier(self.loader, clean_adb).run_all("emulator-5554")
        self.assertTrue(rep_pass.all_passed)

        leaky_adb = FakeAdbClient({
            "getenforce": "Permissive",
            "ro.product.model": "sdk_gphone64_x86_64",
            "ro.hardware": "ranchu",
            "uname -a": "Linux goldfish",
            "scaling_cur_freq": "0",
            "ls /dev/qemu_pipe": "/dev/qemu_pipe",
        })
        rep_fail = QaVerifier(self.loader, leaky_adb).run_all("emulator-5554")
        self.assertFalse(rep_fail.all_passed)
        self.assertEqual(rep_fail.to_dict()["passed_count"], 0)

    def test_expand_candidates_resolves_relative_portable_sdk(self):
        candidates = self.loader.expand_candidates("sdk_search_candidates")
        expected_portable = (self.loader.project_root / "runtime" / "android_sdk").resolve()
        self.assertEqual(candidates[0], expected_portable)

    def test_device_factory_unlimited_spawn_luhn_and_dedup(self):
        factory = DeviceFactory(self.loader)
        with tempfile.TemporaryDirectory() as td:
            factory.generated_dir = Path(td)
            factory.history_path = Path(td) / "_identity_history.json"

            spawned = [
                factory.spawn(chipset="Snapdragon", save=True),
                factory.spawn(chipset="MediaTek", save=True),
                factory.spawn(chipset="Exynos", save=True),
                factory.spawn(chipset="random", save=True),
            ]
            ssaids = {d["identity"]["ssaid"] for d in spawned}
            imeis = {d["identity"]["imei"] for d in spawned}
            self.assertEqual(len(ssaids), 4)
            self.assertEqual(len(imeis), 4)

            for d in spawned:
                imei = d["identity"]["imei"]
                self.assertEqual(len(imei), 15)
                self.assertTrue(imei.isdigit())
                self.assertEqual(imei[-1], _luhn_checksum(imei[:-1]))
                ouis = factory.catalog["oui_prefixes"][d["brand"]]
                self.assertTrue(any(d["identity"]["wifi_mac"].startswith(o.lower()) for o in ouis))
                saved_path = Path(d["_saved_path"])
                self.assertTrue(saved_path.is_file())
                loaded = self.loader.load_profile(str(saved_path))
                self.assertEqual(loaded.profile_id, d["profile_id"])

    def test_mobile_gpu_spoof_service_all_three_vendors(self):
        gpu_svc = GpuSpoofService(self.loader, FakeAdbClient())
        expectations = [
            ("snapdragon_sm8550", "Qualcomm", "Adreno (TM) 740", 0x5143, "adreno"),
            ("mediatek_dimensity9200", "ARM", "Mali-G715-Immortalis MC11", 0x13B5, "mali"),
            ("exynos_2400", "Samsung Electronics Co., Ltd.", "Samsung Xclipse 940", 0x144D, "samsung"),
        ]
        for prof_name, vendor, renderer_sub, vk_vendor_id, hal_var in expectations:
            prof = self.loader.load_profile(prof_name)
            cfg = gpu_svc.build_runtime_gpu_config(prof)
            self.assertEqual(cfg["gl_vendor"], vendor)
            self.assertIn(renderer_sub, cfg["gl_renderer"])
            self.assertEqual(cfg["vulkan_vendor_id"], vk_vendor_id)
            self.assertEqual(cfg["egl_variant"], hal_var)

            hal_script = gpu_svc.build_hal_rename_script(prof)
            self.assertIn(f"vulkan.{hal_var}.so", hal_script)
            self.assertIn(f"resetprop ro.hardware.egl '{hal_var}'", hal_script)
            self.assertIn("resetprop --delete ro.hardware.gralloc", hal_script)

            angle_cmds = gpu_svc.build_angle_override_commands(prof)
            self.assertTrue(any("debug.angle.gl_renderer" in c for c in angle_cmds))
            self.assertTrue(any("OpenGL ES 3.1" in c for c in angle_cmds))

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
        prof = self.loader.load_profile("real_redmi_note13_sapphire")
        hw, sw, rt = mgr.extract_three_tier_config(prof)
        self.assertEqual(hw["width"], 1080)
        self.assertEqual(hw["dpi"], 440)
        self.assertEqual(sw["timezone"], "Asia/Ho_Chi_Minh")

        ini_patch = mgr.build_instance_ini_patch(prof, hw, rt)
        self.assertEqual(ini_patch["hw.lcd.density"], "440")
        self.assertEqual(ini_patch["hw.ramSize"], "2048")

        rt["proxy"] = "127.0.0.1:8888"
        res = mgr.apply_software_and_runtime("emulator-5554", sw, rt)
        self.assertEqual(res["proxy_set"], "127.0.0.1:8888")

        cloned = mgr.capture_real_device_profile("94dbfe7f", save=False)
        self.assertEqual(cloned["model"], "23129RAA4G")
        self.assertEqual(cloned["gpu"]["gl_renderer"], "Adreno (TM) 610")


if __name__ == "__main__":
    unittest.main()

