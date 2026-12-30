import unittest

from .test_support import run_firmware_check


class OriginalSPIDMATest(unittest.TestCase):
    def test_original_spi4_dma_transfers(self):
        self.check_original_spi4_dma_transfers(octet_interval_ns=2_000)

    def test_original_spi4_dma_transfers_at_linux_requested_rate(self):
        # Match the daemon's 10 MHz request; the physical ARK divider is outside this fixture.
        self.check_original_spi4_dma_transfers(octet_interval_ns=800)

    def test_original_spi4_rx_dma_recovers_after_partial_pcs_release(self):
        for interval in (2_000, 800):
            with self.subTest(octet_interval_ns=interval):
                self.check_original_spi4_dma_transfers(octet_interval_ns=interval, recover_partial_selection=True)

    def check_original_spi4_dma_transfers(self, octet_interval_ns, *, recover_partial_selection=False):
        if recover_partial_selection:
            check = "CheckYuntuOriginalSPIDMAPartialSelection"
            marker = "Original SPI4 RX DMA resumes after PCS releases an incomplete octet"
        else:
            check = "CheckYuntuOriginalSPIDMA"
            marker = "Original SPI4 driver DMA exchanges and interrupts verified"
        for bank in ("A", "B"):
            with self.subTest(bank=bank):
                run_firmware_check(
                    self, bank, "YuntuSPIFirmwareTests.cs",
                    f"{check} {str(bank == 'B').lower()} {octet_interval_ns}", marker,
                )
