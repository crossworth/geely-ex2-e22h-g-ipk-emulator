import tempfile
import unittest
from pathlib import Path

from .probe import PROJECT, platform_script
from .test_support import run_renode_script


class LowPowerTimerTest(unittest.TestCase):
    def test_guest_enable_arms_first_interrupt(self):
        self.run_checks("machine CheckYuntuLowPowerTimerGuestFirstIRQ", "lpTMR first IRQ follows the guest enable write")

    def test_disable_discards_queued_filtered_input(self):
        self.run_checks("machine CheckYuntuLowPowerTimerDisableDuringFilter", "lpTMR disable discards a queued filtered input")

    def test_comparison_and_pulse_routes(self):
        self.run_checks("cpu Clocked false\nmachine CheckYuntuLowPowerTimer",
                        "lpTMR comparison and pulse checks passed")

    def test_powerdown_wake_and_retention(self):
        self.run_checks("machine CheckYuntuLowPowerTimerWake", "lpTMR PowerDown wake and retention checks passed")

    def test_powerdown_wake_on_third_pe2_rising_edge(self):
        self.run_checks("machine CheckYuntuLowPowerTimerPulseWake",
                        "lpTMR wakes PowerDown on the third PE2 rising edge without retained oscillators")

    def test_guest_counter_starts_at_enable_write(self):
        self.run_checks("machine CheckYuntuLowPowerTimerGuestTiming", "lpTMR guest enable and counter latch checks passed")

    def test_guest_lcnt_snapshots_at_write_time(self):
        self.run_checks("machine CheckYuntuLowPowerTimerGuestCounterLatch",
                        "lpTMR LCNT snapshots reflect the guest write times")

    def test_guest_bus_gate_fault_preserves_independent_comparison(self):
        self.run_checks("machine CheckYuntuLowPowerTimerGuestGateFault",
                        "lpTMR guest bus gate faults and independent comparison checks passed")

    def run_checks(self, commands, success):
        with tempfile.TemporaryDirectory(prefix="ipk-lptmr-", dir="/tmp") as directory:
            scratch = Path(directory)
            checks = scratch / "YuntuLowPowerTimerTests.cs"
            checks.symlink_to(PROJECT / "tests" / checks.name)
            script = scratch / "lptmr.resc"
            script.write_text(platform_script(scratch) + f"""
include @{checks}
{commands}
quit
""")
            run_renode_script(self, script, success)
