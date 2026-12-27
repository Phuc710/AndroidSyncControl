"""Physically coupled 6-DOF human motion & Li-ion battery physics daemon."""
from __future__ import annotations

import math
import random
import re
import socket
import threading
import time
from dataclasses import dataclass
from enum import Enum
from pathlib import Path
from typing import Sequence

from ..core.adb_client import AdbClient
from ..core.config_loader import ChipsetProfile, ConfigLoader

GRAVITY_MS2 = 9.80665
# Vietnam geomagnetic field (~42 uT, horizontal ~38.8 uT north, vertical ~16.2 uT down)
EARTH_MAG_VN_UT = (0.0, 38.8, -16.2)


class PostureState(str, Enum):
    HANDHELD_BROWSE = "HANDHELD_BROWSE"
    HANDHELD_SHIFT = "HANDHELD_SHIFT"
    TABLE_REST = "TABLE_REST"
    WALKING_HOLD = "WALKING_HOLD"


def compute_ocv_voltage_mv(level: int, charging: bool = False) -> int:
    """Piecewise Li-ion Open-Circuit Voltage curve (mV) for a 5000mAh smartphone cell."""
    lvl = max(0, min(100, int(level)))
    anchors = ((0, 3400), (15, 3650), (50, 3880), (95, 4280), (100, 4320))
    base_mv = 3880
    for (x0, y0), (x1, y1) in zip(anchors, anchors[1:]):
        if x0 <= lvl <= x1:
            t = (lvl - x0) / (x1 - x0)
            base_mv = int(round(y0 + t * (y1 - y0)))
            break
    return base_mv + (70 if charging else 0)


@dataclass
class BatteryState:
    level: int
    charging: bool = False
    temperature_c: float = 33.0
    voltage_mv: int = 3880


@dataclass(frozen=True)
class MotionSample:
    accel: tuple[float, float, float]
    gyro: tuple[float, float, float]
    magnetic: tuple[float, float, float]
    light_lux: float
    proximity_cm: float
    pressure_hpa: float
    posture: str


class EmulatorConsoleTransport:
    """Persistent TCP socket to Android Emulator Console (127.0.0.1:<port>) — zero adb.exe process spawns."""

    def __init__(
        self,
        serial: str,
        host: str = "127.0.0.1",
        token_path: Path | None = None,
        timeout_sec: float = 1.5,
    ):
        m = re.fullmatch(r"emulator-(\d+)", serial.strip())
        self.port: int | None = int(m.group(1)) if m else None
        self.host = host
        self.token_path = token_path or (Path.home() / ".emulator_console_auth_token")
        self.timeout_sec = timeout_sec
        self._sock: socket.socket | None = None
        self._rfile = None

    @property
    def connected(self) -> bool:
        return self._sock is not None

    def connect(self) -> bool:
        if self.port is None:
            return False
        self.close()
        try:
            sock = socket.create_connection((self.host, self.port), timeout=self.timeout_sec)
            sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
            rfile = sock.makefile("r", encoding="utf-8", errors="replace")
            # Drain initial console banner up to first 'OK'
            if not self._drain_ok(rfile):
                sock.close()
                return False
            # Authenticate if token file exists
            if self.token_path.is_file():
                token = self.token_path.read_text(encoding="utf-8", errors="ignore").strip()
                if token:
                    sock.sendall(f"auth {token}\n".encode("utf-8"))
                    if not self._drain_ok(rfile):
                        sock.close()
                        return False
            self._sock = sock
            self._rfile = rfile
            return True
        except OSError:
            self.close()
            return False

    @staticmethod
    def _drain_ok(rfile) -> bool:
        for _ in range(32):
            line = rfile.readline()
            if not line:
                return False
            stripped = line.strip()
            if stripped == "OK":
                return True
            if stripped.startswith("KO:"):
                return False
        return False

    def send_batch(self, commands: Sequence[str]) -> bool:
        if not commands:
            return True
        if self._sock is None and not self.connect():
            return False
        try:
            assert self._sock is not None and self._rfile is not None
            payload = ("\n".join(commands) + "\n").encode("utf-8")
            self._sock.sendall(payload)
            for _ in commands:
                if not self._drain_ok(self._rfile):
                    self.close()
                    return False
            return True
        except OSError:
            self.close()
            return False

    def close(self) -> None:
        if self._rfile is not None:
            try:
                self._rfile.close()
            except OSError:
                pass
            self._rfile = None
        if self._sock is not None:
            try:
                self._sock.close()
            except OSError:
                pass
            self._sock = None


