"""Realistic human motion sensor (micro-tremor) & natural battery curve daemon."""
from __future__ import annotations

import random
import threading
import time
from dataclasses import dataclass

from ..core.adb_client import AdbClient
from ..core.config_loader import ChipsetProfile, ConfigLoader


@dataclass
class BatteryState:
    level: int
    charging: bool = False
    temperature_c: float = 33.0


class SensorBatteryDaemon:
    def __init__(self, loader: ConfigLoader, adb: AdbClient, serial: str, profile: ChipsetProfile):
        self.cfg = loader.settings["sensor_battery"]
        self.adb = adb
        self.serial = serial
        self.profile = profile
        self._stop_evt = threading.Event()
        self._thread: threading.Thread | None = None
        self.battery = BatteryState(
            level=random.randint(self.cfg["battery_start_min"], self.cfg["battery_start_max"]),
            charging=False,
            temperature_c=round(random.uniform(31.5, 35.5), 1),
        )

    def sample_sensors(self) -> tuple[tuple[float, float, float], tuple[float, float, float]]:
        sn = self.profile.sensor_noise
        bx, by, bz = sn["accel_base"]
        aj = float(sn["accel_jitter"])
        gj = float(sn["gyro_jitter"])
        accel = (
            round(bx + random.gauss(0, aj), 4),
            round(by + random.gauss(0, aj), 4),
            round(bz + random.gauss(0, aj), 4),
        )
        gyro = (
            round(random.gauss(0, gj), 5),
            round(random.gauss(0, gj), 5),
            round(random.gauss(0, gj), 5),
        )
        return accel, gyro

    def step_battery(self) -> BatteryState:
        if not self.battery.charging:
            self.battery.level = max(1, self.battery.level - 1)
            if self.battery.level <= int(self.cfg["battery_low_threshold"]):
                self.battery.charging = True
        else:
            self.battery.level = min(100, self.battery.level + 1)
            if self.battery.level >= int(self.cfg["battery_charge_target"]):
                self.battery.charging = False
        delta_t = random.uniform(-0.3, 0.4)
        self.battery.temperature_c = round(min(38.5, max(30.5, self.battery.temperature_c + delta_t)), 1)
        return self.battery

    def push_tick(self, include_battery: bool = False) -> None:
        (ax, ay, az), (gx, gy, gz) = self.sample_sensors()
        self.adb.emu(self.serial, "sensor", "set", "acceleration", f"{ax}:{ay}:{az}")
        self.adb.emu(self.serial, "sensor", "set", "gyroscope", f"{gx}:{gy}:{gz}")
        if include_battery:
            self.adb.emu(self.serial, "power", "ac", "on" if self.battery.charging else "off")
            self.adb.emu(self.serial, "power", "status", "charging" if self.battery.charging else "discharging")
            self.adb.emu(self.serial, "power", "capacity", str(self.battery.level))

    def _run_loop(self) -> None:
        self.push_tick(include_battery=True)
        last_batt = time.monotonic()
        while not self._stop_evt.is_set():
            now = time.monotonic()
            update_batt = (now - last_batt) >= float(self.cfg["battery_drain_interval_sec"])
            if update_batt:
                self.step_battery()
                last_batt = now
            self.push_tick(include_battery=update_batt)
            delay = random.uniform(self.cfg["sensor_interval_min_sec"], self.cfg["sensor_interval_max_sec"])
            self._stop_evt.wait(delay)

    def start(self) -> None:
        if self._thread and self._thread.is_alive():
            return
        self._stop_evt.clear()
        self._thread = threading.Thread(target=self._run_loop, name=f"sensor-batt-{self.serial}", daemon=True)
        self._thread.start()

    def stop(self) -> None:
        self._stop_evt.set()
        if self._thread:
            self._thread.join(timeout=3)

