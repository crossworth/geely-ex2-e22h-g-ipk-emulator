import tempfile
import unittest
from pathlib import Path

from .probe import PROJECT, platform_script
from .test_support import run_renode_script


class RtcTest(unittest.TestCase):
    def test_direct_and_divided_clock_pads(self):
        self.run_rtc_check("CheckYuntuRTC", "RTC clock output and compensation phase checks passed")

    def test_powerdown_wake_via_wku_and_clock_phase(self):
        self.run_rtc_check("CheckYuntuRTCPowerDown",
                           "RTC WKU routing and oscillator phase verified through PowerDown reset")

    def test_powerdown_wake_via_alarm_route(self):
        self.run_rtc_check("CheckYuntuRTCAlarmPowerDown", "RTC alarm wakes PowerDown through its independent WKU route")

    def test_powerdown_wake_via_overflow_route(self):
        self.run_rtc_check("CheckYuntuRTCOverflowPowerDown", "RTC overflow autonomously wakes PowerDown through WKU.MER0")

    def test_deep_sleep_wake_via_alarm_irq(self):
        self.run_rtc_check("CheckYuntuRTCAlarmDeepSleep", "RTC alarm resumes the guest after DeepSleep WFI through NVIC IRQ46")

    def test_seconds_event_follows_guest_enable_write(self):
        self.run_rtc_check("CheckYuntuRTCGuestTiming", "RTC seconds interrupt follows the Cortex-M enable store")

    def test_guest_alarm_and_enable_writes_commit_once(self):
        self.run_rtc_check("CheckYuntuRTCAlarmAndEnableWrites", "RTC ALM and EN writes commit once and arm the first alarm")

    def test_guest_ipc_gate_fault(self):
        self.run_rtc_check("CheckYuntuRTCGuestGateFault", "RTC guest access faults with IPC96 closed while the RTC keeps running")

    def test_rollover_alarm_and_overflow_recovery(self):
        self.run_rtc_check("CheckYuntuRTCOverflow", "RTC rollover, alarm and overflow recovery checks passed")

    def test_external_clock_observes_pad_pulls_and_active_drive(self):
        self.run_rtc_check("CheckYuntuRTCClockInputPad", "RTC_CLKIN pad level and counting checks passed")

    def test_dbgdis_controls_external_clock_during_debug_halt(self):
        self.run_rtc_check("CheckYuntuRTCDebugHalt", "RTC DBGDIS controls external clock counting during debug halt")

    def test_compensation_rewrite_waits_for_full_interval(self):
        self.run_rtc_check("CheckYuntuRTCCompensationRewrite", "RTC compensation rewrite waits for the active interval")

    def run_rtc_check(self, check, marker):
        with tempfile.TemporaryDirectory(prefix="ipk-rtc-", dir="/tmp") as directory:
            scratch = Path(directory)
            checks = scratch / "YuntuRTCTests.cs"
            checks.symlink_to(PROJECT / "tests" / checks.name)
            script = scratch / "rtc.resc"
            script.write_text(platform_script(scratch) + f"""
include @{checks}
cpu IsHalted true
machine {check}
quit
""")
            run_renode_script(self, script, marker)
