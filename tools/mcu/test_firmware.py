import argparse
from contextlib import redirect_stderr, redirect_stdout
from dataclasses import replace
from io import StringIO
import os
from pathlib import Path
from shutil import copyfile
from subprocess import CompletedProcess
import sys
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch

from .firmware import FirmwareImages, add_firmware_arguments, firmware_arguments
from .probe import find_renode, main as probe_main, nvr_profile, reset_script
from .test_support import renode_for_tests


class FirmwareArgumentsTest(unittest.TestCase):
    def setUp(self):
        directory = TemporaryDirectory(prefix="ipk-firmware-arguments-")
        self.addCleanup(directory.cleanup)
        self.directory = Path(directory.name)
        self.pflash = self.image("original program.bin")
        self.dflash = self.image("original data.bin")
        self.parser = argparse.ArgumentParser()
        add_firmware_arguments(self.parser)

    def image(self, name):
        path = self.directory / name
        path.touch()
        return path

    def parse(self, *arguments, required=True):
        args = self.parser.parse_args(list(map(str, arguments)))
        return firmware_arguments(self.parser, args, required=required)

    def test_explicit_files_and_nvr_base(self):
        hcu = self.image("controller nvr.bin")
        nvr = self.image("calibration sample.bin")
        nvr.write_bytes(bytes(8))
        uid = self.directory / "CIM identity.bin"
        uid.write_bytes(bytes(range(16)))
        self.assertEqual(
            self.parse("--pflash", self.pflash, "--dflash", self.dflash, "--hcu-nvr", hcu,
                       "--nvr-image", nvr, "--nvr-base", "0x100103f8", "--mcu-uid", uid),
            FirmwareImages(self.pflash, self.dflash, hcu, nvr, 0x100103f8, uid=uid),
        )

    def test_explicit_directory_shorthand(self):
        pflash = self.image("ipk_pflash.bin")
        dflash = self.image("ipk_dflash.bin")
        self.assertEqual(self.parse("--mcu-dump", self.directory), FirmwareImages(pflash, dflash))
        hcu = self.image("ipk_hcu_nvr.bin")
        self.assertEqual(self.parse("--mcu-dump", self.directory), FirmwareImages(pflash, dflash, hcu))

    def test_no_mcu_inputs_for_soc_only_mode(self):
        self.assertIsNone(self.parse(required=False))

    def test_nvr_profile_cannot_reuse_another_original_image(self):
        saved_nvr = self.image("mcu-nvr-10010000.bin")
        saved_nvr.write_bytes(bytes(1024))
        hcu_nvr = self.directory / "original controller calibration.bin"
        hcu_nvr.symlink_to(saved_nvr)
        firmware = self.parse("--pflash", self.pflash, "--dflash", self.dflash, "--hcu-nvr", hcu_nvr)

        with self.assertRaisesRegex(ValueError, "separate file from the backup"):
            nvr_profile(firmware, self.directory)

    def test_program_profile_cannot_reuse_the_original_nvr_image(self):
        for image, size in ((self.pflash, 1 << 20), (self.dflash, 1 << 18)):
            with image.open("r+b") as contents:
                contents.truncate(size)
        nvr = self.directory / "mcu-pflash.bin"
        with nvr.open("wb") as contents:
            contents.truncate(1 << 20)
        firmware = self.parse("--pflash", self.pflash, "--dflash", self.dflash,
                              "--nvr-image", nvr, "--nvr-base", "0x10010000")
        scratch = self.directory / "scratch"
        scratch.mkdir()

        with self.assertRaisesRegex(ValueError, "persistent PFlash must be a separate file"):
            reset_script(scratch, firmware, "A", pflash_state=nvr)

    def test_rejects_missing_conflicting_and_incomplete_inputs(self):
        primary = ("--pflash", self.pflash, "--dflash", self.dflash)
        phrase = self.image("NVR phrase.bin")
        phrase.write_bytes(bytes(8))
        incomplete_phrase = self.image("incomplete NVR phrase.bin")
        incomplete_phrase.write_bytes(bytes(7))
        for arguments, message in [
            ((), "MCU firmware requires"),
            (("--mcu-dump", self.directory, *primary), "cannot be combined"),
            ((*primary, "--nvr-image", self.pflash), "must be provided together"),
            ((*primary, "--nvr-image", self.pflash, "--nvr-base", "0x100000000"), "32-bit unsigned address"),
            ((*primary, "--nvr-image", self.pflash, "--nvr-base", "0x10010000"), "aligned 8-byte phrases"),
            ((*primary, "--nvr-image", incomplete_phrase, "--nvr-base", "0x100103f8"), "aligned 8-byte phrases"),
            ((*primary, "--nvr-image", phrase, "--nvr-base", "0x100103f9"), "aligned 8-byte phrases"),
            ((*primary, "--nvr-image", phrase, "--nvr-base", "0x11040400"), "aligned 8-byte phrases"),
            ((*primary, "--mcu-uid", self.pflash), "exactly 16 bytes"),
            ((*primary, "--mcu-uid", self.directory / "absent"), "Missing MCU firmware file"),
            (("--pflash", self.directory / "absent", "--dflash", self.dflash), "Missing MCU firmware file"),
        ]:
            with self.subTest(arguments=arguments):
                error = StringIO()
                with redirect_stderr(error), self.assertRaises(SystemExit) as raised:
                    self.parse(*arguments)
                self.assertEqual(raised.exception.code, 2)
                self.assertIn(message, error.getvalue())


