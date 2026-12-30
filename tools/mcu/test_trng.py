import tempfile
import unittest
from pathlib import Path

from .probe import PROJECT, platform_script
from .test_support import run_renode_script


class TRNGTest(unittest.TestCase):
    def test_platform_trng(self):
        self.run_checks("CheckYuntuTRNG", "IPK TRNG checks passed")

    def test_guest_enable_bounds_frequency_window(self):
        self.run_checks("CheckYuntuTRNGGuestEnableTiming", "TRNG frequency IRQ follows the guest CTRL enable deadline")

    def run_checks(self, command, success):
        with tempfile.TemporaryDirectory(prefix="ipk-trng-", dir="/tmp") as directory:
            scratch = Path(directory)
            checks = scratch / "YuntuTRNGTests.cs"
            checks.symlink_to(PROJECT / "tests" / checks.name)
            script = scratch / "trng.resc"
            script.write_text(platform_script(scratch) + f"""
include @{checks}
cpu IsHalted true
machine {command}
quit
""")
            run_renode_script(self, script, success)
