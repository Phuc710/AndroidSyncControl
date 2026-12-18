"""AntiDetectEmulator — Clean Single-Master PC Control UI (1 Standard Profile -> 1 Master AVD_01)."""
from __future__ import annotations

import json
import os
import subprocess
import threading
import tkinter as tk
from pathlib import Path
from tkinter import messagebox, ttk

from ..core.adb_client import AdbClient
from ..core.config_loader import ConfigLoader
from ..core.host_probe import HostProbe
from ..services.avd_manager import AvdManager
from ..services.gpu_spoof_service import GpuSpoofService
from ..services.instance_manager import AvdInstanceManager
from ..services.profile_applier import ProfileApplier
from ..services.qa_verifier import QaVerifier
from ..services.sensor_battery_daemon import SensorBatteryDaemon


class AntiDetectDesktopApp(tk.Tk):
    def __init__(self):
        super().__init__()
        self.loader = ConfigLoader()
        avd_def = self.loader.settings["avd_defaults"]
        self.master_profile: str = avd_def.get("master_profile", "real_redmi_note13_sapphire")
        self.master_avd: str = avd_def.get("master_avd", "AVD_01")
        self.master_snapshot: str = avd_def.get("master_snapshot", "clean_ready")

        self.title(f"AntiDetectEmulator — Master Device Control ({self.master_avd})")
        self.geometry("1080x640")
        self.configure(bg="#0d1117")

        self.adb = AdbClient(
            self.loader.resolve_path("canonical_adb"),
            timeout_sec=self.loader.settings["timeouts"]["adb_command_sec"],
        )
        self.avd_mgr = AvdManager(self.loader, self.adb)
        self.inst_mgr = AvdInstanceManager(self.loader, self.adb)
        self.gpu_svc = GpuSpoofService(self.loader, self.adb)
        self.applier = ProfileApplier(self.loader, self.adb)
        self.verifier = QaVerifier(self.loader, self.adb)

        self._emu_proc: subprocess.Popen | None = None
        self._sensor_daemon: SensorBatteryDaemon | None = None

        self._build_styles()
        self._build_layout()
        self._load_master_summary()
        self._run_async(self._refresh_status)

    def _build_styles(self) -> None:
        style = ttk.Style(self)
        style.theme_use("clam")
        style.configure("TFrame", background="#0d1117")
        style.configure("Card.TFrame", background="#161b22")
        style.configure("TLabel", background="#0d1117", foreground="#e6edf3", font=("Segoe UI", 10))
        style.configure("Card.TLabel", background="#161b22", foreground="#e6edf3", font=("Segoe UI", 10))
        style.configure("Muted.TLabel", background="#161b22", foreground="#8b949e", font=("Segoe UI", 9))
        style.configure("Title.TLabel", background="#0d1117", foreground="#58a6ff", font=("Segoe UI", 14, "bold"))
        style.configure("Section.TLabel", background="#161b22", foreground="#58a6ff", font=("Segoe UI", 10, "bold"))
        style.configure("Primary.TButton", background="#238636", foreground="#ffffff", font=("Segoe UI", 10, "bold"), padding=(10, 6))
        style.map("Primary.TButton", background=[("active", "#2ea043")])
        style.configure("Action.TButton", background="#1f6feb", foreground="#ffffff", font=("Segoe UI", 9, "bold"), padding=(8, 6))
        style.map("Action.TButton", background=[("active", "#388bfd")])
        style.configure("Danger.TButton", background="#da3633", foreground="#ffffff", font=("Segoe UI", 9, "bold"), padding=(8, 6))
        style.map("Danger.TButton", background=[("active", "#f85149")])

    def _build_layout(self) -> None:
        top = ttk.Frame(self)
        top.pack(fill="x", padx=16, pady=(12, 8))
        ttk.Label(top, text="AntiDetectEmulator — Master Phone (AVD_01)", style="Title.TLabel").pack(side="left")
        self.status_badge = ttk.Label(top, text="Checking status...", foreground="#d29922")
        self.status_badge.pack(side="right")

        main = ttk.Frame(self)
        main.pack(fill="both", expand=True, padx=16, pady=(0, 14))

        # Left Panel: Single Standard 3-Tier Master Profile
        left = ttk.Frame(main, style="Card.TFrame", width=340)
        left.pack(side="left", fill="y", padx=(0, 12))
        left.pack_propagate(False)

        ttk.Label(left, text="MASTER PROFILE (1 CHUẨN DUY NHẤT)", style="Section.TLabel").pack(anchor="w", padx=14, pady=(14, 6))
        self.profile_info = tk.Text(
            left, bg="#0d1117", fg="#c9d1d9", font=("Consolas", 9),
            height=15, borderwidth=0, highlightthickness=1, highlightbackground="#30363d", padx=10, pady=8, wrap="word"
        )
        self.profile_info.pack(fill="x", padx=14, pady=(0, 10))

        ttk.Label(left, text="CẤU HÌNH RUNTIME (AVD_01)", style="Section.TLabel").pack(anchor="w", padx=14, pady=(4, 6))
        form = ttk.Frame(left, style="Card.TFrame")
        form.pack(fill="x", padx=14)

        avd_def = self.loader.settings["avd_defaults"]
        self.ram_var = tk.StringVar(value=str(avd_def.get("ram_mb", 4096)))
        self.cpu_var = tk.StringVar(value=str(avd_def.get("cpu_cores", 4)))
        self.proxy_var = tk.StringVar(value="")
        self.serial_var = tk.StringVar(value=str(avd_def.get("default_serial", "emulator-5554")))

        for row, (label, var) in enumerate([
            ("RAM (MB):", self.ram_var),
            ("CPU Cores:", self.cpu_var),
            ("Proxy (host:port):", self.proxy_var),
            ("ADB Serial:", self.serial_var),
        ]):
            ttk.Label(form, text=label, style="Muted.TLabel").grid(row=row, column=0, sticky="w", pady=4)
            ttk.Entry(form, textvariable=var, width=20).grid(row=row, column=1, sticky="ew", padx=(8, 0), pady=4)
        form.columnconfigure(1, weight=1)

        ttk.Button(left, text="Đồng bộ lại từ Máy Thật (USB)", style="Action.TButton", command=self._on_sync_real_phone).pack(fill="x", padx=14, pady=(12, 14))

        # Right Panel: Lifecycle Controls + Live Console
        right = ttk.Frame(main)
        right.pack(side="left", fill="both", expand=True)

        bar = ttk.Frame(right, style="Card.TFrame")
        bar.pack(fill="x", pady=(0, 10))

        ttk.Button(bar, text="▶ Mở Máy Ảo (Nhanh)", style="Primary.TButton", command=self._on_boot).pack(side="left", padx=(10, 4), pady=10)
        ttk.Button(bar, text="■ Tắt Máy Ảo", style="Danger.TButton", command=self._on_stop).pack(side="left", padx=4, pady=10)
        ttk.Button(bar, text="⚡ Áp dụng Profile + GPU", style="Action.TButton", command=self._on_apply).pack(side="left", padx=4, pady=10)
        self.sensor_btn = ttk.Button(bar, text="🌡️ Bật Sensor & Pin", style="Action.TButton", command=self._on_toggle_sensor)
        self.sensor_btn.pack(side="left", padx=4, pady=10)
        ttk.Button(bar, text="✅ QA Verify", style="Action.TButton", command=self._on_verify).pack(side="left", padx=4, pady=10)

        self.console = tk.Text(
            right, bg="#0d1117", fg="#c9d1d9", insertbackground="#ffffff",
            font=("Consolas", 10), wrap="word", borderwidth=0,
            highlightthickness=1, highlightbackground="#30363d", padx=12, pady=10
        )
        self.console.pack(fill="both", expand=True)

    def _log(self, msg: str, clear: bool = False) -> None:
        if clear:
            self.console.delete("1.0", "end")
        self.console.insert("end", msg + "\n")
        self.console.see("end")

    def _run_async(self, fn) -> None:
        threading.Thread(target=fn, daemon=True).start()

    def _load_master_summary(self) -> None:
        prof = self.loader.load_profile(self.master_profile)
        hw, sw, rt = self.inst_mgr.extract_three_tier_config(prof)
        gpu = self.gpu_svc.build_runtime_gpu_config(prof)
        lines = [
            f"Profile  : {prof.profile_id}",
            f"Model    : {prof.brand} {prof.model} ({prof.device})",
            f"SoC      : {prof.soc_marketing} ({prof.soc_model})",
            f"Screen   : {hw['width']}x{hw['height']} @ {hw['dpi']} DPI",
            f"Android  : {sw['android_version']} (SDK {sw['api_level']})",
            f"Locale   : {sw['locale']} | {sw['timezone']}",
            f"GL GPU   : {gpu['gl_vendor']} / {gpu['gl_renderer']}",
            f"Vulkan   : {gpu['vulkan_vendor_hex']} (HAL: {gpu['vulkan_variant']})",
            f"Host GPU : {rt['gpu_host_mode']} (AEHD v2.2)",
            f"Snapshot : {self.master_snapshot}",
        ]
        self.profile_info.configure(state="normal")
        self.profile_info.delete("1.0", "end")
        self.profile_info.insert("1.0", "\n".join(lines))
        self.profile_info.configure(state="disabled")

    def _refresh_status(self) -> None:
        rep = HostProbe(self.loader).probe()
        devs = self.adb.devices()
        emu_online = self.serial_var.get().strip() in devs
        if emu_online:
            txt, color = f"{self.master_avd} ONLINE ({self.serial_var.get().strip()}) | Ready", "#3fb950"
        elif rep.emulator_exe:
            txt, color = f"{self.master_avd} OFFLINE | AEHD Ready (Quick Boot)", "#d29922"
        else:
            txt, color = "Emulator Missing", "#f85149"
        self.after(0, lambda: self.status_badge.configure(text=txt, foreground=color))

    def _on_boot(self) -> None:
        rep = HostProbe(self.loader).probe()
        if not rep.emulator_exe or not rep.android_sdk_path:
            messagebox.showerror("Thiếu Emulator", "Không tìm thấy emulator.exe trong runtime/android_sdk.")
            return

        prof = self.loader.load_profile(self.master_profile)
        avd_home = self.loader.resolve_path("avd_home")
        avd_dir = avd_home / f"{self.master_avd}.avd"
        avd_def = self.loader.settings["avd_defaults"]
        gpu_mode = self.avd_mgr.resolve_gpu_mode(rep.recommended_gpu_mode)
        camera_back = avd_def.get("camera_back", "emulated")
        raw_kernel = str(avd_def.get("custom_kernel_path", "")).strip()
        kernel_path: str | None = None
        if raw_kernel:
            kp = Path(raw_kernel)
            if not kp.is_absolute():
                kp = (self.loader.project_root / kp).resolve()
            if kp.is_file():
                kernel_path = str(kp)

        if avd_dir.exists():
            hw, _sw, rt = self.inst_mgr.extract_three_tier_config(prof)
            hw["ram_mb"] = int(self.ram_var.get() or 2048)
            hw["cpu_cores"] = int(self.cpu_var.get() or 4)
            self.avd_mgr.apply_ini_patch(avd_dir / "config.ini", self.inst_mgr.build_instance_ini_patch(prof, hw, rt))
            self.avd_mgr.write_advanced_features(avd_dir)

        snap_dir = avd_dir / "snapshots" / self.master_snapshot
        snap_arg = self.master_snapshot if snap_dir.exists() else None
        cmd = self.avd_mgr.build_launch_command(
            rep.emulator_exe, self.master_avd, kernel_path=kernel_path, gpu_mode=gpu_mode,
            camera_back=camera_back, snapshot=snap_arg, cold_boot=False,
        )
        env = os.environ.copy()
        env["ANDROID_SDK_ROOT"] = rep.android_sdk_path
        env["ANDROID_AVD_HOME"] = str(avd_home)

        self._log(f"[+] Đang mở {self.master_avd} (Snapshot: {snap_arg or 'default_boot'})...", clear=True)
        self._log(f"CMD: {' '.join(cmd)}\n")

        def worker():
            try:
                self._emu_proc = subprocess.Popen(cmd, env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, bufsize=1)
                self.after(0, lambda: self.status_badge.configure(text=f"Booting {self.master_avd}...", foreground="#58a6ff"))
                if self._emu_proc.stdout:
                    for line in self._emu_proc.stdout:
                        self.after(0, lambda l=line.rstrip(): self._log(l))
                rc = self._emu_proc.wait()
                self.after(0, lambda: self._log(f"\n[Emulator stopped, code={rc}]"))
                self._refresh_status()
            except Exception as exc:
                self.after(0, lambda: self._log(f"[!] Lỗi khởi chạy: {exc}"))

        self._run_async(worker)

    def _on_stop(self) -> None:
        serial = self.serial_var.get().strip()
        if self._sensor_daemon:
            self._sensor_daemon.stop()
            self._sensor_daemon = None
            self.sensor_btn.configure(text="🌡️ Bật Sensor & Pin")
        self._log("[+] Đang lưu snapshot và tắt máy ảo...")

        def worker():
            self.adb.emu(serial, "avd", "snapshot", "save", self.master_snapshot)
            self.adb.emu(serial, "kill")
            if self._emu_proc and self._emu_proc.poll() is None:
                self._emu_proc.terminate()
            self.after(0, lambda: self._log("[+] Đã tắt máy ảo an toàn."))
            self._refresh_status()

        self._run_async(worker)

    def _on_apply(self) -> None:
        serial = self.serial_var.get().strip()
        self._log(f"[+] Đang áp dụng 3-Tier Profile + Mobile GPU lên {serial}...", clear=True)

        def worker():
            prof = self.loader.load_profile(self.master_profile)
            _hw, sw, rt = self.inst_mgr.extract_three_tier_config(prof)
            rt["proxy"] = self.proxy_var.get().strip()
            res = {
                "profile": self.applier.apply_to_device(serial, prof),
                "mobile_gpu": self.gpu_svc.apply_to_device(serial, prof),
                "software_runtime": self.inst_mgr.apply_software_and_runtime(serial, sw, rt),
            }
            self.after(0, lambda: self._log(json.dumps(res, indent=2, ensure_ascii=False)))
            self._refresh_status()

        self._run_async(worker)

    def _on_toggle_sensor(self) -> None:
        serial = self.serial_var.get().strip()
        if self._sensor_daemon:
            self._sensor_daemon.stop()
            self._sensor_daemon = None
            self.sensor_btn.configure(text="🌡️ Bật Sensor & Pin")
            self._log("[+] Đã dừng daemon giả lập Sensor & Pin.")
            return
        prof = self.loader.load_profile(self.master_profile)
        self._sensor_daemon = SensorBatteryDaemon(self.loader, self.adb, serial, prof)
        self._sensor_daemon.start()
        self.sensor_btn.configure(text="⏸ Dừng Sensor & Pin")
        self._log(f"[+] Đang chạy giả lập chuyển động (Accel/Gyro) & Pin chân thực trên {serial}.")

    def _on_verify(self) -> None:
        serial = self.serial_var.get().strip()
        self._log(f"[+] Đang chạy QA Verify trên {serial}...", clear=True)

        def worker():
            rep = self.verifier.run_all(serial).to_dict()
            self.after(0, lambda: self._log(json.dumps(rep, indent=2, ensure_ascii=False)))

        self._run_async(worker)

    def _on_sync_real_phone(self) -> None:
        self._log("[+] Đang đọc thông số máy thật đang cắm USB...", clear=True)

        def worker():
            devs = [d for d in self.adb.devices() if not d.startswith("emulator-")]
            if not devs:
                self.after(0, lambda: self._log("[!] Không tìm thấy máy thật USB nào đang kết nối."))
                return
            prof = self.inst_mgr.capture_real_device_profile(devs[0], save=False)
            out_path = self.loader.resolve_path("profiles_dir") / f"{self.master_profile}.json"
            out_path.write_text(json.dumps(prof, indent=2, ensure_ascii=False), encoding="utf-8")
            self.after(0, self._load_master_summary)
            self.after(0, lambda: self._log(f"[+] Đã cập nhật Master Profile từ máy thật {devs[0]}!"))

        self._run_async(worker)


def launch_ui() -> None:
    app = AntiDetectDesktopApp()
    app.mainloop()


if __name__ == "__main__":
    launch_ui()
