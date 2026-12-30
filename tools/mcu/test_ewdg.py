import tempfile
import unittest
from pathlib import Path

from .probe import PROJECT, platform_script
from .test_support import run_renode_script


class ExternalWatchdogTest(unittest.TestCase):
    def test_service_windows_and_fault_output(self):
        self.run_check("CheckYuntuEWDGServiceWindows", "EWDG clock selection, pin routing and reset verified")

    def test_fault_input_respects_pad_pulls_and_external_drive(self):
        self.run_check("CheckYuntuEWDGInputPulls", "EWDG input respects pad pulls and external drive")

    def test_software_reset_clears_fault_and_configuration_locks(self):
        self.run_check("CheckYuntuEWDGSoftwareReset", "EWDG software reset clears faults and write-once locks")

    def test_locked_write_raises_cpu_bus_fault(self):
        self.run_check("CheckYuntuEWDGLockedWriteFault", "EWDG locked MMIO write raised a precise Cortex-M BusFault")

    def test_guest_stores_observe_bus_cycle_service_window(self):
        for late in ("true", "false"):
            with self.subTest(late_second_key=late):
                self.run_check(f"CheckYuntuEWDGGuestService {late}", "EWDG service window follows Cortex-M store timing")

    def test_guest_store_multiple_configures_write_once_compares(self):
        self.run_check(
            "CheckYuntuEWDGCompareStoreMultiple", "EWDG STMIA commits both write-once compare registers",
        )

    def run_check(self, check, success_marker):
        with tempfile.TemporaryDirectory(prefix="ipk-ewdg-", dir="/tmp") as directory:
            scratch = Path(directory)
            checks = scratch / "YuntuEWDGTests.cs"
            checks.symlink_to(PROJECT / "tests" / checks.name)
            script = scratch / "test.resc"
            script.write_text(platform_script(scratch) + f"""
include @{checks}
machine {check}
quit
""")
            run_renode_script(self, script, success_marker)
