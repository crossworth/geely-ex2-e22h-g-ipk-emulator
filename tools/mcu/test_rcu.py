import subprocess
import unittest

from .probe import PROJECT
from .test_support import renode_for_tests, run_firmware_check, test_firmware


class ResetControllerTest(unittest.TestCase):
    def test_pin_filter_and_core_clock(self):
        renode = renode_for_tests()
        result = subprocess.run(
            [PROJECT / "tests" / "run.sh", "rcu", renode],
            stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, timeout=35,
        )
        self.assertEqual(result.returncode, 0, result.stdout)
        self.assertIn("PCU receives WFI at the instruction deadline", result.stdout)
        self.assertIn("GPIO IRQ63 resumes WFI in DeepSleep and Standby", result.stdout)
        self.assertIn("PowerDown SRAM retention survives a RESET_b wake", result.stdout)
        self.assertIn("WFI wake eligibility controls PowerDown at the final acknowledgement", result.stdout)
        self.assertIn("PCU acknowledgement timeout and cancellation checks passed", result.stdout)
        self.assertIn("PA5 ALT7 input sets RSSR.PIN once", result.stdout)
        self.assertIn("PA5 ALT7 output preserves RSSR.SW", result.stdout)
        self.assertIn("Explicit POR clears SRAM and restores the power-on clock and status domains", result.stdout)
        self.assertIn("RCU pin filter timing follows the guest RPFR write", result.stdout)
        self.assertIn("PCU IRQ20 resumes guest WFI and releases after both acknowledgements", result.stdout)

    def test_original_firmware_restarts_after_powerdown(self):
        self.run_original_rcu_check(
            "A", "CheckYuntuRCUFirmwareRestart false", "Original bank A returned to FreeRTOS after PA5 reset in PowerDown",
        )

    def test_original_bank_b_restarts_after_pa5_reset_in_powerdown(self):
        self.run_original_rcu_check(
            "B", "CheckYuntuRCUFirmwareRestart true", "Original bank B returned to FreeRTOS after PA5 reset in PowerDown",
        )

    def test_original_bank_b_clears_and_omits_watchdog_reset_cause(self):
        self.run_original_rcu_check(
            "B", "CheckYuntuRCUFirmwareWatchdogDiagnostic", "Original bank B cleared and omitted the watchdog reset cause",
        )

    def test_original_bank_a_watchdog_interrupt_requests_software_reset(self):
        self.run_original_rcu_check(
            "A", "CheckYuntuRCUFirmwareWatchdogInterrupt",
            "Original bank A handled the first watchdog timeout and requested software reset",
        )

    def test_original_firmware_decodes_low_power_acknowledge_timeout(self):
        self.run_original_rcu_check(
            "A", "CheckYuntuRCUFirmwareLowPowerAcknowledge false",
            "Original bank A wrote and verified its LPACK diagnostic through DFlash",
        )

    def test_original_bank_b_decodes_low_power_acknowledge_timeout(self):
        self.run_original_rcu_check(
            "B", "CheckYuntuRCUFirmwareLowPowerAcknowledge true",
            "Original bank B wrote and verified its LPACK diagnostic through DFlash",
        )

    def test_original_firmware_returns_from_interrupted_powerdown_wfi(self):
        self.run_original_rcu_check(
            "A", "CheckYuntuRCUFirmwareInterruptedPowerDown false",
            "Original bank A returned from an interrupted WFI and requested software reset",
        )

    def test_original_bank_b_returns_from_interrupted_powerdown_wfi(self):
        self.run_original_rcu_check(
            "B", "CheckYuntuRCUFirmwareInterruptedPowerDown true",
            "Original bank B returned from an interrupted WFI and requested software reset",
        )

    def test_original_boot_state_uses_dflash_before_regfile(self):
        dflash = test_firmware().dflash
        initial = dflash.read_bytes()
        for bank in ("A", "B"):
            with self.subTest(bank=bank):
                self.run_original_rcu_check(
                    bank, f"CheckYuntuRCUFirmwareBootState {str(bank == 'B').lower()}",
                    "Original firmware selected the retained register and then the programmed DFlash boot state",
                )
        self.assertEqual(dflash.read_bytes(), initial, "The boot state check changed the DFlash backup")

    def run_original_rcu_check(self, bank, command, success):
        run_firmware_check(self, bank, "YuntuRCUTests.cs", command, success)
