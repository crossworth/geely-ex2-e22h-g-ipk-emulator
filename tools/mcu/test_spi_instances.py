import tempfile
import unittest
from pathlib import Path

from .probe import PROJECT, platform_script
from .test_support import run_renode_script


class SpiInstancesTest(unittest.TestCase):
    def test_spi4_guest_ipc_gate_fault(self):
        self.run_spi_check("CheckYuntuSPI4GuestGateFault", "SPI4 guest register access requires the IPC46 bus clock")

    def test_spi4_guest_interrupt_enable_delivers_pending_overflow(self):
        self.run_spi_check("CheckYuntuSPI4GuestReceiveOverflowIRQTiming", "SPI4 RX overflow IRQ follows the guest INTE write")

    def test_spi4_guest_tx_dma_enable_anchors_bandwidth(self):
        self.run_spi_check("CheckYuntuSPI4GuestTxDMAEnable", "SPI4 TX DMA starts at the guest CTRL write")

    def test_spi4_guest_tx_dma_watermark_anchors_bandwidth(self):
        self.run_spi_check("CheckYuntuSPI4GuestTxDMAWatermark", "SPI4 TX DMA starts at the guest TXFIFO.WATER write")

    def test_spi4_guest_rx_dma_watermark_anchors_bandwidth(self):
        self.run_spi_check("CheckYuntuSPI4GuestRxDMAWatermark", "SPI4 RX DMA starts at the guest RXFIFO.WATER write")

    def test_platform_spi_instances(self):
        self.run_spi_check("CheckYuntuSPIInstances", "IPK SPI instance checks passed", '''
machine LoadPlatformDescriptionFromString """
target0: SPI.YuntuSPITestTarget @ spi0 0
target1: SPI.YuntuSPITestTarget @ spi0 1
target2: SPI.YuntuSPITestTarget @ spi2 0
target4: SPI.YuntuSPITestTarget @ spi4 0
"""
''')

    def test_spi0_mode0_master_pads(self):
        self.run_spi_check("CheckYuntuSPI0MasterPads", "SPI0 mode 0 master shifts through the muxed pads")

    def test_spi0_guest_master_fifo_start_timing(self):
        self.run_spi_check("CheckYuntuSPI0GuestMasterStart", "SPI0 guest status reads follow the last SCK edge and PCS release")

    def test_spi0_guest_read_resumes_master_timing(self):
        self.run_spi_check("CheckYuntuSPI0GuestReceiveResume", "SPI0 master resumes after the guest DATA read frees an RX slot")

    def test_spi0_mode3_master_pads(self):
        self.run_spi_check("CheckYuntuSPI0Mode3MasterPads", "SPI0 mode 3 master shifts LSB-first through swapped pads")

    def test_spi0_dual_master_pads(self):
        self.run_spi_check("CheckYuntuSPI0DualMasterPads", "SPI0 dual master transmits and receives through both data pads")

    def test_spi0_quad_master_pads(self):
        self.run_spi_check("CheckYuntuSPI0QuadMasterPads", "SPI0 quad master shifts through all three bonded data pads")

    def test_spi0_master_pad_restart(self):
        self.run_spi_check("CheckYuntuSPI0MasterPadRestart", "SPI0 master pad restart preserves the new word and setup delay")

    def test_spi0_master_pcs_release_restart(self):
        self.run_spi_check("CheckYuntuSPI0MasterPCSReleaseRestart", "SPI0 PCS release preserves a replacement selection", '''
machine LoadPlatformDescriptionFromString """
target0: SPI.YuntuSPITestTarget @ spi0 0
target1: SPI.YuntuSPITestTarget @ spi0 1
"""
''')

    def test_spi0_master_pad_clock_source_switch(self):
        self.run_spi_check(
            "CheckYuntuSPI0MasterPadClockSourceSwitch",
            "SPI0 master SCK and RX_DATA preserve phase across clock source changes",
        )

    def test_spi0_fractional_pll_master_pads(self):
        self.run_spi_check(
            "CheckYuntuSPI0FractionalPLLMasterPads",
            "SPI0 master SCK preserves the fractional PLL timing",
        )

    def test_spi0_master_pad_dma_clock_source_switch(self):
        self.run_spi_check(
            "CheckYuntuSPI0MasterPadDMAClockSourceSwitch",
            "SPI0 RX DMA switches the clock before the master RX_DATA pulse starts",
        )

    def test_spi0_virtual_target_retains_fractional_receive_pulse_after_gate(self):
        self.run_spi_check(
            "CheckYuntuSPI0VirtualTargetReceiveClockPhase",
            "SPI0 registered target RX_DATA retains the fractional clock phase after gating",
            '''machine LoadPlatformDescriptionFromString """
target0: SPI.YuntuSPITestTarget @ spi0 0
"""''',
        )

    def run_spi_check(self, check, marker, attachments=""):
        with tempfile.TemporaryDirectory(prefix="ipk-spi-instances-", dir="/tmp") as directory:
            scratch = Path(directory)
            checks = scratch / "YuntuSPITests.cs"
            checks.symlink_to(PROJECT / "tests" / checks.name)
            script = scratch / "spi-instances.resc"
            script.write_text(platform_script(scratch) + f'''
include @{checks}
{attachments}
cpu IsHalted true
machine {check}
quit
''')
            run_renode_script(self, script, marker)
