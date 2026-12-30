import tempfile
import unittest
from pathlib import Path

from .probe import PROJECT, platform_script
from .test_support import run_renode_script


class SystemClockTest(unittest.TestCase):
    def test_guest_scu_source_write_starts_pll_lock_at_guest_time(self):
        self.run_renode("CheckYuntuPLLLockFromCPU", "PLL lock deadline follows the guest SCU write")

    def test_guest_scu_status_read_observes_pll_lock_at_guest_time(self):
        self.run_renode("CheckYuntuSCUPLLLockStatusFromCPU", "guest SCU STS reads follow the PLL lock deadline")

    def test_scu_status_mirror_shares_live_register_values(self):
        self.run_renode("CheckYuntuSCUStatusMirror", "SCU STS and DIVSTS share their live values with the mirror")

    def test_guest_stmia_changes_adjacent_ipc_clocks_once(self):
        self.run_renode(
            "CheckYuntuIPCStoreMultiple", "guest STMIA changes two IPC clocks once and preserves the SPI4 gate fault",
        )

    def test_guest_stmia_updates_scu_source_and_dividers_once(self):
        self.run_renode(
            "CheckYuntuSCUStoreMultiple", "SCU CLKS and DIV share one guest instruction boundary",
        )

    def test_systick_preserves_count_across_clock_changes(self):
        self.run_renode("CheckYuntuSysTickClockChanges", "SysTick follows the SCU core clock")

    def test_systick_reload_and_pending_exception(self):
        self.run_renode("CheckYuntuSysTickReload", "SysTick reload and pending exception verified")

    def test_systick_debugger_reads_do_not_consume_countflag(self):
        self.run_renode("CheckYuntuSysTickDebuggerCountFlag", "SysTick debugger reads preserve COUNTFLAG")

    def test_systick_toggling_tickint_preserves_pending_state(self):
        self.run_renode("CheckYuntuSysTickInterruptSwitch", "SysTick TICKINT and pending state verified by Thumb guest")

    def test_systick_first_interrupt_follows_guest_enable_store(self):
        self.run_renode("CheckYuntuSysTickGuestFirstInterrupt", "SysTick first interrupt follows the guest enable store")

    def test_clock_output_source_divider_and_pad_routing(self):
        self.run_renode("CheckYuntuSCUClockOutput", "SCU clock output follows divider and pad mux")

    def test_clock_output_preserves_the_fractional_pll_rate(self):
        self.run_renode("CheckYuntuSCUFractionalPLLClockOutput", "SCU clock output preserves the fractional PLL rate")

    def test_systick_fractional_periods_do_not_accumulate_delay(self):
        self.run_renode("CheckYuntuSysTickFractionalPeriods", "SysTick preserves its fractional clock phase")

    def test_oscillator_retention_and_nmi_wake_in_low_power_modes(self):
        self.run_renode("CheckYuntuLowPowerClocks", "SCU retains the selected clocks in DeepSleep and Standby", halt_cpu=False)

    def test_sxosc_crystal_startup_and_retention(self):
        self.run_renode("CheckYuntuSXOSCStartup", "SXOSC crystal startup and retention verified")

    def test_firc_startup_cancellation_and_retention(self):
        self.run_renode("CheckYuntuFIRCStartup", "FIRC startup, cancellation and retention verified")

    def test_sirc_low_power_startup_and_retention(self):
        self.run_renode("CheckYuntuSIRCStartup", "SIRC low-power startup and retention verified")

    def test_fxosc_bypass_uses_only_the_supplied_external_clock(self):
        self.run_renode("CheckYuntuFXOSCBypass", "FXOSC bypass uses the supplied external clock")

    def test_fxosc_bypass_follows_external_clock_loss_and_recovery(self):
        self.run_renode("CheckYuntuFXOSCBypassInputChanges", "FXOSC bypass follows external clock loss and recovery")

    def test_fxosc_crystal_requires_startup_gain(self):
        self.run_renode("CheckYuntuFXOSCGain", "FXOSC crystal requires startup gain")

    def test_fxosc_crystal_startup_source_selection_and_cancellation(self):
        self.run_renode("CheckYuntuFXOSCStartup", "FXOSC crystal startup, source selection and cancellation verified")

    def test_cmu_preserves_the_slow_bus_divider_in_the_cycle_comparison(self):
        self.run_renode("CheckYuntuCMUDividedClock", "CMU preserves slow bus and PLL dividers in cycle comparisons")

    def test_cmu_qualifies_missing_fxosc_edges_over_a_reference_window(self):
        self.run_renode("CheckYuntuCMUClockLoss", "CMU qualifies missing FXOSC edges over a reference window")

    def test_cmu_detects_missing_fxosc_reference(self):
        self.run_renode("CheckYuntuCMUReferenceClockLoss", "CMU1 detects loss of its FXOSC reference while FIRC runs")

    def run_renode(self, check, marker, *, halt_cpu=True):
        with tempfile.TemporaryDirectory(prefix="ipk-scu-", dir="/tmp") as directory:
            scratch = Path(directory)
            checks = scratch / "YuntuSCUTests.cs"
            checks.symlink_to(PROJECT / "tests" / checks.name)
            script = scratch / "scu.resc"
            halt = "cpu IsHalted true" if halt_cpu else ""
            script.write_text(platform_script(scratch) + f"""
include @{checks}
{halt}
machine {check}
quit
""")
            run_renode_script(self, script, marker)