class SensorBatteryDaemon:
    """Simulates realistic 6-DOF handheld motion, environmental sensors, and Li-ion battery physics."""

    _POSTURE_WEIGHTS = (
        (PostureState.HANDHELD_BROWSE, 0.60),
        (PostureState.HANDHELD_SHIFT, 0.15),
        (PostureState.TABLE_REST, 0.15),
        (PostureState.WALKING_HOLD, 0.10),
    )

    def __init__(
        self,
        loader: ConfigLoader,
        adb: AdbClient,
        serial: str,
        profile: ChipsetProfile,
        use_console_socket: bool = True,
    ):
        self.cfg = loader.settings["sensor_battery"]
        self.adb = adb
        self.serial = serial
        self.profile = profile
        self._stop_evt = threading.Event()
        self._thread: threading.Thread | None = None
        self._console: EmulatorConsoleTransport | None = (
            EmulatorConsoleTransport(serial) if use_console_socket else None
        )

        start_lvl = random.randint(self.cfg["battery_start_min"], self.cfg["battery_start_max"])
        self.battery = BatteryState(
            level=start_lvl,
            charging=False,
            temperature_c=round(random.uniform(31.5, 34.8), 1),
            voltage_mv=compute_ocv_voltage_mv(start_lvl, charging=False) + random.randint(-6, 6),
        )

        # 6-DOF posture & Ornstein-Uhlenbeck micro-tremor state (angles in radians)
        self.posture = PostureState.HANDHELD_BROWSE
        self._pitch = math.radians(random.uniform(45.0, 58.0))
        self._roll = math.radians(random.uniform(-5.0, 5.0))
        self._yaw = math.radians(random.uniform(-180.0, 180.0))
        self._target_pitch = self._pitch
        self._target_roll = self._roll
        self._target_yaw = self._yaw
        self._ou_noise = [0.0, 0.0, 0.0]
        self._touch_impulse_z = 0.0
        self._t_elapsed = 0.0
        self._state_timer = random.uniform(8.0, 20.0)
        self._light_lux = self.diurnal_light_target() + random.uniform(-15.0, 15.0)
        self._pressure_hpa = random.uniform(1012.0, 1014.0)

    @staticmethod
    def diurnal_light_target(hour: int | None = None) -> float:
        """Realistic indoor ambient light target (lux) by Vietnam local hour of day."""
        h = time.localtime().tm_hour if hour is None else (int(hour) % 24)
        if 0 <= h <= 5:
            return 45.0
        if 6 <= h <= 8:
            return 190.0
        if 9 <= h <= 16:
            return 320.0
        if 17 <= h <= 21:
            return 150.0
        return 65.0

    def trigger_touch_impulse(self, strength: float = 0.18) -> None:
        """Inject a realistic downward Z-axis micro-recoil when a screen tap/swipe occurs."""
        self._touch_impulse_z = max(-0.45, self._touch_impulse_z - abs(float(strength)))

    def _choose_next_posture(self) -> None:
        r = random.random()
        acc = 0.0
        chosen = PostureState.HANDHELD_BROWSE
        for st, w in self._POSTURE_WEIGHTS:
            acc += w
            if r <= acc:
                chosen = st
                break
        self.posture = chosen
        if chosen == PostureState.TABLE_REST:
            self._target_pitch = math.radians(random.uniform(-1.0, 1.0))
            self._target_roll = math.radians(random.uniform(-1.0, 1.0))
            self._state_timer = random.uniform(10.0, 25.0)
        elif chosen == PostureState.HANDHELD_SHIFT:
            self._target_pitch = math.radians(random.uniform(35.0, 68.0))
            self._target_roll = math.radians(random.uniform(-12.0, 12.0))
            self._target_yaw = self._yaw + math.radians(random.uniform(-18.0, 18.0))
            self._state_timer = random.uniform(1.5, 3.0)
        elif chosen == PostureState.WALKING_HOLD:
            self._target_pitch = math.radians(random.uniform(40.0, 55.0))
            self._target_roll = math.radians(random.uniform(-6.0, 6.0))
            self._state_timer = random.uniform(6.0, 14.0)
        else:  # HANDHELD_BROWSE
            self._target_pitch = math.radians(random.uniform(44.0, 60.0))
            self._target_roll = math.radians(random.uniform(-7.0, 7.0))
            self._state_timer = random.uniform(12.0, 28.0)

    @staticmethod
    def _rotate_world_to_device(vec: tuple[float, float, float], pitch: float, roll: float, yaw: float) -> tuple[float, float, float]:
        """Rotate a 3D world vector into device frame (Z-yaw, X-pitch, Y-roll) preserving vector norm."""
        vx, vy, vz = vec
        # Yaw around Z
        cy, sy = math.cos(-yaw), math.sin(-yaw)
        x1 = vx * cy - vy * sy
        y1 = vx * sy + vy * cy
        z1 = vz
        # Pitch around X
        cp, sp = math.cos(-pitch), math.sin(-pitch)
        x2 = x1
        y2 = y1 * cp - z1 * sp
        z2 = y1 * sp + z1 * cp
        # Roll around Y
        cr, sr = math.cos(-roll), math.sin(-roll)
        x3 = x2 * cr + z2 * sr
        y3 = y2
        z3 = -x2 * sr + z2 * cr
        return (x3, y3, z3)

    def sample_kinematics(self, dt_sec: float = 0.35) -> MotionSample:
        """Advance physical 6-DOF posture state by dt_sec and return coupled Accel/Gyro/Mag/Env sample."""
        dt = max(0.05, float(dt_sec))
        self._t_elapsed += dt
        self._state_timer -= dt
        if self._state_timer <= 0.0:
            self._choose_next_posture()

        prev_p, prev_r, prev_y = self._pitch, self._roll, self._yaw

        # Smooth exponential interpolation toward target posture angle
        alpha = min(1.0, dt * (2.2 if self.posture == PostureState.HANDHELD_SHIFT else 0.7))
        self._pitch += (self._target_pitch - self._pitch) * alpha
        self._roll += (self._target_roll - self._roll) * alpha
        self._yaw += (self._target_yaw - self._yaw) * alpha

        # Add physiological breathing oscillation (0.25 Hz) + walking cadence when active
        sn = self.profile.sensor_noise
        base_aj = float(sn.get("accel_jitter", 0.038))
        base_gj = float(sn.get("gyro_jitter", 0.0065))

        if self.posture == PostureState.TABLE_REST:
            breath_p = 0.0
            breath_r = 0.0
            ou_sigma = base_aj * 0.12
            walk_y = 0.0
        elif self.posture == PostureState.WALKING_HOLD:
            breath_p = math.radians(1.2) * math.sin(2.0 * math.pi * 1.75 * self._t_elapsed)
            breath_r = math.radians(0.8) * math.cos(2.0 * math.pi * 0.875 * self._t_elapsed)
            ou_sigma = base_aj * 1.3
            walk_y = 0.22 * math.sin(2.0 * math.pi * 1.75 * self._t_elapsed)
        else:
            breath_p = math.radians(0.55) * math.sin(2.0 * math.pi * 0.26 * self._t_elapsed)
            breath_r = math.radians(0.30) * math.cos(2.0 * math.pi * 0.19 * self._t_elapsed)
            ou_sigma = base_aj * 0.75
            walk_y = 0.0

        eff_p = self._pitch + breath_p
        eff_r = self._roll + breath_r
        eff_y = self._yaw

        # Ornstein-Uhlenbeck mean-reverting hand micro-tremor (temporally correlated)
        theta_ou = 3.0
        for i in range(3):
            self._ou_noise[i] += -theta_ou * self._ou_noise[i] * dt + ou_sigma * math.sqrt(dt) * random.gauss(0.0, 1.0)

        # Gravity vector in device frame: norm == 9.80665 m/s^2 before small micro-tremor & touch recoil
        gx, gy, gz = self._rotate_world_to_device((0.0, 0.0, GRAVITY_MS2), eff_p, eff_r, 0.0)
        touch_z = self._touch_impulse_z
        self._touch_impulse_z *= math.exp(-dt / 0.08)
        if abs(self._touch_impulse_z) < 0.002:
            self._touch_impulse_z = 0.0

        accel = (
            round(gx + self._ou_noise[0], 4),
            round(gy + walk_y + self._ou_noise[1], 4),
            round(gz + touch_z + self._ou_noise[2], 4),
        )

        # Gyroscope is the true angular derivative + small MEMS bias noise
        wx = (self._pitch - prev_p) / dt + random.gauss(0.0, base_gj * 0.4)
        wy = (self._roll - prev_r) / dt + random.gauss(0.0, base_gj * 0.4)
        wz = (self._yaw - prev_y) / dt + random.gauss(0.0, base_gj * 0.3)
        gyro = (round(wx, 5), round(wy, 5), round(wz, 5))

        # Earth geomagnetic vector rotated into the exact same device frame
        mx, my, mz = self._rotate_world_to_device(EARTH_MAG_VN_UT, eff_p, eff_r, eff_y)
        magnetic = (
            round(mx + random.gauss(0.0, 0.35), 3),
            round(my + random.gauss(0.0, 0.35), 3),
            round(mz + random.gauss(0.0, 0.35), 3),
        )

        # Smooth diurnal ambient light (mean-reverting to time-of-day target) & barometric pressure drift
        light_target = self.diurnal_light_target()
        self._light_lux += (light_target - self._light_lux) * min(1.0, dt * 0.15) + random.gauss(0.0, 2.0)
        self._light_lux = max(15.0, min(650.0, self._light_lux))
        self._pressure_hpa = max(1005.0, min(1022.0, self._pressure_hpa + random.gauss(0.0, 0.03)))
        proximity = 0.0 if (self.posture == PostureState.HANDHELD_SHIFT and random.random() < 0.08) else 5.0

        return MotionSample(
            accel=accel,
            gyro=gyro,
            magnetic=magnetic,
            light_lux=round(self._light_lux, 1),
            proximity_cm=proximity,
            pressure_hpa=round(self._pressure_hpa, 2),
            posture=self.posture.value,
        )

    def sample_sensors(self) -> tuple[tuple[float, float, float], tuple[float, float, float]]:
        """Backward-compatible wrapper returning (accel, gyro) from the 6-DOF kinematics engine."""
        sample = self.sample_kinematics()
        return sample.accel, sample.gyro

    def sample_environment_sensors(self) -> tuple[tuple[float, float, float], float]:
        """Backward-compatible wrapper returning (magnetic_field, light_lux)."""
        sample = self.sample_kinematics()
        return sample.magnetic, sample.light_lux

    def step_battery(self) -> BatteryState:
        """Advance Li-ion battery level, OCV voltage curve, and thermal inertia."""
        if not self.battery.charging:
            self.battery.level = max(1, self.battery.level - 1)
            if self.battery.level <= int(self.cfg["battery_low_threshold"]):
                self.battery.charging = True
        else:
            self.battery.level = min(100, self.battery.level + 1)
            if self.battery.level >= int(self.cfg["battery_charge_target"]):
                self.battery.charging = False

        # Thermal inertia toward charging (~36.8 C) or discharging (~33.2 C) equilibrium
        target_temp = 36.8 if self.battery.charging else 33.2
        delta_t = (target_temp - self.battery.temperature_c) * 0.18 + random.uniform(-0.25, 0.25)
        self.battery.temperature_c = round(min(38.5, max(30.5, self.battery.temperature_c + delta_t)), 1)
        self.battery.voltage_mv = compute_ocv_voltage_mv(self.battery.level, self.battery.charging) + random.randint(-8, 8)
        return self.battery

    def push_tick(self, include_battery: bool = False, dt_sec: float = 0.35) -> MotionSample:
        sample = self.sample_kinematics(dt_sec=dt_sec)
        ax, ay, az = sample.accel
        gx, gy, gz = sample.gyro
        mx, my, mz = sample.magnetic
        emu_cmds = [
            f"sensor set acceleration {ax}:{ay}:{az}",
            f"sensor set gyroscope {gx}:{gy}:{gz}",
            f"sensor set magnetic-field {mx}:{my}:{mz}",
            f"sensor set light {sample.light_lux}",
            f"sensor set proximity {sample.proximity_cm}",
            f"sensor set pressure {sample.pressure_hpa}",
        ]
        if include_battery:
            emu_cmds += [
                "power usb off",
                f"power ac {'on' if self.battery.charging else 'off'}",
                "power health good",
                "power present true",
                f"power status {'charging' if self.battery.charging else 'discharging'}",
                f"power capacity {self.battery.level}",
            ]

        sent_via_socket = self._console is not None and self._console.send_batch(emu_cmds)
        if not sent_via_socket:
            for cmd in emu_cmds:
                self.adb.emu(self.serial, *cmd.split())

        if include_battery:
            temp_tenths = int(round(self.battery.temperature_c * 10))
            self.adb.shell(
                self.serial,
                f"dumpsys battery set temp {temp_tenths} && dumpsys battery set voltage {self.battery.voltage_mv}",
            )
        return sample

    def _run_loop(self) -> None:
        self.push_tick(include_battery=True, dt_sec=0.35)
        last_batt = time.monotonic()
        base_drain = float(self.cfg["battery_drain_interval_sec"])
        next_drain = base_drain * random.uniform(0.80, 1.20)
        while not self._stop_evt.is_set():
            delay = random.uniform(self.cfg["sensor_interval_min_sec"], self.cfg["sensor_interval_max_sec"])
            if self._stop_evt.wait(delay):
                break
            now = time.monotonic()
            update_batt = (now - last_batt) >= next_drain
            if update_batt:
                self.step_battery()
                last_batt = now
                next_drain = base_drain * random.uniform(0.80, 1.20)
            self.push_tick(include_battery=update_batt, dt_sec=delay)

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
        if self._console is not None:
            self._console.close()
