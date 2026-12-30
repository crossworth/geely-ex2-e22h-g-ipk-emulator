from io import BytesIO
import unittest
from unittest.mock import patch

from control import can_events, can_time_us


class CanTimingTest(unittest.TestCase):
    @patch("control.time")
    def test_turn_edge_between_frames_preserves_vehicle_deadlines(self, clock):
        clock.monotonic_ns.return_value = 0

        def advance(seconds):
            clock.monotonic_ns.return_value += round(seconds * 1_000_000_000)

        clock.sleep.side_effect = advance
        events = can_events(133, True, None)
        for ms in (0, 133, 266, 399):
            self.assertEqual(next(events), (0, True, 0))
            self.assertEqual(clock.monotonic_ns(), ms * 1_000_000)
        self.assertEqual(next(events), (0, False, 1))
        self.assertEqual(clock.monotonic_ns(), 500_000_000)
        self.assertEqual(next(events), (0, True, 1))
        self.assertEqual(clock.monotonic_ns(), 532_000_000)

    @patch("control.time.sleep")
    def test_virtual_clock_waits_for_progress_and_skips_missed_intervals(self, sleep):
        trace = BytesIO(b"(10.000000) can0 402#00\n")
        events = can_events(40, True, trace)
        self.assertEqual(next(events), (0, True, 0))

        def resume(seconds):
            if sleep.call_count == 2:
                trace.write(b"(11.580000) can0 402#00\n")
            if sleep.call_count > 2:
                self.fail("The controller ignored the new MCU timestamp")

        sleep.side_effect = resume
        self.assertEqual(next(events), (1, True, 1))
        self.assertEqual(sleep.call_count, 2)

    def test_partial_timestamp_after_a_long_trace(self):
        trace = BytesIO(b"(1.000000) can0 402#00\n" * 100 + b"(2.010002) can0 402#00\n(2.02")
        self.assertEqual(can_time_us(trace), 2_010_002)
        trace.write(b"0000) can0 402#00\n")
        self.assertEqual(can_time_us(trace), 2_020_000)
