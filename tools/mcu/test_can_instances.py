import tempfile
import unittest
from pathlib import Path

from .probe import platform_script, reset_script
from .test_support import include_checks, run_renode_script, test_firmware


class CanInstancesTest(unittest.TestCase):
    def test_guest_gate_fault(self):
        self.run_renode("CheckYuntuFlexCANGuestGateFault", "IPK FlexCAN guest gate fault checks passed")

    def test_ipc_reset(self):
        self.run_renode("CheckYuntuFlexCANIPCReset", "IPK FlexCAN IPC reset checks passed")

    def test_software_reset(self):
        self.run_renode("CheckYuntuFlexCANSoftReset", "IPK FlexCAN software reset checks passed")

    def test_receive_mailbox_busy_reset(self):
        self.run_renode("CheckYuntuFlexCANReceiveMailboxBusyReset", "IPK FlexCAN receive mailbox BUSY reset checked")

    def test_guest_stmia_writes_mcr_and_ctrl1_once(self):
        self.run_renode(
            "CheckYuntuFlexCANGuestStoreMultiple", "Guest STMIA writes CAN0 MCR and CTRL1 once at the guest deadline",
        )

    def test_configuration_protection(self):
        self.run_renode("CheckYuntuFlexCANConfigurationProtection", "IPK FlexCAN configuration protection checks passed")

    def test_global_mask_protection(self):
        self.run_renode("CheckYuntuFlexCANGlobalMaskProtection", "IPK FlexCAN global mask protection checks passed")

    def test_timer_sync_write_collision(self):
        self.run_renode("CheckYuntuFlexCANTimerSyncWriteCollision", "IPK FlexCAN TIMER synchronization collision checked")

    def test_guest_timer_reads_follow_nominal_bit_clock(self):
        self.run_renode("CheckYuntuFlexCANGuestTimerRead", "CAN0 guest TIMER reads follow the nominal bit clock",
                        checks_file="YuntuFlexCANTimerReadTests.cs")

    def test_fractional_protocol_clock_timer(self):
        self.run_renode("CheckYuntuFlexCANFractionalProtocolClockTimer", "IPK FlexCAN fractional protocol clock TIMER checked")

    def test_fractional_protocol_clock_loopback(self):
        self.run_renode("CheckYuntuFlexCANFractionalProtocolClockLoopback", "IPK FlexCAN loopback retains exact protocol clock deadlines")

    def test_can1_firmware_legacy_fifo_filters(self):
        self.run_renode("CheckYuntuCAN1FirmwareLegacyFIFOFilters", "IPK CAN1 firmware legacy FIFO filters checked")

    def test_legacy_fifo_interrupt_remap(self):
        self.run_renode("CheckYuntuFlexCANLegacyFIFOInterruptRemap", "IPK FlexCAN legacy FIFO interrupt remap checks passed")

    def test_legacy_fifo_flush_flags(self):
        self.run_renode("CheckYuntuFlexCANLegacyFIFOFlushFlags", "IPK FlexCAN legacy FIFO flush flag checks passed")

    def test_freeze_exit_bus_synchronization(self):
        self.run_renode("CheckYuntuFlexCANFreezeExitBusSynchronization", "IPK FlexCAN bus synchronization after Freeze checked")

    def test_recovery_edge_filter(self):
        self.run_renode("CheckYuntuFlexCANRecoveryEdgeFilter", "IPK FlexCAN recovery edge filter checks passed")

    def test_fault_confinement(self):
        self.run_renode("CheckYuntuFlexCANFaultConfinement", "IPK FlexCAN fault confinement checks passed")

    def test_loopback_receive_error_counter(self):
        self.run_renode("CheckYuntuFlexCANLoopbackReceiveErrorCounter", "IPK FlexCAN loopback receive error counter checked")

    def test_simultaneous_fd_data_collisions(self):
        self.run_renode("CheckYuntuFlexCANFDCollisions", "IPK FlexCAN simultaneous FD data collision checks passed")

    def test_fd_receive_rtr_mask(self):
        self.run_renode("CheckYuntuFlexCANFDReceiveRTRMask", "IPK FlexCAN FD RTR mask checks passed")

    def test_replay_move_in(self):
        self.run_renode("CheckYuntuFlexCANReplayMoveIn", "IPK FlexCAN replay move-in checks passed")

    def test_receive_mailbox_busy(self):
        self.run_renode("CheckYuntuFlexCANReceiveMailboxBusy", "IPK FlexCAN receive mailbox BUSY checked")

    def test_receive_mailbox_irq_mask(self):
        self.run_renode("CheckYuntuFlexCANReceiveMailboxIRQMask", "IPK FlexCAN MB34 deferred receive IRQ timing checked")

    def test_receive_mailbox_busy_snapshot(self):
        self.run_renode("CheckYuntuFlexCANReceiveMailboxBusySnapshot", "IPK FlexCAN mailbox BUSY snapshot checked",
                        checks_file="YuntuFlexCANSnapshotTests.cs")

    def test_classic_replay_sample_window(self):
        self.run_renode("CheckYuntuFlexCANClassicReplaySampleWindow", "IPK FlexCAN classic replay sampling window checked")

    def test_classic_receive_protocol_errors(self):
        self.run_renode("CheckYuntuFlexCANClassicReceiveProtocolErrors",
                        "FlexCAN classic RX latches protocol errors and drops malformed frames")

    def test_fd_receive_protocol_errors(self):
        self.run_renode("CheckYuntuFlexCANFDReceiveProtocolErrors",
                        "FlexCAN ISO FD RX separates nominal and fast protocol errors")

    def test_fd_protocol_exception(self):
        self.run_renode("CheckYuntuFlexCANFDProtocolException", "FlexCAN FD protocol exception and reintegration checked")

    def test_pretended_networking_identifiers(self):
        self.run_renode("CheckYuntuFlexCANPretendedNetworkingIdentifiers", "IPK FlexCAN Pretended Networking identifier checks passed")

    def test_pretended_networking_rx_remux(self):
        self.run_renode("CheckYuntuFlexCANPretendedNetworkingRxRemux", "IPK FlexCAN Pretended Networking RX remux checked")

    def test_pretended_networking_fast_bus_timeout(self):
        self.run_renode("CheckYuntuFlexCANPretendedNetworkingFastBusTimeout", "IPK FlexCAN Pretended Networking Fast Bus timeout checked")

    def test_platform_can_instances(self):
        self.run_renode("CheckYuntuFlexCANInstances", "IPK FlexCAN instance checks passed")

    def test_receive_ram_initialization(self):
        self.run_renode("CheckYuntuFlexCANReceiveRAMInitialization", "IPK FlexCAN receive RAM initialization checks passed")

    def test_serial_message_buffers(self):
        self.run_renode("CheckYuntuFlexCANSerialMessageBuffers", "IPK FlexCAN serial message buffer checks passed")

    def test_serial_buffer_ecc(self):
        self.run_renode("CheckYuntuFlexCANSerialBufferECC", "IPK FlexCAN serial buffer ECC checks passed")

    def test_fifo_serial_ecc(self):
        self.run_renode("CheckYuntuFlexCANFIFOSerialECC", "IPK FlexCAN FIFO serial ECC checks passed")

    def test_high_resolution_timestamps(self):
        self.run_renode("CheckYuntuFlexCANHighResolutionTimestamps", "IPK FlexCAN high-resolution timestamp checks passed")

    def test_timestamp_ecc(self):
        self.run_renode("CheckYuntuFlexCANTimestampECC", "IPK FlexCAN timestamp ECC checks passed")

    def test_host_mailbox_ecc(self):
        self.run_renode("CheckYuntuFlexCANHostMailboxECC", "IPK FlexCAN host mailbox ECC checks passed")

    def test_host_mailbox_ecc_preserves_lock(self):
        self.run_renode("CheckYuntuFlexCANHostMailboxECCLock", "FlexCAN host ECC faults preserve the receive mailbox lock")

    def test_transmit_mailbox_ecc(self):
        self.run_renode("CheckYuntuFlexCANTransmitMailboxECC", "IPK FlexCAN transmit mailbox ECC checks passed")

    def test_transmit_serial_buffer_ecc(self):
        self.run_renode("CheckYuntuFlexCANTransmitSerialECC", "IPK FlexCAN transmit serial ECC checks passed")

    def test_transmit_arbitration_ecc(self):
        self.run_renode("CheckYuntuFlexCANTransmitArbitrationECC", "IPK FlexCAN transmit arbitration ECC checks passed")

    def test_receive_mailbox_ecc(self):
        self.run_renode("CheckYuntuFlexCANReceiveMailboxECC", "IPK FlexCAN receive mailbox ECC checks passed")

    def test_enhanced_fifo_ecc(self):
        self.run_renode("CheckYuntuFlexCANEnhancedFIFOECC", "IPK FlexCAN enhanced FIFO ECC checks passed")

    def test_receive_mask_ecc(self):
        self.run_renode("CheckYuntuFlexCANReceiveMaskECC", "IPK FlexCAN receive mask ECC checks passed")

    def test_original_firmware_replays_lighting_and_expires_can_signal(self):
        self._run_original_lighting_replay(receive_over_pin=False)

    def test_original_firmware_receives_ucom_over_the_rx_pin(self):
        self._run_original_lighting_replay(receive_over_pin=True)

    def test_original_backlight_pwm_reaches_lcd(self):
        firmware = test_firmware()
        for bank in ("A", "B"):
            with self.subTest(bank=bank), tempfile.TemporaryDirectory(prefix="ipk-lcd-", dir="/tmp") as directory:
                backlight = Path(directory) / "backlight"
                backlight.write_bytes(b"\x00")
                self.run_renode(
                    f'CheckYuntuBacklightReplay "{backlight}"',
                    "Original firmware drove CAN backlight levels 1 and 9 through PA12 to the LCD",
                    checks_file="YuntuCANLightingTests.cs", firmware=firmware, bank=bank, timeout=90,
                )

    def test_original_bank_a_requests_reset_over_ucom_rx_pin(self):
        self._run_original_ucom_reset("A")

    def test_original_bank_b_requests_reset_over_ucom_rx_pin(self):
        self._run_original_ucom_reset("B")

    def test_original_firmware_rearms_ucom_after_frame_error(self):
        firmware = test_firmware()
        for bank in ("A", "B"):
            with self.subTest(bank=bank):
                self.run_renode(
                    f"CheckYuntuUCOMFrameErrorRecovery {str(bank == 'B').lower()}",
                    f"Original bank {bank} re-armed UCOM reception after a framing error",
                    checks_file="YuntuCANLightingTests.cs", firmware=firmware, bank=bank,
                )

    def test_original_ivi_off_after_quiet_network_release(self):
        firmware = test_firmware()
        for bank in ("A", "B"):
            for acknowledge, path in ((True, "PE8/PB5/PB4 acknowledgement"), (False, "PE8 timeout")):
                with self.subTest(bank=bank, acknowledge=acknowledge):
                    self.run_renode(
                        f"CheckYuntuIviOffAfterQuietNetworkRelease {str(bank == 'B').lower()} {str(acknowledge).lower()}",
                        f"Original firmware completed Ivi Off after quiet network release and {path}",
                        checks_file="YuntuCANLightingTests.cs", firmware=firmware, bank=bank, timeout=60,
                    )

    def _run_original_ucom_reset(self, bank):
        self.run_renode(
            f"CheckYuntuUCOMResetRequest {str(bank == 'B').lower()}",
            f"Original bank {bank} processed the UCOM reset request and returned to FreeRTOS",
            checks_file="YuntuCANLightingTests.cs", firmware=test_firmware(), bank=bank,
        )

    def _run_original_lighting_replay(self, receive_over_pin):
        firmware = test_firmware()
        for bank in ("A", "B"):
            with self.subTest(bank=bank):
                self.run_renode(
                    f"CheckYuntuCANLightingReplay {str(receive_over_pin).lower()}",
                    "Original firmware published CAN hazard indicators and their timeout over UCOM",
                    checks_file="YuntuCANLightingTests.cs",
                    firmware=firmware,
                    bank=bank,
                )

    def test_error_passive_transmit_suspension(self):
        self.run_renode("CheckYuntuFlexCANPassiveSuspend", "FlexCAN error-passive suspension and peer reception verified")

    def test_self_wake_masked_acknowledgement(self):
        self.run_renode("CheckYuntuFlexCANSelfWake", "IPK FlexCAN self-wake acknowledgement checked")

    def test_doze_request_during_reception(self):
        self.run_renode("CheckYuntuFlexCANDozeRequestDuringReception", "IPK FlexCAN Doze request during reception checked")

    def test_flexcan_wakes_cortexm_from_deep_sleep(self):
        self.run_renode("CheckYuntuFlexCANDeepSleep", "IPK FlexCAN DeepSleep wake checked")

    def test_filtered_wake_from_doze_and_deep_sleep(self):
        self.run_renode("CheckYuntuFlexCANFilteredWake", "IPK FlexCAN filtered wake checked")

    def test_pretended_networking_wakes_cortexm_from_deep_sleep(self):
        self.run_renode("CheckYuntuFlexCANPretendedNetworkingDeepSleep", "IPK FlexCAN Pretended Networking DeepSleep wake checked")

    def test_active_can_transmission_drains_before_deep_sleep(self):
        self.run_renode("CheckYuntuFlexCANLowPowerDrain true 0", "IPK FlexCAN low-power entry drains the active frame")

    def test_active_can_reception_drains_before_deep_sleep(self):
        self.run_renode("CheckYuntuFlexCANLowPowerDrain false 0", "IPK FlexCAN low-power entry drains the active frame")

    def test_active_can_reception_drains_before_standby(self):
        self.run_renode("CheckYuntuFlexCANLowPowerDrain false 3", "IPK FlexCAN low-power entry drains the active frame")

    def test_active_can_transmission_drains_before_power_down(self):
        self.run_renode("CheckYuntuFlexCANLowPowerDrain true 1", "IPK FlexCAN low-power entry drains the active frame")

    def test_active_can_transmission_times_out_before_power_down(self):
        self.run_renode("CheckYuntuFlexCANLowPowerTimeout", "IPK FlexCAN active transmission LPACK timeout checked")

    def run_renode(self, check, marker, *, checks_file="YuntuFlexCANTests.cs", firmware=None, bank=None, timeout=35):
        with tempfile.TemporaryDirectory(prefix="ipk-can-instances-", dir="/tmp") as directory:
            scratch = Path(directory)
            script = scratch / "can-instances.resc"
            setup = platform_script(scratch) if firmware is None else reset_script(scratch, firmware, bank)
            cpu_state = "cpu IsHalted true" if firmware is None else "logLevel 3"
            script.write_text(setup + f"""
{include_checks(scratch, checks_file)}
{cpu_state}
machine {check}
quit
""")
            run_renode_script(self, script, marker, timeout=timeout)
