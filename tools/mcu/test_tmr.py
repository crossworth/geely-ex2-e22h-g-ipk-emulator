import tempfile
import unittest
from pathlib import Path

from .probe import PROJECT, platform_script
from .test_support import run_renode_script


class TimerTest(unittest.TestCase):
    def test_compare_wrap_and_prescaler_phase(self):
        self.run_checks("CheckYuntuTMR", "TMR register checks passed", clocked=False)

    def test_guest_counter_reads_track_each_instruction(self):
        self.run_checks("CheckYuntuTMRGuestCounterReads", "TMR0 guest CNT reads reflect both in-block instruction times")

    def run_checks(self, check, success, *, clocked=True):
        with tempfile.TemporaryDirectory(prefix="ipk-tmr-", dir="/tmp") as directory:
            scratch = Path(directory)
            checks = scratch / "YuntuTMRTests.cs"
            checks.symlink_to(PROJECT / "tests" / checks.name)
            script = scratch / "test.resc"
            cpu_setup = "" if clocked else "cpu Clocked false\n"
            script.write_text(platform_script(scratch) + f"""
include @{checks}
{cpu_setup}machine {check}
quit
""")
            run_renode_script(self, script, success)
