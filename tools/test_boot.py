from fcntl import LOCK_EX, LOCK_NB, flock
from pathlib import Path
import subprocess
import sys
from tempfile import TemporaryDirectory
import unittest

from ark1668e.boot import PROJECT, emmc_session
from pair import readonly_profile


class BootProfileTest(unittest.TestCase):
    def setUp(self):
        directory = TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.dump = Path(directory.name)
        self.profile = self.dump / "new profile"
        (self.dump / "UserData.BIN").touch()
        partitions = self.dump / "UserBin/partitions"
        partitions.mkdir(parents=True)
        (partitions / "bootloaderenv.bin").touch()

    def test_missing_qemu_leaves_profile_unclaimed(self):
        result = subprocess.run(
            [sys.executable, PROJECT / "ark1668e/boot.py", "--boot-chain", "--dump", self.dump,
             "--qemu", self.dump / "missing QEMU", "--state", self.profile],
            capture_output=True, text=True, timeout=5,
        )
        self.assertEqual(result.returncode, 2, result.stderr)
        self.assertIn("missing QEMU", result.stderr)
        self.assertFalse(self.profile.exists())

    def test_direct_boot_checks_the_selected_kernel_before_creating_a_profile(self):
        for slot, kernel in (("1601", "kernel.bin"), ("2101", "kernel_b.bin")):
            with self.subTest(slot=slot), self.assertRaisesRegex(ValueError, kernel):
                with emmc_session(self.profile, self.dump, slot):
                    self.fail("Opened a profile without the requested kernel")
            self.assertFalse(self.profile.exists())

    def test_read_only_profile_isolates_flash_and_locks_the_backing_disk(self):
        self.profile.mkdir()
        lock = self.profile / ".lock"
        lock.touch()
        (self.profile / "profile.json").write_text("{}")
        disk = self.profile / "emmc.qcow2"
        subprocess.run(["qemu-img", "create", "-q", "-f", "qcow2", disk, "1M"], check=True)
        for name in ("pflash.bin", "dflash.bin", "mcu-boot-bank", "mcu-nvr-00000000.bin"):
            (self.profile / name).write_bytes(b"A")
        original = {p.name: p.read_bytes() for p in self.profile.iterdir()}
        with readonly_profile(self.profile) as state, lock.open("ab") as writer:
            with self.assertRaises(BlockingIOError):
                flock(writer, LOCK_EX | LOCK_NB)
            for name in original.keys() - {".lock", disk.name}:
                self.assertEqual((state / name).read_bytes(), original[name])
                (state / name).write_bytes(b"B")
            subprocess.run(["qemu-io", "-f", "qcow2", "-c", "write -q 0 512", state / disk.name], check=True)
        self.assertFalse(state.exists())
        self.assertEqual(original, {p.name: p.read_bytes() for p in self.profile.iterdir()})