class MCUProfileIdentityTest(unittest.TestCase):
    def setUp(self):
        directory = TemporaryDirectory(prefix="ipk-mcu-profile-")
        self.addCleanup(directory.cleanup)
        self.directory = Path(directory.name)
        self.profile = self.directory / "saved state"
        self.profile.mkdir()
        self.program_state = self.profile / "pflash.bin"
        self.data_state = self.profile / "dflash.bin"
        self.firmware = FirmwareImages(
            self.image("source program.bin", 1 << 20, 0xa1),
            self.image("source data.bin", 1 << 18, 0xb1),
        )

    def image(self, name, size, first_byte):
        path = self.directory / name
        with path.open("wb") as stream:
            stream.write(bytes([first_byte]))
            stream.truncate(size)
        return path

    def reopen(self, firmware, bank=None):
        with TemporaryDirectory(dir=self.directory) as directory:
            scratch = Path(directory)
            reset_script(scratch, firmware, bank, pflash_state=self.program_state,
                         dflash_state=self.data_state)
            self.assertTrue((scratch / "pflash.bin").samefile(self.program_state))
            self.assertTrue((scratch / "dflash.bin").samefile(self.data_state))

    def test_reopens_with_renamed_sources_after_profile_writes(self):
        self.reopen(self.firmware)
        program = self.firmware.pflash.rename(self.directory / "moved program.bin")
        data = self.firmware.dflash.rename(self.directory / "moved data.bin")
        with self.program_state.open("r+b") as stream:
            stream.write(b"changed by the virtual MCU")

        self.reopen(FirmwareImages(program, data))

        self.assertTrue(self.program_state.read_bytes().startswith(b"changed by the virtual MCU"))
        self.assertEqual(program.read_bytes()[0], 0xa1)

    def test_rejects_alternate_program_or_data_source_with_same_size(self):
        self.reopen(self.firmware)
        alternate_program = self.image("alternate program.bin", 1 << 20, 0xa2)
        alternate_data = self.image("alternate data.bin", 1 << 18, 0xb2)
        for firmware in (replace(self.firmware, pflash=alternate_program),
                         replace(self.firmware, dflash=alternate_data)):
            with self.subTest(firmware=firmware), self.assertRaises(ValueError):
                self.reopen(firmware)
        self.assertEqual(self.program_state.read_bytes()[0], 0xa1)
        self.assertEqual(self.data_state.read_bytes()[0], 0xb1)

    def test_existing_legacy_profile_keeps_unknown_source_identity(self):
        self.program_state.write_bytes(b"\x12" * (1 << 20))
        self.data_state.write_bytes(b"\x34" * (1 << 18))
        (self.profile / "mcu-boot-bank").write_bytes(b"B")
        self.reopen(self.firmware)
        other_source = self.image("other program.bin", 1 << 20, 0xa3)
        self.reopen(replace(self.firmware, pflash=other_source))

        self.assertEqual(self.program_state.read_bytes()[0], 0x12)
        self.assertEqual(self.data_state.read_bytes()[0], 0x34)
        self.assertEqual((self.profile / "mcu-boot-bank").read_bytes(), b"B")

    def test_bound_profile_requires_program_flash_before_saved_bank(self):
        self.reopen(self.firmware, bank="B")
        self.program_state.unlink()
        self.data_state.unlink()
        with self.assertRaisesRegex(ValueError, "pflash.bin"):
            self.reopen(self.firmware)
        self.assertFalse(self.program_state.exists())
        self.assertFalse(self.data_state.exists())
        self.assertEqual((self.profile / "mcu-boot-bank").read_bytes(), b"B")

    def test_bound_profile_requires_saved_bank_before_data_flash_even_with_override(self):
        self.reopen(self.firmware, bank="B")
        marker = self.profile / "mcu-boot-bank"
        marker.unlink()
        with self.assertRaisesRegex(ValueError, "mcu-boot-bank"):
            self.reopen(self.firmware, bank="A")
        self.assertFalse(marker.exists())

    def test_bound_profile_requires_data_flash_before_saved_nvr(self):
        firmware = replace(self.firmware, nvr_image=self.image("source NVR.bin", 8, 0xa5), nvr_base=0x10010000)
        self.reopen(firmware)
        self.data_state.unlink()
        with self.assertRaisesRegex(ValueError, "dflash.bin"):
            self.reopen(self.firmware)
        self.assertFalse(self.data_state.exists())

    def test_partial_profile_initialization_still_rejects_another_source(self):
        def interrupt_dflash_copy(source, destination):
            if destination.name == self.data_state.name:
                raise OSError("interrupted DFlash copy")
            return copyfile(source, destination)

        with patch("tools.mcu.probe.shutil.copyfile", side_effect=interrupt_dflash_copy):
            with self.assertRaisesRegex(OSError, "interrupted DFlash copy"):
                self.reopen(self.firmware)
        self.assertTrue(self.program_state.is_file())
        self.assertFalse(self.data_state.exists())

        other_source = self.image("other data.bin", 1 << 18, 0xb3)
        with self.assertRaisesRegex(ValueError, "different firmware inputs: DFlash"):
            self.reopen(replace(self.firmware, dflash=other_source))

        self.reopen(self.firmware)
        self.assertEqual(self.data_state.read_bytes()[0], 0xb1)

    def test_rejects_conflicting_explicit_optional_sources(self):
        firmware = replace(
            self.firmware,
            hcu_nvr=self.image("source HCU.bin", 1024, 0xa4),
            nvr_image=self.image("source NVR.bin", 8, 0xa5),
            nvr_base=0x10010000,
            uid=self.image("source uid.bin", 16, 0xa6),
        )
        self.reopen(firmware)
        for alternate in (
            replace(firmware, hcu_nvr=self.image("alternate HCU.bin", 1024, 0xb4)),
            replace(firmware, nvr_image=self.image("alternate NVR.bin", 8, 0xb5)),
            replace(firmware, nvr_base=0x10010008),
            replace(firmware, uid=self.image("alternate uid.bin", 16, 0xb6)),
        ):
            with self.subTest(firmware=alternate), self.assertRaises(ValueError):
                self.reopen(alternate)

        self.reopen(replace(firmware, nvr_image=None, nvr_base=None))

    def test_bound_profile_rejects_unrecorded_nvr(self):
        self.reopen(self.firmware)
        (self.profile / "mcu-nvr-10010000.bin").write_bytes(bytes(8))

        with self.assertRaisesRegex(ValueError, "NVR image without a recorded source"):
            self.reopen(self.firmware)


