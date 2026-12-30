import os
import subprocess
import tempfile
import unittest
from pathlib import Path

from .firmware import FirmwareImages
from .probe import PROJECT, find_renode, reset_script, write_renode_config


def renode_for_tests():
    return find_renode(os.environ.get("IPK_TEST_RENODE") or None)


def run_renode_script(test, script, *markers, timeout=35, skip_reason=None):
    config = write_renode_config(script.parent)
    try:
        result = subprocess.run(
            [renode_for_tests(), "--plain", "--disable-gui", "--console", "--config", config, script],
            stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, timeout=timeout,
        )
    except subprocess.TimeoutExpired as error:
        test.fail(f"Renode exceeded {timeout} seconds:\n{(error.stdout or b'').decode(errors='replace')}")
    output = result.stdout
    if skip_reason and skip_reason in output.splitlines():
        test.skipTest(skip_reason)
    test.assertEqual(result.returncode, 0, output)
    test.assertNotIn("There was an error executing", output, output)
    offset = 0
    for marker in markers:
        location = output.find(marker, offset)
        test.assertGreaterEqual(location, 0, f"Missing Renode output: {marker}\n{output}")
        offset = location + len(marker)


def test_firmware():
    pflash = os.environ.get("IPK_TEST_PFLASH")
    dflash = os.environ.get("IPK_TEST_DFLASH")
    if not pflash and not dflash:
        raise unittest.SkipTest("Set IPK_TEST_PFLASH and IPK_TEST_DFLASH for tests requiring original firmware")
    if not pflash or not dflash:
        raise ValueError("IPK_TEST_PFLASH and IPK_TEST_DFLASH must be supplied together")
    return FirmwareImages(Path(pflash), Path(dflash))


def include_checks(scratch, source):
    sources = [source]
    if source in ("YuntuRCUTests.cs", "YuntuWKUFirmwareTests.cs"):
        sources.insert(0, "YuntuFirmwareCheck.cs")
    if source == "YuntuEFMFlashTests.cs":
        sources.insert(0, "YuntuFlashProfile.cs")
    if source == "YuntuCANLightingTests.cs":
        sources.insert(0, "YuntuUCOMPeer.cs")
        sources.insert(0, "YuntuUCOMWire.cs")
        sources.insert(0, "YuntuCANPeer.cs")
        sources.insert(0, "YuntuCANPinTrace.cs")
        sources.insert(0, "YuntuCANWire.cs")
    for name in sources:
        (scratch / name).symlink_to(PROJECT / "tests" / name)
    return "include " + " ".join(f"@{scratch / name}" for name in sources)


def run_firmware_check(test, bank, source, command, marker, *, timeout=45):
    firmware = test_firmware()
    with tempfile.TemporaryDirectory(prefix="ipk-firmware-", dir="/tmp") as directory:
        scratch = Path(directory)
        script = scratch / "test.resc"
        script.write_text(reset_script(scratch, firmware, bank) + f"""
{include_checks(scratch, source)}
logLevel 3
cpu IsHalted true
machine {command}
quit
""")
        run_renode_script(test, script, marker, timeout=timeout)
