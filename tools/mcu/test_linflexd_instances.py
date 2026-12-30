import tempfile
import unittest
from pathlib import Path

from .probe import PROJECT, platform_script
from .test_support import run_renode_script


class LinFlexDInstancesTest(unittest.TestCase):
    def test_platform_linflexd_instances(self):
        with tempfile.TemporaryDirectory(prefix="ipk-linflexd-instances-", dir="/tmp") as directory:
            scratch = Path(directory)
            checks = scratch / "YuntuLINFlexDTests.cs"
            checks.symlink_to(PROJECT / "tests" / checks.name)
            script = scratch / "linflexd-instances.resc"
            script.write_text(platform_script(scratch) + f"""
include @{checks}
cpu IsHalted true
machine CheckYuntuLINFlexDInstances
quit
""")
            run_renode_script(self, script, "IPK LINFlexD instance checks passed")