class RenodeSelectionTest(unittest.TestCase):
    def test_executable_precedence(self):
        with TemporaryDirectory() as directory:
            default, configured, explicit = (Path(directory) / name for name in ("renode", "Renode app", "Test build"))
            for binary in (default, configured, explicit):
                binary.symlink_to(sys.executable)
            with patch.dict(os.environ, PATH=directory, RENODE="", IPK_TEST_RENODE=""):
                self.assertEqual(find_renode(), str(default))
                os.environ["RENODE"] = str(configured)
                os.environ["IPK_TEST_RENODE"] = str(explicit)
                self.assertEqual(find_renode(), str(configured))
                self.assertEqual(renode_for_tests(), str(explicit))
                self.assertEqual(find_renode(default), str(default))
                explicit.unlink()
                with self.assertRaises(FileNotFoundError):
                    renode_for_tests()
                with self.assertRaises(FileNotFoundError):
                    find_renode(explicit)


class IsolatedMCUProbeTest(unittest.TestCase):
    def setUp(self):
        directory = TemporaryDirectory(prefix="ipk-mcu-probe-test-")
        self.addCleanup(directory.cleanup)
        pflash = Path(directory.name) / "original program.bin"
        dflash = Path(directory.name) / "original data.bin"
        for path, size in ((pflash, 1 << 20), (dflash, 1 << 18)):
            with path.open("wb") as image:
                image.truncate(size)
        self.arguments = ["probe.py", "--renode", sys.executable, "--pflash", str(pflash), "--dflash", str(dflash)]

    def run_probe(self, monitor_output, *arguments):
        registers = ("IPK_BOOT Bank A reset PC=0x1234 SP=0x20004000\n"
                     "IPK_BOOT After 10 ms of simulated time, PC=0x1234 SP=0x20004000\n")
        result = CompletedProcess([], 0, stdout=registers + monitor_output + "IPK completed BootProbe\n")
        stdout, stderr = StringIO(), StringIO()
        with (patch("sys.argv", [*self.arguments, *arguments]), patch("tools.mcu.probe.subprocess.run", return_value=result),
              redirect_stdout(stdout), redirect_stderr(stderr)):
            try:
                probe_main()
            except SystemExit as error:
                return error.code, stdout.getvalue(), stderr.getvalue()
        return 0, stdout.getvalue(), stderr.getvalue()

    def test_boot_probe_requires_a_scheduler_event_only_when_requested(self):
        marker = "IPK_BOOT Original FreeRTOS scheduler reached"
        echo = f'echo "{marker}"\n'

        code, output, _ = self.run_probe(echo)
        self.assertEqual(code, 0)
        self.assertIn("After 10 ms of simulated time", output)
        self.assertNotIn("Original FreeRTOS scheduler reached", output)

        code, _, error = self.run_probe(echo, "--require-scheduler")
        self.assertEqual(code, 1)
        self.assertIn("Original FreeRTOS scheduler was not reached", error)

        code, output, _ = self.run_probe(echo + marker + "\n", "--require-scheduler")
        self.assertEqual(code, 0)
        self.assertIn("Original FreeRTOS scheduler reached", output)

    def test_monitor_errors_still_fail_even_with_a_scheduler_event(self):
        code, _, error = self.run_probe(
            "IPK_BOOT Original FreeRTOS scheduler reached\nThere was an error executing command\n", "--require-scheduler",
        )
        self.assertEqual(code, 1)
        self.assertIn("Renode did not complete the boot probe", error)

    def test_boot_probe_requires_the_requested_benchmark(self):
        code, _, error = self.run_probe("", "--benchmark")
        self.assertEqual(code, 1)
        self.assertIn("Renode did not report the run time", error)
