import subprocess
import unittest

from .probe import PROJECT
from .test_support import renode_for_tests, run_firmware_check


class WakeupUnitTest(unittest.TestCase):
    def test_pin_filter_clocks_and_flags(self):
        renode = renode_for_tests()
        result = subprocess.run(
            [PROJECT / "tests" / "run.sh", "wku", renode],
            stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, timeout=35,
        )
        self.assertEqual(result.returncode, 0, result.stdout)
        self.assertIn("Guest acknowledges only its retained WKU wake flag after reset", result.stdout)
        self.assertIn("WKU guest PCR write faults with a closed IPC98 gate and succeeds after reopening", result.stdout)

    def test_original_firmware_restarts_on_configured_wku_edge(self):
        for bank, channel in (("A", 3), ("B", 7)):
            with self.subTest(bank=bank, channel=channel):
                run_firmware_check(
                    self, bank, "YuntuWKUFirmwareTests.cs", f"CheckYuntuOriginalWKU {str(bank == 'B').lower()}",
                    f"Original firmware returned to FreeRTOS and restored SPI4 through WKU{channel}",
                )

    def test_original_firmware_cancels_powerdown_when_pe9_falls(self):
        for bank in ("A", "B"):
            with self.subTest(bank=bank):
                run_firmware_check(
                    self, bank, "YuntuWKUFirmwareTests.cs",
                    f"CheckYuntuOriginalPowerDownCancellation {str(bank == 'B').lower()}",
                    "Original firmware canceled PowerDown, restarted FreeRTOS and decoded SYSRESETREQ",
                )
