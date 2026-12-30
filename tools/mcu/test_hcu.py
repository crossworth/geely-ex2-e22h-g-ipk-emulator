import tempfile
import unittest
from pathlib import Path

from .probe import platform_script
from .test_support import include_checks, run_renode_script


class HcuTest(unittest.TestCase):
    def test_guest_command_completion_deadline(self):
        self.run_check("CheckYuntuHCUGuestCommandDeadline", "HCU completion IRQ follows the guest command deadline")

    def test_chip_registers_and_public_vectors(self):
        self.run_check("CheckYuntuHCURegisters", "HCU FIFO, AES and SHA checks passed")

    def test_hcu_guest_ipc_gate_fault(self):
        self.run_check("CheckYuntuHCUGuestGateFault", "HCU guest register access requires the IPC103 bus clock")

    def test_ccm_setup_streaming_and_authentication(self):
        self.run_check("CheckYuntuHCUCCM", "HCU CCM RFC 3610 vector and altered-AAD rejection passed")

    def test_update_sized_cmac_validation(self):
        self.run_check("CheckYuntuHCUUpdateCMAC", "HCU update-sized CMAC accepts the matching payload and rejects altered data")

    def test_sm4_ecb(self):
        self.run_check("CheckYuntuHCUSM4", "HCU SM4-ECB standard vector passed in both directions")

    def test_efm_loads_selected_nvr_slot_into_hcu(self):
        self.run_check("CheckYuntuHCUKeyLoad", "EFM slot transfer to HCU verified")

    def test_efm_without_nvr_reports_failure(self):
        self.run_check("CheckYuntuHCUMissingNVR", "Missing HCU NVR reported without replacing the loaded key")

    def run_check(self, check, success_marker):
        with tempfile.TemporaryDirectory(prefix="ipk-hcu-test-", dir="/tmp") as directory:
            scratch = Path(directory)
            script = scratch / "test.resc"
            script.write_text(platform_script(scratch) + f"""
{include_checks(scratch, "YuntuHCUTests.cs")}
cpu IsHalted true
machine {check}
quit
""")
            run_renode_script(self, script, success_marker)
