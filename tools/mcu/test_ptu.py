import tempfile
import unittest
from pathlib import Path

from .probe import PROJECT, platform_script
from .test_support import run_renode_script


class ProgrammableTriggerUnitTest(unittest.TestCase):
    def test_triggers_and_timing(self):
        self.run_checks("CheckYuntuPTU", "PTU trigger and timing checks passed", clocked=False)

    def test_fractional_pll_fast_bus_deadline(self):
        self.run_checks("CheckYuntuPTUFractionalPLLDeadline", "PTU fast-bus deadline retains the PLL clock ratio", clocked=False)

    def test_guest_status_at_compare(self):
        self.run_checks("CheckYuntuPTUGuestStatus", "PTU guest register timing checks passed", clocked=True)

    def test_ptu0_guest_ipc_gate_fault(self):
        self.run_checks("CheckYuntuPTUGuestGateFault", "PTU0 guest register access requires the IPC70 bus clock", clocked=True)

    def test_guest_store_multiple_triggers_ptu_once(self):
        self.run_checks(
            "CheckYuntuPTUStoreMultiple", "Guest STMIA triggers the PTU once and writes back its base", clocked=True,
        )

    def run_checks(self, command, expected, *, clocked):
        with tempfile.TemporaryDirectory(prefix="ipk-ptu-", dir="/tmp") as directory:
            scratch = Path(directory)
            checks = scratch / "YuntuPTUTests.cs"
            checks.symlink_to(PROJECT / "tests" / checks.name)
            script = scratch / "test.resc"
            script.write_text(platform_script(scratch) + f"""
include @{checks}
cpu Clocked {str(clocked).lower()}
machine {command}
quit
""")
            run_renode_script(self, script, expected)
