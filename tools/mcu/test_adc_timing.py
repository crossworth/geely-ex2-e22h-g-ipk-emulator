from pathlib import Path
import socket
import tempfile
import unittest

from .probe import PROJECT, platform_script, reset_script
from .test_support import run_renode_script, test_firmware


class AdcTimingTest(unittest.TestCase):
    def test_original_bank_a_debounces_the_supply_adc(self):
        self.run_csharp_checks(
            "CheckYuntuOriginalSupply false",
            "Original bank A supply evaluator tracks ADC0 channel 9 and debounces its state",
            source="YuntuADCFirmwareTests.cs", bank="A", timeout=60,
        )

    def test_original_bank_b_debounces_the_supply_adc(self):
        self.run_csharp_checks(
            "CheckYuntuOriginalSupply true",
            "Original bank B supply evaluator tracks ADC0 channel 9 and debounces its state",
            source="YuntuADCFirmwareTests.cs", bank="B", timeout=60,
        )

    def test_original_thermistor_follows_external_adc_pads(self):
        for bank in ("A", "B"):
            with self.subTest(bank=bank):
                self.run_csharp_checks(
                    f"CheckYuntuOriginalThermistor {str(bank == 'B').lower()}",
                    f"Original bank {bank} thermistor follows ADC0 channels 6 and 7",
                    source="YuntuADCFirmwareTests.cs", bank=bank, timeout=60,
                )

    def test_panel_thermistor_inputs(self):
        self.run_csharp_checks("CheckYuntuADCPanelInputs", "Panel ADC pad routing checks passed")

    def test_acmp_dac_references(self):
        self.run_csharp_checks("CheckYuntuACMPDACReferences", "ACMP DAC reference checks passed", source="YuntuACMPTests.cs")

    def test_acmp_pad_routing(self):
        self.run_csharp_checks("CheckYuntuACMPPadRouting", "ACMP pad routing and mux handoff verified", source="YuntuACMPTests.cs")

    def test_acmp_trigger_and_window_routes(self):
        self.run_csharp_checks(
            "CheckYuntuACMPTriggerAndWindowRoutes", "ACMP trigger and window checks passed",
            source="YuntuACMPTests.cs",
        )

    def test_acmp_continuous_sampling_keeps_phase(self):
        self.run_csharp_checks(
            "CheckYuntuACMPContinuousPhase", "ACMP continuous sampling phase checks passed",
            source="YuntuACMPTests.cs",
        )

    def test_acmp_continuous_polarity_preserves_hysteresis(self):
        self.run_csharp_checks(
            "CheckYuntuACMPContinuousPolarity", "ACMP continuous output polarity checks passed",
            source="YuntuACMPTests.cs",
        )

    def test_acmp_edge_selection_preserves_pending_sample(self):
        self.run_csharp_checks(
            "CheckYuntuACMPEdgeSelection", "ACMP edge selection checks passed",
            source="YuntuACMPTests.cs",
        )

    def test_acmp_filter_counts_periodic_samples(self):
        self.run_csharp_checks(
            "CheckYuntuACMPFilterSampling", "ACMP periodic filter sampling checks passed",
            source="YuntuACMPTests.cs",
        )

    def test_acmp_filter_and_sampling_keep_exact_ipc_clock(self):
        self.run_csharp_checks(
            "CheckYuntuACMPExactIPCClock", "ACMP exact IPC clock checks passed",
            source="YuntuACMPTests.cs",
        )

    def test_acmp_filter_retains_samples_through_clock_gate(self):
        self.run_csharp_checks(
            "CheckYuntuACMPFilterClockGate", "ACMP periodic filter clock gate checks passed",
            source="YuntuACMPTests.cs",
        )

    def test_acmp_synchronized_trigger_keeps_exact_ipc_clock(self):
        self.run_csharp_checks(
            "CheckYuntuACMPFunctionalTriggerClock", "ACMP functional trigger clock checks passed",
            source="YuntuACMPTests.cs",
        )

    def test_acmp_fractional_pll_functional_clock(self):
        self.run_csharp_checks(
            "CheckYuntuACMPFractionalPLLFunctionalClock", "ACMP fractional PLL functional clock checks passed",
            source="YuntuACMPTests.cs",
        )

    def test_acmp_trigger_and_filter_use_exact_scu_divisors(self):
        self.run_csharp_checks("CheckYuntuACMPBusClock", "ACMP exact bus clock checks passed", source="YuntuACMPTests.cs")

    def test_acmp_standby_trigger_uses_retained_sirc(self):
        self.run_csharp_checks(
            "CheckYuntuACMPStandbyTrigger", "ACMP wakes from Standby through the retained TMU trigger",
            source="YuntuACMPTests.cs",
        )

    def test_acmp_shared_pad_selection(self):
        self.run_csharp_checks(
            "CheckYuntuACMPSharedPadSelection", "ACMP shared pad selection checks passed",
            source="YuntuACMPTests.cs",
        )

    def test_acmp_dedicated_pad_selection(self):
        self.run_csharp_checks(
            "CheckYuntuACMPDedicatedPadSelection", "ACMP dedicated pad selection checks passed",
            source="YuntuACMPTests.cs",
        )

    def test_acmp_one_shot_auto_disables_on_interrupt(self):
        self.run_csharp_checks(
            "CheckYuntuACMPOneShotAutoDisable", "ACMP one-shot automatic disable checks passed",
            source="YuntuACMPTests.cs",
        )

    def test_acmp_activity_pad_routes(self):
        self.run_csharp_checks("CheckYuntuACMPActivePads", "ACMP activity pad checks passed", source="YuntuACMPTests.cs")

    def test_acmp_power_down_wake_retains_mismatch(self):
        self.run_csharp_checks(
            "CheckYuntuACMPPowerDownWake", "ACMP PowerDown wake retains the channel mismatch",
            source="YuntuACMPTests.cs",
        )

    def test_acmp_common_power_down_wake_without_oscillators(self):
        self.run_csharp_checks(
            "CheckYuntuACMPCommonPowerDownWake", "ACMP common-mode edge wakes PowerDown with SIRC and SXOSC off",
            source="YuntuACMPTests.cs",
        )

    def test_acmp_dma_edge_selection(self):
        self.run_csharp_checks("CheckYuntuACMPDMARequest", "ACMP DMA edge checks passed", source="YuntuACMPTests.cs")

    def test_acmp_ipc_reset(self):
        self.run_csharp_checks("CheckYuntuACMPIPCReset", "ACMP IPC reset checks passed", source="YuntuACMPTests.cs")

    def test_adc0_internal_reference_channels(self):
        self.run_csharp_checks("CheckYuntuADCInternalReferences", "ADC internal reference checks passed")

    def test_adc_resolution_and_fifo_format(self):
        self.run_csharp_checks("CheckYuntuADCResolutionAndFIFOFormat", "ADC resolution and FIFO format checks passed")

    def test_status_clear_timing_and_minimum_cim_pulse(self):
        self.run_csharp_checks("CheckYuntuADCStatusClearAndCIMPulse", "ADC timing checks passed")

    def test_adc_trigger_uses_selected_clock_in_deep_sleep(self):
        self.run_csharp_checks("CheckYuntuADCTriggerClockInDeepSleep", "ADC DeepSleep trigger clock checks passed")

    def test_adc_irq_wakes_guest_from_deep_sleep(self):
        self.run_csharp_checks("CheckYuntuADCIRQWakeFromDeepSleep", "ADC0 IRQ39 resumes the guest from DeepSleep")

    def test_adc_standby_blocks_triggers_with_sirc_running(self):
        self.run_csharp_checks("CheckYuntuADCTriggerInStandby", "ADC Standby trigger checks passed")

    def test_adc_bus_trigger_uses_exact_scu_divisors(self):
        self.run_csharp_checks("CheckYuntuADCBusTriggerClock", "ADC exact bus trigger clock checks passed")

    def test_adc_synchronized_trigger_at_conversion_end(self):
        self.run_csharp_checks(
            "CheckYuntuADCSynchronizedTriggerAtConversionEnd", "ADC synchronized trigger at conversion end checks passed",
        )

    def test_adc_conversion_complete_feedback_through_tmu(self):
        self.run_csharp_checks("CheckYuntuADCConversionCompleteFeedback", "ADC conversion-complete feedback checks passed")

    def test_adc_watchdog_feedback_through_tmu(self):
        self.run_csharp_checks("CheckYuntuADCWatchdogFeedback", "ADC watchdog feedback checks passed")

    def test_adc_stop_remains_pending_during_conversion(self):
        self.run_csharp_checks("CheckYuntuADCStopDuringConversion", "ADC stop during conversion checks passed")

    def test_adc_status_clear_keeps_exact_ipc_clock(self):
        self.run_csharp_checks("CheckYuntuADCExactFlagClearClock", "ADC exact flag clear clock checks passed")

    def test_adc_guest_status_acknowledgements_keep_independent_deadlines(self):
        self.run_csharp_checks("CheckYuntuADCFlagClearFromCPU", "ADC guest status acknowledgements retain independent deadlines")

    def test_adc_guest_clears_multiple_flags_at_write_deadline(self):
        self.run_csharp_checks(
            "CheckYuntuADCGuestStatusClearDeadline", "ADC guest clears both status flags at the W1C deadline"
        )

    def test_ipc_reset_holds_adc_registers(self):
        self.run_csharp_checks("CheckYuntuADCIPCReset", "ADC IPC reset checks passed")

    def test_adc_register_and_fifo_access(self):
        self.run_csharp_checks("CheckYuntuADCRegisterAccess", "ADC register and FIFO access checks passed")

    def test_adc_debugger_and_word_dma_share_fifo(self):
        self.run_csharp_checks("CheckYuntuADCFIFOSharedWithDMA", "ADC shared FIFO and word DMA checks passed")

    def test_adc_continuous_dma_sequences(self):
        self.run_csharp_checks("CheckYuntuADCContinuousDMASequences", "ADC continuous DMA sequence checks passed")

    def test_adc_dual_dma_buffers(self):
        self.run_csharp_checks("CheckYuntuADCDualDMABuffers", "ADC dual DMA buffer checks passed")

    def test_adc_guest_reads_completed_result_without_polling(self):
        self.run_csharp_checks("CheckYuntuADCFIFOFromCPU", "ADC guest FIFO checks passed")

    def test_adc_guest_start_schedules_sequence_interrupt(self):
        self.run_csharp_checks(
            "CheckYuntuADCGuestStartDeadline", "ADC guest ADSTART schedules EOSEQ at the write deadline"
        )

    def test_adc_guest_writes_config_and_timing_once(self):
        self.run_csharp_checks(
            "CheckYuntuADCGuestTimingStoreMultiple", "ADC guest writes CFG0 and CFG1 once each in register order"
        )

    def test_adc_guest_clock_gate_fault(self):
        self.run_csharp_checks("CheckYuntuADCGuestGateFault", "ADC guest clock gate checks passed")

    def test_adc_guest_shutdown_reaches_deadline_without_polling(self):
        self.run_csharp_checks("CheckYuntuADCShutdownFromCPU", "ADC guest shutdown checks passed")

    def test_adc_guest_leaves_auto_off_without_polling(self):
        self.run_csharp_checks("CheckYuntuADCAutoOffFromCPU", "ADC guest auto-off checks passed")

    def test_adc_guest_read_resumes_waiting_conversion(self):
        self.run_csharp_checks("CheckYuntuADCWaitFromCPU", "ADC guest WAIT checks passed")

    def test_adc_guest_fifo_read_resumes_sequence_at_access_time(self):
        self.run_csharp_checks("CheckYuntuADCGuestFIFOResume", "ADC guest FIFO read resumes the suspended sequence once")

    def test_adc_pad_mux_is_applied_when_sampling(self):
        self.run_csharp_checks("CheckYuntuADCPadSampling", "ADC pin mux and held sampling checks passed")

    def test_adc_board_socket_respects_pin_mux(self):
        self.run_csharp_checks(
            "CheckYuntuADCBoardSocket", "ADC socket pad and raw stimulus checks passed", gpio_socket=True,
        )

    def test_adc_hardware_loop_retriggers(self):
        self.run_csharp_checks("CheckYuntuADCHardwareLoopRetriggers", "ADC hardware loop retrigger checks passed")

    def test_adc_trigger_mode_change(self):
        self.run_csharp_checks("CheckYuntuADCTriggerModeChange", "ADC trigger mode change checks passed")

    def test_watchdog_routes_and_fifo_overrun_policies(self):
        self.run_csharp_checks("CheckYuntuADCWatchdogAndFIFO", "ADC watchdog and FIFO checks passed")

    def test_conversion_modes_and_auto_off(self):
        self.run_csharp_checks("CheckYuntuADCConversionModesAndAutoOff", "ADC conversion mode checks passed")

    def test_temperature_sensor_channel(self):
        self.run_csharp_checks("CheckYuntuADCTemperatureSensorAndDisable", "ADC temperature sensor and disable checks passed")

    def test_fractional_clock_phase_across_conversion_steps(self):
        self.run_csharp_checks("CheckYuntuADCFractionalClockPhase", "ADC fractional clock phase checks passed")

    def test_adc_fractional_pll_functional_clock(self):
        self.run_csharp_checks("CheckYuntuADCFractionalPLLFunctionalClock", "ADC fractional PLL functional clock checks passed")

    def test_adc_fractional_pll_trigger_handoff(self):
        self.run_csharp_checks("CheckYuntuADCFractionalPLLTriggerHandoff", "ADC fractional PLL trigger handoff checks passed")

    def test_adc_prescaler_does_not_round_frequency(self):
        self.run_csharp_checks("CheckYuntuADCExactPrescaler", "ADC exact prescaler checks passed")

    def test_ipc_and_adc_prescalers_do_not_round_frequency(self):
        self.run_csharp_checks("CheckYuntuADCCombinedPrescalers", "ADC combined prescaler checks passed")

    def run_csharp_checks(self, check, success, *, source="YuntuADCTests.cs", bank=None, timeout=35,
                          gpio_socket=False):
        with tempfile.TemporaryDirectory(prefix="ipk-adc-", dir="/tmp") as directory:
            scratch = Path(directory)
            if gpio_socket:
                probe = scratch / "probe.sock"
                try:
                    with socket.socket(socket.AF_UNIX, socket.SOCK_DGRAM) as endpoint:
                        endpoint.bind(str(probe))
                except PermissionError as error:
                    self.skipTest(f"Unix datagram sockets are unavailable: {error}")
                check += f' "{scratch / "gpio.sock"}"'
            commands = f"cpu IsHalted true\nmachine {check}\nquit\n"
            script = scratch / "adc-timing.resc"
            setup = platform_script(scratch) if bank is None else reset_script(scratch, test_firmware(), bank)
            checks = scratch / source
            checks.symlink_to(PROJECT / "tests" / source)
            script.write_text(setup + f"include @{checks}\n" + commands)
            run_renode_script(self, script, success, timeout=timeout)
