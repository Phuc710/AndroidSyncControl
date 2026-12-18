"""Check the offline fixtures before using them in app tests."""

import math
import unittest

from qa_fixtures import (
    BATTERY_SCENARIOS,
    GRAVITY_M_S2,
    REFERENCE_MAGNETIC_FIELD_UT,
    sample_pitch_sweep,
)


class QaFixtureTests(unittest.TestCase):
    def test_battery_states(self):
        low = BATTERY_SCENARIOS["low_unplugged"]
        ac = BATTERY_SCENARIOS["charging_ac"]
        full = BATTERY_SCENARIOS["full_usb"]
        self.assertEqual((low.status, low.power_source), ("discharging", "none"))
        self.assertEqual((ac.status, ac.power_source), ("charging", "ac"))
        self.assertEqual((full.status, full.power_source), ("full", "usb"))
        self.assertLess(low.level_percent, ac.level_percent)
        self.assertEqual(full.level_percent, 100)

    def test_pitch_sweep_endpoints(self):
        start = sample_pitch_sweep(0.0)
        end = sample_pitch_sweep(2.0)
        self.assertEqual(start.acceleration_m_s2, (0.0, 0.0, GRAVITY_M_S2))
        self.assertAlmostEqual(end.acceleration_m_s2[0], -GRAVITY_M_S2)
        self.assertAlmostEqual(end.acceleration_m_s2[2], 0.0)
        self.assertEqual(start.angular_velocity_rad_s, (0.0, 0.0, 0.0))
        self.assertEqual(end.angular_velocity_rad_s, (0.0, 0.0, 0.0))
        self.assertEqual(end.acceleration_m_s2, sample_pitch_sweep(9.0).acceleration_m_s2)

    def test_vectors_and_angular_rate_agree(self):
        def pitch_at(time_s):
            x, _, z = sample_pitch_sweep(time_s).acceleration_m_s2
            return math.atan2(-x, z)

        for time_s in (0.25, 0.5, 1.0, 1.75):
            with self.subTest(time_s=time_s):
                sample = sample_pitch_sweep(time_s)
                dt = 0.0001
                rate = (pitch_at(time_s + dt) - pitch_at(time_s - dt)) / (2 * dt)
                self.assertAlmostEqual(sample.angular_velocity_rad_s[1], rate, places=6)
                self.assertAlmostEqual(math.hypot(*sample.acceleration_m_s2), GRAVITY_M_S2)
                self.assertAlmostEqual(
                    math.hypot(*sample.magnetic_field_ut),
                    math.hypot(*REFERENCE_MAGNETIC_FIELD_UT),
                )
                self.assertAlmostEqual(
                    math.fsum(a * b for a, b in zip(
                        sample.acceleration_m_s2, sample.magnetic_field_ut
                    )),
                    GRAVITY_M_S2 * REFERENCE_MAGNETIC_FIELD_UT[2],
                )

    def test_invalid_inputs(self):
        for time_s, duration_s in ((-1, 2), (math.nan, 2), (0, 0), (0, math.inf)):
            with self.subTest(time_s=time_s, duration_s=duration_s):
                with self.assertRaises(ValueError):
                    sample_pitch_sweep(time_s, duration_s)
