import tempfile
import unittest
from pathlib import Path

from .probe import PROJECT, platform_script
from .test_support import run_renode_script


class DebugMonitorTest(unittest.TestCase):
    def test_software_pending_and_priority(self):
        self.run_check(repend_in_handler=False)

    def test_software_pending_while_monitor_is_active(self):
        self.run_check(repend_in_handler=True)

    def run_check(self, *, repend_in_handler):
        with tempfile.TemporaryDirectory(prefix="ipk-debug-monitor-", dir="/tmp") as directory:
            scratch = Path(directory)
            checks = scratch / "YuntuDebugMonitorTests.cs"
            checks.symlink_to(PROJECT / "tests" / checks.name)
            script = scratch / "debug-monitor.resc"
            script.write_text(platform_script(scratch) + f"""
include @{checks}
machine CheckYuntuDebugMonitor {str(repend_in_handler).lower()}
quit
""")
            run_renode_script(self, script, "ME05 DebugMonitor checks passed")
