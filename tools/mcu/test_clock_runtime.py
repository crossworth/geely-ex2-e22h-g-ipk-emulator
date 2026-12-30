from pathlib import Path
import tempfile
import unittest

from .test_support import include_checks, run_renode_script


class ClockRuntimeTest(unittest.TestCase):
    def test_empty_delayed_actions_preserve_sync_hook_and_order(self):
        with tempfile.TemporaryDirectory(prefix="ipk-sync-phase-", dir="/tmp") as directory:
            scratch = Path(directory)
            script = scratch / "test.resc"
            script.write_text(f"""{include_checks(scratch, "YuntuClockRuntimeTests.cs")}
mach create
machine CheckYuntuClockRuntime
quit
""")
            run_renode_script(self, script, "Clock runtime sync order verified", timeout=25)
