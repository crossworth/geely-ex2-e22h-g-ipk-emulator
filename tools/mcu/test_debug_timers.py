import tempfile
import unittest
from pathlib import Path

from .probe import PROJECT, platform_script, reset_script
from .test_support import run_renode_script, test_firmware


class DebugTimersTest(unittest.TestCase):
    def test_debug_halt_keeps_timer_phase(self):
        self.run_register_checks("CheckYuntuDebugTimerHalt", "Timer debug checks passed")

    def test_watchdog_control_write_keeps_clock_phase(self):
        self.run_register_checks("CheckYuntuWDGClockPhase",
                                 "WDG0 retains its clock phase when CR changes without changing CLKSRC")

    def test_watchdog_guest_service_timing(self):
        self.run_register_checks("CheckYuntuWDGGuestTiming",
                                 "WDG0 starts and services its countdown at the guest write time")

    def test_watchdog_guest_stmia_services_and_writes_control_once(self):
        self.run_register_checks(
            "CheckYuntuWDGGuestStoreMultiple", "WDG0 guest STMIA services the watchdog and writes CR exactly once",
        )

    def test_watchdog_hard_and_soft_lock_are_independent(self):
        self.run_register_checks("CheckYuntuWDGConfigurationLocks",
                                 "WDG0 soft unlock preserves the hard lock and configuration")

    def test_watchdog_both_keys_must_be_inside_refresh_window(self):
        self.run_register_checks("CheckYuntuWDGRefreshWindow",
                                 "WDG0 requires both refresh keys inside the service window")

    def test_watchdog_service_cancels_queued_timeout(self):
        self.run_register_checks("CheckYuntuWDGQueuedTimeoutAfterService",
                                 "WDG0 service cancels a timeout queued for the old countdown")

    def test_watchdog_invalid_apb_access_respects_ria(self):
        self.run_register_checks("CheckYuntuWDGInvalidAPBAccess", "WDG0 honors RIA for invalid APB accesses")

    def test_watchdog_counts_and_reloads_full_width_timeout(self):
        self.run_register_checks("CheckYuntuWDGFullWidthCounter", "WDG0 counts and reloads across the full TOVR width")

    def test_watchdog_uses_selected_scu_oscillator(self):
        self.run_register_checks("CheckYuntuWDGOscillator", "WDG0 follows selected SCU oscillator availability")

    def test_ptmr_reload_keeps_clock_phase(self):
        self.run_register_checks("CheckYuntuPTMRReloadPhase", "pTMR periodic reload phase verified")

    def test_original_ptmr_tick_cadence(self):
        firmware = test_firmware()
        for bank in ("A", "B"):
            with self.subTest(bank=bank):
                self.run_register_checks(f"CheckYuntuOriginalPTMRTick {str(bank == 'B').lower()}",
                                         "Original pTMR0 tick cadence and IRQ48 acknowledgements verified",
                                         firmware=firmware, bank=bank, fixture_name="YuntuPTMRFirmwareTests.cs")

    def test_ptmr_guest_ipc_gate_fault(self):
        self.run_register_checks("CheckYuntuPTMRGuestGateFault",
                                 "pTMR0 guest access faults with IPC90 closed and succeeds after reopening")

    def test_ptmr_guest_first_irq_timing(self):
        self.run_register_checks("CheckYuntuPTMRGuestFirstIRQ",
                                 "pTMR0 first interrupt follows the guest enable instruction")

    def test_ptmr_guest_channel_first_irq_timing(self):
        self.run_register_checks("CheckYuntuPTMRGuestChannelFirstIRQ",
                                 "pTMR0 first interrupt follows the guest channel enable instruction")

    def test_ptmr_guest_current_value_timing(self):
        self.run_register_checks("CheckYuntuPTMRGuestCurrentValue",
                                 "pTMR0 TCV reads reflect both in-block instruction times")

    def test_ptmr_guest_current_value_write_timing(self):
        self.run_register_checks("CheckYuntuPTMRGuestCurrentValueWrite",
                                 "pTMR0 TCV writes change the deadline at the guest instruction")

    def test_high_rate_periodic_timer_reload(self):
        self.run_register_checks("CheckYuntuHighRateTimerReload",
                                 "A fast timer clock preserves complete and fractional cycles across periodic reloads")

    def test_ptmr_uses_exact_slow_bus_dividers(self):
        self.run_register_checks("CheckYuntuPTMRBusDividers", "pTMR exact slow bus dividers verified")

    def test_ptmr_keeps_fractional_pll_deadline(self):
        self.run_register_checks("CheckYuntuPTMRFractionalPLLDeadline",
                                 "pTMR slow-bus deadline retains the PLL clock ratio")

    def test_ptmr_current_value_accepts_full_width(self):
        self.run_register_checks("CheckYuntuPTMRCurrentValue",
                                 "pTMR accepts full-width current values and retains its reload deadline phase")

    def test_ptmr_guest_interrupt_acknowledgement_timing(self):
        self.run_register_checks("CheckYuntuPTMRGuestAcknowledge",
                                 "pTMR0 TFR acknowledgement follows the guest store and preserves periodic reload")

    def test_ptmr_ipc_reset_clears_registers_and_pending_irqs(self):
        self.run_register_checks("CheckYuntuPTMRReset", "pTMR IPC reset and trigger recovery verified")

    def test_ptmr_ipc_reset_during_trigger(self):
        self.run_register_checks("CheckYuntuPTMRResetOnTrigger",
                                 "pTMR IPC reset retires the expired trigger before the new timer run")

    def test_ptmr_ipc_reset_discards_another_queued_timeout(self):
        self.run_register_checks("CheckYuntuPTMRQueuedTimeoutAfterReset",
                                 "pTMR drops an obsolete timeout queued across IPC reset")

    def test_ptmr_latches_timeout_before_trigger(self):
        self.run_register_checks("CheckYuntuPTMRTimeoutBeforeTrigger",
                                 "pTMR latches timeout and chain state before publishing the trigger")

    def test_watchdog_deep_sleep_masks_counting_without_reloading(self):
        self.run_register_checks("CheckYuntuWDGDeepSleep",
                                 "WDG0 deep-sleep pause, first IRQ and resumed hardware reset verified")

    def run_register_checks(self, check, success, *,
                            firmware=None, bank=None, fixture_name="YuntuDebugTimerTests.cs"):
        with tempfile.TemporaryDirectory(prefix="ipk-debug-timers-", dir="/tmp") as directory:
            scratch = Path(directory)
            checks = scratch / fixture_name
            checks.symlink_to(PROJECT / "tests" / checks.name)
            script = scratch / "test.resc"
            setup = platform_script(scratch) if firmware is None else reset_script(scratch, firmware, bank)
            script.write_text(setup + f"""
include @{checks}
machine {check}
quit
""")
            run_renode_script(self, script, success)
