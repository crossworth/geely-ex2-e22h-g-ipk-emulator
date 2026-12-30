import tempfile
import unittest
from pathlib import Path

from .probe import PROJECT, platform_script
from .test_support import run_renode_script


class LinFlexDTest(unittest.TestCase):
    def test_global_control(self):
        self.run_csharp_check("CheckYuntuLINFlexDGlobalControl", "LINFlexD global control verified")

    def test_baud_configuration(self):
        self.run_csharp_check("CheckYuntuLINFlexDBaudConfiguration", "LINFlexD baud configuration verified")

    def test_receive_timeout(self):
        self.run_csharp_check("CheckYuntuLINFlexDReceiveTimeout", "LINFlexD receive timeout verified")

    def test_frame_formats(self):
        self.run_csharp_check("CheckYuntuLINFlexDFrameFormats", "LINFlexD frame formats verified")

    def test_receive_errors(self):
        self.run_csharp_check("CheckYuntuLINFlexDReceiveErrors", "LINFlexD receive errors verified")

    def test_transmit_abort(self):
        self.run_csharp_check("CheckYuntuLINFlexDTransmitAbort", "LINFlexD transmission abort verified")

    def test_guest_register_access_requires_bus_clock(self):
        self.run_csharp_check("CheckYuntuLINFlexDGuestGateFault", "LINFlexD4 guest register access requires the IPC31 bus clock")

    def test_clock_phase(self):
        self.run_csharp_check("CheckYuntuLINFlexDClockPhase", "LINFlexD clock phase verified")

    def test_fractional_bus_clock(self):
        self.run_csharp_check("CheckYuntuLINFlexDFractionalBusClock", "LINFlexD exact fractional bus clocks verified")

    def test_timeout_wrap_at_fractional_bus_boundary(self):
        self.run_csharp_check("CheckYuntuLINFlexDTimeoutWrap", "LINFlexD exact timeout wrap verified")

    def test_consecutive_frames(self):
        self.run_csharp_check("CheckYuntuLINFlexDConsecutiveFrames", "LINFlexD consecutive frames verified")

    def test_uart_transmit_dma_drains_after_completion(self):
        self.run_csharp_check("CheckYuntuLINFlexDUARTTxDMADrain", "LINFlexD drains the UART FIFO after TX DMA completion")

    def test_uart_simultaneous_dma_requests(self):
        self.run_csharp_check("CheckYuntuLINFlexDUARTSimultaneousDMA", "LINFlexD arbitrates simultaneous UART DMA requests together")

    def test_uart_dma_enable_timing(self):
        self.run_csharp_check("CheckYuntuLINFlexDUARTDMAEnableTiming", "LINFlexD UART DMA requests follow the guest enable store")

    def test_uart_receive_dma_powerdown(self):
        self.run_csharp_check("CheckYuntuLINFlexDUARTPowerDown", "LINFlexD RX DMA releases PowerDown on INIT")

    def test_uart_receive_dma_deep_sleep(self):
        self.run_csharp_check("CheckYuntuLINFlexDUARTDeepSleep", "LINFlexD RX DMA releases DeepSleep on INIT")

    def test_uart_receive_dma_standby(self):
        self.run_csharp_check("CheckYuntuLINFlexDUARTStandby", "LINFlexD RX DMA releases Standby on INIT")

    def run_csharp_check(self, command, marker):
        with tempfile.TemporaryDirectory(prefix="ipk-linflexd-", dir="/tmp") as directory:
            scratch = Path(directory)
            script = scratch / "linflexd.resc"
            checks = scratch / "YuntuLINFlexDTests.cs"
            checks.symlink_to(PROJECT / "tests" / checks.name)
            script.write_text(platform_script(scratch) + f"""
include @{checks}
cpu IsHalted true
machine {command}
quit
""")
            run_renode_script(self, script, marker)
