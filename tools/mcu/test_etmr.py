from pathlib import Path
import tempfile
import unittest

from .probe import PROJECT, platform_script
from .test_support import run_renode_script


class EnhancedTimerTest(unittest.TestCase):
    def test_rearmed_capture_filter_discards_previous_expiry(self):
        self.run_waveform_checks("CheckYuntuETMRCaptureFilterRearm",
                                 "eTMR capture filter completes its new qualification after a stale expiry")

    def test_guest_channel_mask_keeps_pwm_compare_deadline(self):
        self.run_register_checks(
            "machine CheckYuntuETMRGuestChannelMask\nquit\n",
            "eTMR1 CHMASK unmasks PA12 at the guest store and preserves its PWM compare deadline",
            csharp_source="YuntuETMRTests.cs",
        )

    def test_guest_pwm_compare_preserves_pad_edge_timing(self):
        self.run_register_checks(
            "machine CheckYuntuETMRGuestPWMCompare\nquit\n",
            "eTMR1 immediate PWM compare writes preserve PA12 edge timing",
            csharp_source="YuntuETMRWaveformTests.cs",
        )

    def test_reload_events_and_backlight_pin(self):
        self.run_waveform_checks('CheckYuntuETMRBacklightReload "{backlight}"', "eTMR synchronization checks passed")

    def test_pwm_and_compare_drive_the_mux(self):
        self.run_waveform_checks("CheckYuntuETMROutputPadMux",
                                 "eTMR PWM, compare and high impedance reach the pad mux")

    def test_late_backlight_attachment_and_gpio_mux(self):
        self.run_waveform_checks('CheckYuntuETMRLateBacklightAttachment "{backlight}"',
                                 "Late LCD attachment and GPIO mux checks passed")

    def test_pa11_gpio_power_events_follow_the_mux(self):
        self.run_waveform_checks('CheckYuntuSoCPowerPin "{soc_power}"',
                                 "PA11 GPIO power transitions send one datagram each",
                                 skip_reason="PA11 power test cannot bind its Unix datagram socket: permission denied")

    def test_idle_overflow_counter_irq_and_pwm_timing(self):
        self.run_waveform_checks("CheckYuntuETMRIdleOverflow", "eTMR idle overflow timing checks passed")

    def test_counter_match_and_pwm_routes(self):
        self.run_waveform_checks("CheckYuntuETMRTriggerRoutes", "eTMR trigger checks passed")

    def test_channel_compare_irq_and_dma(self):
        self.run_waveform_checks("CheckYuntuETMRChannelCompare", "eTMR comparison checks passed")

    def test_capture_pads_filters_and_dma(self):
        self.run_waveform_checks("CheckYuntuETMRCapture", "eTMR capture checks passed")

    def test_external_clock_pads_and_prescaler(self):
        self.run_waveform_checks("CheckYuntuETMRExternalClock", "eTMR external clock checks passed")

    def test_quadrature_modes_pins_and_interrupts(self):
        self.run_waveform_checks("CheckYuntuETMRQuadrature", "eTMR quadrature checks passed")

    def test_quadrature_overflow_latches_direction_until_acknowledged(self):
        self.run_register_checks(
            "cpu Clocked false\nmachine CheckYuntuETMRQuadratureOverflowDirection\nquit\n",
            "eTMR QDDIR preserves the pending quadrature overflow direction", csharp_source="YuntuETMRTests.cs",
        )

    def test_fault_filter_pwm_recovery_and_interrupt(self):
        self.run_waveform_checks('CheckYuntuETMRFaultRecovery "{backlight}"', "eTMR fault checks passed")

    def test_paired_pwm_and_dead_time(self):
        self.run_waveform_checks('CheckYuntuETMRPairedPWM "{backlight}"', "eTMR paired PWM checks passed")

    def test_paired_pwm_dead_time_keeps_its_clock_phase(self):
        self.run_waveform_checks('CheckYuntuETMRPairedPWMClockPhase "{backlight}"',
                                 "eTMR paired PWM retains its fractional dead-time clock phase")

    def test_dithered_modulus_and_pwm_edge(self):
        self.run_waveform_checks('CheckYuntuETMRDithering "{backlight}"', "eTMR dithering checks passed")

    def test_debug_halt_respects_dbgdis_on_internal_and_external_clocks(self):
        self.run_register_checks(
            "machine CheckYuntuETMRDebugHalt\nquit\n",
            "eTMR DBGDIS preserves internal and external counter phase", csharp_source="YuntuETMRTests.cs",
        )

    def test_global_base_synchronizes_internal_and_external_counters(self):
        self.run_register_checks(
            "cpu Clocked false\nmachine CheckYuntuETMRGlobalCounter\nquit\n",
            "eTMR GLOB and GLOBEN synchronize counters across the platform", csharp_source="YuntuETMRTests.cs",
        )

    def test_global_base_splits_into_two_timer_groups(self):
        self.run_register_checks(
            "cpu Clocked false\nmachine CheckYuntuETMRSplitTimeBase\nquit\n",
            "CIM splits and merges the eTMR global time base", csharp_source="YuntuETMRTests.cs",
        )

    def test_counter_write_uses_selected_initial_source(self):
        self.run_register_checks(
            "cpu Clocked false\nmachine CheckYuntuETMRCounterInitialSource\nquit\n",
            "eTMR CNT writes use the documented initial source", csharp_source="YuntuETMRTests.cs",
        )

    def test_cim_sync_reaches_individual_etmr_hwtrig1_inputs(self):
        self.run_register_checks(
            "cpu Clocked false\nmachine CheckYuntuETMRCIMSync\nquit\n",
            "CIM SS1C drives individual eTMR HWTRIG1 inputs", csharp_source="YuntuETMRTests.cs",
        )

    def test_ipc_reset_holds_timer_registers_and_outputs(self):
        self.run_register_checks(
            "cpu Clocked false\nmachine CheckYuntuETMRHeldReset\nquit\n",
            "eTMR holds reset state until IPC releases SWREN", csharp_source="YuntuETMRTests.cs",
        )

    def test_guest_ipc_gate_fault(self):
        self.run_register_checks(
            "machine CheckYuntuETMRGuestGateFault\nquit\n",
            "eTMR1 guest access faults with IPC74 closed and succeeds after reopening", csharp_source="YuntuETMRTests.cs",
        )

    def test_guest_status_observes_elapsed_compare(self):
        self.run_register_checks(
            "machine CheckYuntuETMRGuestCompareStatus\nquit\n",
            "eTMR guest STS reports an elapsed compare without a prior timer read", csharp_source="YuntuETMRTests.cs",
        )

    def test_guest_stmia_writes_control_and_sync_once(self):
        self.run_register_checks(
            "machine CheckYuntuETMRGuestStoreMultiple\nquit\n",
            "eTMR guest STMIA writes CTRL and SYNC once at the guest deadline", csharp_source="YuntuETMRTests.cs",
        )

    def test_guest_ldok_arms_pwm_shadow_load_at_write_time(self):
        self.run_register_checks(
            "machine CheckYuntuETMRGuestShadowLoad\nquit\n",
            "eTMR guest LDOK arms PWM shadow loading at the guest write time", csharp_source="YuntuETMRTests.cs",
        )

    def test_channel_mask_applies_to_pwm(self):
        self.run_register_checks(
            "cpu Clocked false\nmachine CheckYuntuETMRChannelMaskMode\nquit\n",
            "eTMR CHMASK controls PWM output with independent compare drive", csharp_source="YuntuETMRTests.cs",
        )

    def test_register_fields_and_reserved_addresses(self):
        self.run_register_checks(
            "cpu Clocked false\nmachine CheckYuntuETMRRegisterFields\nquit\n",
            "eTMR register access follows the ME0 device pack fields", csharp_source="YuntuETMRTests.cs",
        )

    def test_erratum_e503002_odd_output_readback(self):
        self.run_register_checks(
            '''machine LoadPlatformDescriptionFromString """
etmrNominal: Timers.YuntuEnhancedTimer @ sysbus 0x40200000
    clocks: ipc
    clockIndex: 74
    dma: dma
    dmaRequest: 20
    separateDmaChannels: true
    quadratureDecoder: true
    mirrorOddOutputReadback: false
"""
cpu Clocked false
machine CheckYuntuETMROddOutputReadback
quit
''',
            "E503002 mirrors eTMR output readback without changing pads or capture", csharp_source="YuntuETMRTests.cs",
        )

    def test_modulus_match_reloads_before_overflow(self):
        self.run_register_checks(
            "cpu Clocked false\nmachine CheckYuntuETMRModulusMatchReload\nquit\n",
            "eTMR loads at MOD match and raises overflow on the following tick", csharp_source="YuntuETMRTests.cs",
        )

    def test_loading_frequency_and_cancellation(self):
        self.run_register_checks(
            "cpu Clocked false\nmachine CheckYuntuETMRLoadingFrequency\nquit\n",
            "eTMR register load frequency preserves pending values until the selected match",
            csharp_source="YuntuETMRTests.cs",
        )

    def test_midpoint_match_reloads_when_counter_wraps_to_initial(self):
        self.run_register_checks(
            "cpu Clocked false\nmachine CheckYuntuETMRMidpointAtInitial\nquit\n",
            "eTMR reloads at MID when the counter wraps to INIT", csharp_source="YuntuETMRTests.cs",
        )

    def test_ipc_reset_cancels_remaining_wrap_triggers(self):
        self.run_register_checks(
            "cpu Clocked false\nmachine CheckYuntuETMRResetBetweenTriggers\nquit\n",
            "eTMR reset cancels the interrupted wrap's remaining triggers", csharp_source="YuntuETMRTests.cs",
        )

    def test_cim_modulates_timer_output_pads(self):
        self.run_register_checks(
            "cpu Clocked false\nmachine CheckYuntuETMRPadModulation\nquit\n",
            "CIM combines eTMR outputs with their internal CH1 carriers", csharp_source="YuntuETMRTests.cs",
        )

    def test_pwm_and_periodic_irq_resume_on_the_original_clock_phase(self):
        self.run_register_checks(
            "cpu Clocked false\nmachine CheckYuntuETMRAndPTMRClockPhase\nquit\n",
            "eTMR PWM and pTMR IRQ retain their fractional clock phase", csharp_source="YuntuETMRTests.cs",
        )

    def test_pwm_period_stays_on_phase_across_edges_and_clock_gate(self):
        self.run_waveform_checks("CheckYuntuETMRPWMPeriodPhase",
                                 "eTMR preserves fractional cycles between PWM edges and wrap")

    def test_trigger_pulse_width_follows_fast_bus_cycles(self):
        self.run_waveform_checks("CheckYuntuETMRTriggerPulseTiming",
                                 "eTMR trigger pulses follow fast-bus cycles through the TMU")

    def test_filters_and_fault_stretch_keep_their_clock_phase(self):
        self.run_waveform_checks("CheckYuntuETMRFilterClockPhase",
                                 "eTMR input qualification and fault stretch retain their fractional clock phase")

    def run_waveform_checks(self, check, success, *, skip_reason=None):
        self.run_register_checks(f"cpu Clocked false\nmachine {check}\nquit\n", success,
                                 csharp_source="YuntuETMRWaveformTests.cs", skip_reason=skip_reason)

    def run_register_checks(self, commands, success, *, csharp_source=None, skip_reason=None):
        with tempfile.TemporaryDirectory(prefix="ipk-etmr-", dir="/tmp") as directory:
            scratch = Path(directory)
            backlight = scratch / "backlight"
            backlight.write_bytes(b"\x00")
            script = scratch / "etmr.resc"
            setup = platform_script(scratch)
            if csharp_source is not None:
                checks = scratch / csharp_source
                checks.symlink_to(PROJECT / "tests" / csharp_source)
                setup += f"include @{checks}\n"
            script.write_text(setup + commands.format(backlight=backlight, soc_power=scratch / "soc-power.sock"))
            run_renode_script(self, script, success, skip_reason=skip_reason)
