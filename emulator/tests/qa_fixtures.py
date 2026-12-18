"""Synthetic inputs for offline battery and orientation tests."""

from dataclasses import dataclass
from math import cos, isfinite, pi, sin
from typing import Literal


@dataclass(frozen=True)
class BatterySample:
    level_percent: int
    voltage_mv: int
    temperature_c: float
    status: Literal["discharging", "charging", "full"]
    power_source: Literal["none", "ac", "usb"]


# Illustrative values chosen to exercise app behavior at state boundaries.
BATTERY_SCENARIOS = {
    "low_unplugged": BatterySample(15, 3650, 25.0, "discharging", "none"),
    "charging_ac": BatterySample(50, 3900, 30.0, "charging", "ac"),
    "full_usb": BatterySample(100, 4300, 30.0, "full", "usb"),
}


Vector3 = tuple[float, float, float]
GRAVITY_M_S2 = 9.80665
REFERENCE_MAGNETIC_FIELD_UT: Vector3 = (20.0, 10.0, 35.0)


@dataclass(frozen=True)
class MotionSample:
    time_s: float
    acceleration_m_s2: Vector3
    angular_velocity_rad_s: Vector3
    magnetic_field_ut: Vector3


def sample_pitch_sweep(time_s: float, duration_s: float = 2.0) -> MotionSample:
    """Sample a smooth 90-degree rotation about +Y in a right-handed frame.

    The sensor vectors are in device coordinates. The fixture omits linear
    acceleration and models the accelerometer at the center of rotation.
    """
    if not isfinite(duration_s) or duration_s <= 0:
        raise ValueError("duration_s must be positive and finite")
    if not isfinite(time_s) or time_s < 0:
        raise ValueError("time_s must be nonnegative and finite")

    progress = min(time_s / duration_s, 1.0)
    angle = (pi / 4) * (1 - cos(pi * progress))
    rate = (pi**2 / 4) * sin(pi * progress) / duration_s if 0 < progress < 1 else 0.0
    c, s = cos(angle), sin(angle)
    mx, my, mz = REFERENCE_MAGNETIC_FIELD_UT
    return MotionSample(
        time_s=time_s,
        acceleration_m_s2=(-s * GRAVITY_M_S2, 0.0, c * GRAVITY_M_S2),
        angular_velocity_rad_s=(0.0, rate, 0.0),
        magnetic_field_ut=(c * mx - s * mz, my, s * mx + c * mz),
    )
