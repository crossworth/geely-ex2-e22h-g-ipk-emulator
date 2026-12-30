import tempfile
import unittest
from pathlib import Path

from .probe import PROJECT, platform_script
from .test_support import run_renode_script


class SpiTest(unittest.TestCase):
    def test_spi4_guest_data_read_deasserts_rx_irq_at_instruction(self):
        self.run_spi_checks("CheckYuntuSPI4GuestReceiveRead", "SPI4 RX FIFO interrupt follows the guest DATA read")

    def test_slave_bit_order(self):
        self.run_spi_checks("CheckYuntuSPISlaveBitOrder", "SPI bit order checks passed")

    def test_spi4_guest_frame_acknowledgement_timing(self):
        self.run_spi_checks("CheckYuntuSPI4GuestFrameAcknowledge", "SPI4 FCIF acknowledgement follows the guest store")

    def test_spi4_mid_octet_release_preserves_samples_and_restarts_dma(self):
        self.run_spi_checks("CheckYuntuSPILinkMidOctetReleaseDMA",
                            "SPI4 host PCS release preserves wire samples and restarts RX DMA on the next octet")

    def test_spi4_mid_octet_disable_preserves_samples_and_restarts_dma(self):
        self.run_spi_checks("CheckYuntuSPILinkMidOctetDisableDMA",
                            "SPI4 disable preserves wire samples and restarts RX DMA after re-enable")

    def test_slave_functional_clock(self):
        self.run_spi_checks("CheckYuntuSPISlaveClock", "SPI clock checks passed")

    def test_slave_command_fifo(self):
        self.run_spi_checks("CheckYuntuSPISlaveCommandFIFO", "SPI command FIFO checks passed")

    def test_slave_receive_match(self):
        self.run_spi_checks("CheckYuntuSPISlaveReceiveMatch", "SPI receive match checks passed")

    def test_slave_frames(self):
        self.run_spi_checks("CheckYuntuSPISlaveFrames", "SPI slave frame checks passed")

    def test_spi4_mode3_slave_pads(self):
        self.run_spi_checks("CheckYuntuSPI4SlavePads", "SPI4 mode 3 shifts frames through the muxed pads")

    def test_spi4_slave_automatic_pcs_pads(self):
        self.run_spi_checks("CheckYuntuSPI4AutomaticSlavePads", "SPI4 AUTOPCS shifts consecutive GPIO frames without external PCS")

    def test_spi4_slave_rx_dma_clock_gate(self):
        self.run_spi_checks("CheckYuntuSPI4SlaveDMAClockGate", "SPI4 RX DMA can gate the slave clock without asserting IRQ")

    def test_spi4_slave_receive_trigger_reset(self):
        self.run_spi_checks("CheckYuntuSPI4SlaveReceiveTriggerReset", "SPI4 reset during RX_DATA preserves the new automatic selection")

    def test_spi4_mode0_slave_pads(self):
        self.run_spi_checks("CheckYuntuSPI4Mode0SlavePads", "SPI4 mode 0 samples leading edges and releases SOUT")

    def test_spi4_dual_slave_pads(self):
        self.run_spi_checks("CheckYuntuSPI4DualSlavePads", "SPI4 dual mode 3 shifts two bits per clock through its pads")

    def test_spi0_quad_slave_pads(self):
        self.run_spi_checks("CheckYuntuSPI0QuadSlavePads", "SPI0 quad slave shifts four bits per clock through its pads")

    def test_spi4_mode3_dma_bandwidth(self):
        self.run_spi_checks("CheckYuntuSPI4DMABandwidth", "Mode 3 SPI4 DMA bandwidth checks passed")

    def test_spi4_host_link_data_pins(self):
        self.run_spi_checks("CheckYuntuSPILinkPins", "SPI4 host link follows the configured data pins")

    def test_spi4_timed_host_word_edges(self):
        self.run_spi_checks("CheckYuntuSPILinkTimedWords", "SPI4 timed host link separates TX and RX word edges")

    def test_spi4_timed_host_partial_octets(self):
        self.run_spi_checks("CheckYuntuSPILinkTimedPartialOctets", "SPI4 timed host link clocks and replies to nine-bit words")

    def test_spi4_timed_host_partial_release(self):
        self.run_spi_checks("CheckYuntuSPILinkTimedPartialRelease", "SPI4 host PCS release preserves committed bits in a partial octet")

    def test_spi4_timed_host_reset(self):
        self.run_spi_checks("CheckYuntuSPILinkTimedReset", "SPI4 timed host reset preserves the completed prefix and fresh burst")

    def test_spi4_timed_host_clock_gate(self):
        self.run_spi_checks("CheckYuntuSPILinkTimedClockGate", "SPI4 timed host omits sampling edges while the functional clock is gated")

    def test_spi4_timed_host_data_remux(self):
        self.run_spi_checks(
            "CheckYuntuSPILinkTimedDataRemux",
            "SPI4 timed host applies SIN and SOUT remux on the subsequent wire samples",
        )

    def run_spi_checks(self, check, marker):
        with tempfile.TemporaryDirectory(prefix="ipk-spi-", dir="/tmp") as directory:
            scratch = Path(directory)
            checks = scratch / "YuntuSPISlaveTests.cs"
            checks.symlink_to(PROJECT / "tests" / checks.name)
            script = scratch / "spi.resc"
            script.write_text(platform_script(scratch) + f"""
include @{checks}
cpu IsHalted true
machine {check}
quit
""")
            run_renode_script(self, script, marker)
