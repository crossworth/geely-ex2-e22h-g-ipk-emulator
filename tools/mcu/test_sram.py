import tempfile
import unittest
from pathlib import Path

from .probe import PROJECT, platform_script
from .test_support import run_renode_script


class SramTest(unittest.TestCase):
    def test_guest_writes_invalidate_sram_code(self):
        with tempfile.TemporaryDirectory(prefix="ipk-sram-code-", dir="/tmp") as directory:
            scratch = Path(directory)
            checks = scratch / "YuntuSRAMTests.cs"
            checks.symlink_to(PROJECT / "tests" / checks.name)
            script = scratch / "sram.resc"
            script.write_text(platform_script(scratch) + f"""
include @{checks}
machine CheckYuntuSRAM
quit
""")
            run_renode_script(self, script, "SRAM code changes executed")
