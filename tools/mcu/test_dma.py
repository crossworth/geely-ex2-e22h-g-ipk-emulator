import tempfile
import unittest
from pathlib import Path

from .probe import PROJECT, platform_script
from .test_support import run_renode_script


class DmaTest(unittest.TestCase):
    def test_minor_and_major_links_fire_at_separate_milestones(self):
        self.run_renode("CheckYuntuDMAMinorAndMajorLinks", "DMA minor and major links fire at their respective completions")

    def test_i2c2_rx_dma_reads_address_then_payload(self):
        self.run_renode("CheckYuntuI2C2AddressAndDataDMA",
                        "I2C2 RX DMA source 70 transfers the pending address before the received data byte",
                        fixture_name="YuntuI2CAddressDMATests.cs")

    def test_guest_repeated_mmio_instruction_accounting(self):
        self.run_renode(
            "CheckYuntuRepeatedDMAAccessAccounting",
            "Repeated guest DMA MMIO instructions preserve transfer order and accounting",
            fixture_name="YuntuMMIOAccountingTests.cs",
        )

    def test_guest_mmio_accounting_before_precise_bus_fault(self):
        self.run_renode(
            "CheckYuntuDMAAccessAccountingBeforeBusFault",
            "DMA MMIO accounting preserves precise BusFault timing and return",
            fixture_name="YuntuMMIOAccountingTests.cs",
        )

    def test_guest_mmio_accounting_on_short_grant(self):
        self.run_renode(
            "CheckYuntuDMAAccessAccountingOnShortGrant",
            "Guest DMA MMIO accounting preserves progress across a short execution grant",
            fixture_name="YuntuMMIOAccountingTests.cs",
        )

    def test_gpio_edge_requests(self):
        self.run_renode("CheckYuntuGPIOEdgeDMA", "GPIO DMA requests verified")

    def test_gpio_digital_filter(self):
        self.run_renode("CheckYuntuGPIOFilterDMA", "GPIO digital filter qualifies PDIR, IRQ and DMA")

    def test_gpio_filter_preserves_fractional_pll_rate_through_ipc_gate(self):
        self.run_renode("CheckYuntuGPIOFilterPLL", "GPIO filter preserves the fractional PLL rate through its IPC gate")

    def test_gpio_filter_from_cpu(self):
        self.run_renode("CheckYuntuGPIOFilterFromCPU", "GPIO filter deadline follows guest pad changes")

    def test_guest_gpio_output_and_unfiltered_irq_follow_store(self):
        self.run_renode("CheckYuntuGPIOGuestOutputIRQ", "GPIO PA11 output and unfiltered IRQ follow the guest PSOR write",
                        fixture_name="YuntuGPIOOutputTests.cs")

    def test_guest_gpio_level_irq_follows_pcr_store(self):
        self.run_renode(
            "CheckYuntuGPIOGuestLevelIRQConfiguration", "GPIO unfiltered level IRQ follows guest PCR configuration",
            fixture_name="YuntuGPIOOutputTests.cs",
        )

    def test_guest_gpio_level_irq_follows_input_enable_store(self):
        self.run_renode(
            "CheckYuntuGPIOGuestInputEnable", "GPIO unfiltered level IRQ follows the guest PIER write",
            fixture_name="YuntuGPIOOutputTests.cs",
        )

    def test_released_gpio_pull_up_to_external_low_wakes_wku(self):
        self.run_renode("CheckYuntuGPIOPulledPadWake", "GPIO PE3 falls from its pull-up into a WKU4 wake",
                        fixture_name="YuntuGPIOWakeTests.cs")

    def test_guest_pctrl_mux_connects_gpio_output_at_store(self):
        self.run_renode("CheckYuntuPCTRLGuestMuxDrive", "PCTRLA mux connects the PA4 output at the guest PCR4 store",
                        fixture_name="YuntuPCTRLTests.cs")

    def test_guest_store_multiple_toggles_gpio_once(self):
        self.run_renode("CheckYuntuGPIOStoreMultipleToggle", "guest STMIA toggles the GPIO output once")

    def test_gpio_guest_ipc_gate_fault(self):
        self.run_renode("CheckYuntuGPIOGuestGateFault", "GPIO guest access faults with IPC17 closed and succeeds after reopening")

    def test_always_on_requests(self):
        self.run_renode("CheckYuntuAlwaysOnDMA", "Both always-on DMA sources verified")

    def test_ram_descriptor_reload(self):
        self.run_renode("CheckYuntuDMAReload", "DMA RAM descriptor reload verified")

    def test_request_arrival_during_descriptor_reload(self):
        self.run_renode("CheckYuntuDMAReloadRequestArrival", "DMA reload deadline applies to newly arriving requests")

    def test_independent_descriptor_reload_deadlines(self):
        self.run_renode("CheckYuntuDMAIndependentReloads", "DMA descriptor reload deadlines are independent")

    def test_independent_repeat_request_deadlines(self):
        self.run_renode("CheckYuntuDMAIndependentRepeats", "DMA repeated request deadlines are independent")

    def test_ipc_clock_and_reset(self):
        self.run_renode("CheckYuntuDMAClockControl", "DMA IPC clock and reset verified")

    def test_dma_guest_ipc_gate_fault(self):
        self.run_renode("CheckYuntuDMAGuestGateFault", "DMA guest access faults with IPC8 closed and succeeds after reopening")

    def test_guest_ipc_gate_resumes_dma_on_time(self):
        self.run_renode("CheckYuntuDMAGateFromCPU", "DMA reload deadline follows the guest IPC write")

    def test_self_link_arbitration(self):
        self.run_renode("CheckYuntuDMASelfLink", "DMA self-link arbitration verified")

    def test_cyclic_links_yield_to_virtual_time(self):
        self.run_renode("CheckYuntuDMACyclicLinks", "DMA cyclic links allow virtual time to advance")

    def test_cancel_after_current_transfer(self):
        self.run_renode("CheckYuntuDMACancel", "DMA cancellation verified")

    def test_ipc_reset_during_error_cancellation(self):
        self.run_renode("CheckYuntuDMAResetDuringCancellation", "DMA reset during cancellation verified")

    def test_descriptor_errors_and_pause(self):
        self.run_renode("CheckYuntuDMAErrors", "DMA descriptor errors and pause verified")

    def test_bandwidth_waits_between_bus_accesses(self):
        self.run_renode("CheckYuntuDMABandwidth", "DMA bandwidth waits verified")

    def test_guest_sdk_request_release_bandwidth(self):
        self.run_renode("CheckYuntuDMAGuestRequestRelease", "DMA bandwidth deadline follows the guest SDK request release")

    def test_guest_reqen_write_bandwidth(self):
        self.run_renode("CheckYuntuDMAGuestRequestEnable", "DMA bandwidth deadline follows the guest REQEN write")

    def test_guest_chmux_write_bandwidth(self):
        self.run_renode("CheckYuntuDMAGuestRequestMux", "DMA bandwidth deadline follows the guest CHMUX byte write")

    def test_guest_store_multiple_dma_admission(self):
        self.run_renode("CheckYuntuDMAStoreMultiple", "guest STMIA admits each DMA transfer once")

    def test_guest_start_reports_dma_transaction_initiator(self):
        self.run_renode("CheckYuntuDMATransactionInitiator", "DMA bus initiator survives guest software START")

    def test_guest_start_bus_errors_belong_to_dma(self):
        self.run_renode("CheckYuntuDMAGuestBusErrors", "DMA bus errors stay with DMA after guest software START")

    def test_fractional_core_clock_deadlines(self):
        self.run_renode("CheckYuntuDMAFractionalCoreClock", "DMA preserves fractional CORE_CLK deadlines")

    def test_simultaneous_spi_requests_use_dma_priority(self):
        self.run_renode("CheckYuntuDMASimultaneousSPIRequests", "DMA arbitrates simultaneous SPI requests together")

    def test_active_transfer_drains_before_low_power(self):
        self.run_renode("CheckYuntuDMALowPowerEntry", "DMA finishes the active transfer before low-power entry")

    def test_burst_sizes_and_strides(self):
        self.run_renode("CheckYuntuDMABursts", "DMA burst sizes and strides verified")

    def test_repeated_hardware_requests_after_done(self):
        self.run_renode("CheckYuntuDMARepeatedRequests", "DMA repeated hardware requests verified")

    def run_renode(self, check, marker, *, fixture_name="YuntuDMATests.cs"):
        with tempfile.TemporaryDirectory(prefix="ipk-dma-", dir="/tmp") as directory:
            scratch = Path(directory)
            checks = scratch / fixture_name
            checks.symlink_to(PROJECT / "tests" / checks.name)
            script = scratch / "dma.resc"
            script.write_text(platform_script(scratch) + f"""
include @{checks}
cpu IsHalted true
machine {check}
quit
""")
            run_renode_script(self, script, marker)
