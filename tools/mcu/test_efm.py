import tempfile
import unittest
from pathlib import Path

from .firmware import FirmwareImages
from .probe import BANK_BYTES, PROJECT, nvr_profile, platform_script, reset_script
from .test_support import include_checks, run_renode_script, test_firmware

BANK_PROBE_OFFSET = 0x7d000


class EfmTest(unittest.TestCase):
    def test_original_efm_startup_precedes_ipc16_enable(self):
        for bank in ("A", "B"):
            with self.subTest(bank=bank):
                self.run_flash_check(
                    f"CheckYuntuOriginalFlashStartup {str(bank == 'B').lower()}",
                    "Original startup configures EFM before enabling IPC16 and reaches FreeRTOS",
                    bank=bank, quiet=True,
                )

    def test_operation_clock(self):
        self.run_flash_check("CheckYuntuEFMOperationClock", "EFM command clock and remaining ticks verified",
                             load_firmware=False)

    def test_guest_prescaler_and_power_loss_reset(self):
        for source, low_voltage in (("POR", "false"), ("LVD", "true")):
            with self.subTest(source=source):
                self.run_flash_check(
                    f"CheckYuntuEFMGuestPrescalerAndReset {low_voltage}",
                    "EFM retimes a pending program and discards it on power loss", load_firmware=False,
                )

    def test_deep_sleep_flash_power_and_wake(self):
        self.run_flash_check("CheckYuntuEFMDeepSleep", "EFM DeepSleep power and flash wake verified",
                             load_firmware=False)

    def test_pending_boot_swap_activates_on_powerdown_wake_only(self):
        self.run_flash_check("CheckYuntuEFMBootSwapLowPowerWake",
                             "EFM pending swap survives DeepSleep and activates on PowerDown wake reset",
                             load_firmware=False)

    def test_ecc_interrupt(self):
        self.run_flash_check("CheckYuntuEFMECC", "EFM ECC status and IRQ21 verified", load_firmware=False)

    def test_command_sequence(self):
        self.run_flash_check("CheckYuntuEFMCommandSequence", "EFM adjacent command writes verified",
                             load_firmware=False)

    def test_protected_command(self):
        self.run_flash_check("CheckYuntuEFMProtection", "EFM protection at command launch verified",
                             load_firmware=False)

    def test_customer_nvr_seeds_flash_protection(self):
        self.run_flash_check("CheckYuntuEFMNVRProtection", "EFM CUS_NVR protection verified", load_firmware=False)

    def test_dflash_program_requires_an_erased_phrase(self):
        self.run_flash_check("CheckYuntuDFlashProgramming", "EFM DFlash erased phrase verified",
                             load_firmware=False)

    def test_dflash_guest_programming_deadline(self):
        self.run_flash_check("CheckYuntuDFlashGuestDeadline", "EFM guest programming deadline verified",
                             load_firmware=False)

    def test_pflash_guest_programming_deadline(self):
        self.run_flash_check("CheckYuntuPFlashGuestDeadline", "EFM guest programming deadline verified",
                             load_firmware=False)

    def test_guest_command_launch_timestamp(self):
        self.run_flash_check("CheckYuntuEFMGuestLaunchTimestamp",
                             "EFM PFlash and DFlash deadlines follow the guest CMD store", load_firmware=False)

    def test_guest_done_acknowledgement_timestamp(self):
        self.run_flash_check("CheckYuntuEFMGuestDoneAcknowledgement",
                             "EFM DONE acknowledgement follows the guest STS store", load_firmware=False)

    def test_busy_flash_command_keeps_its_backing(self):
        self.run_flash_check("CheckYuntuFlashReload", "EFM busy profile reload verified", load_firmware=False)

    def test_read_nvr_calibration_phrases(self):
        self.run_nvr_check("CheckYuntuEFMNVR", "IPK EFM NVR read checks passed")

    def test_otp_programming(self):
        self.run_nvr_check("CheckYuntuEFMOTP", "IPK EFM OTP programming checks passed")

    def test_direct_otp_access_fault(self):
        self.run_nvr_check("CheckYuntuEFMOTPAccess", "IPK EFM direct OTP access raises HardFault", with_image=False)

    def test_customer_nvr_profile_program_and_erase(self):
        with tempfile.TemporaryDirectory(prefix="ipk-cus-nvr-profile-", dir="/tmp") as directory:
            source = Path(directory)
            pflash, dflash, nvr = (source / name for name in ("pflash.bin", "dflash.bin", "customer.bin"))
            pflash.write_bytes(b"\xff" * (2 * BANK_BYTES))
            dflash.write_bytes(b"\xff" * 0x40000)
            erased = b"\xff" * 0x400
            nvr.write_bytes(erased)
            base = 0x10030000
            profile = source / "profile"
            profile.mkdir()
            saved_nvr = profile / f"mcu-nvr-{base:08x}.bin"
            marker = "IPK EFM customer NVR profile checks passed"
            self.run_nvr_check("CheckYuntuEFMCustomerNVR false", marker, with_image=False,
                               firmware=FirmwareImages(pflash, dflash, nvr_image=nvr, nvr_base=base), profile=profile)
            phrase = bytes.fromhex("feffffff5a5a5a5a")
            self.assertEqual(saved_nvr.read_bytes(), erased[:8] + phrase + erased[16:])
            self.run_nvr_check("CheckYuntuEFMCustomerNVR true", marker, with_image=False,
                               firmware=FirmwareImages(pflash, dflash), profile=profile)
            self.assertEqual(saved_nvr.read_bytes(), erased)
            self.assertEqual(nvr.read_bytes(), erased)

    def test_otp_profile_reopens_only_completed_programs(self):
        with tempfile.TemporaryDirectory(prefix="ipk-otp-profile-", dir="/tmp") as directory:
            source = Path(directory)
            pflash, dflash, nvr = (source / name for name in ("pflash.bin", "dflash.bin", "otp.bin"))
            pflash.write_bytes(b"\xff" * (2 * BANK_BYTES))
            dflash.write_bytes(b"\xff" * 0x40000)
            erased = b"\xff" * 16
            nvr.write_bytes(erased)
            base = 0x100103f0
            profile = source / "profile"
            profile.mkdir()
            saved_nvr = profile / f"mcu-nvr-{base:08x}.bin"
            first = bytes.fromhex("54761032dcfe98ba")
            second = first[4:] + first[:4]

            self.run_nvr_check(f"CheckYuntuEFMOTPProfile {base:#x} false", "IPK EFM OTP profile checks passed",
                               with_image=False, firmware=FirmwareImages(pflash, dflash, nvr_image=nvr, nvr_base=base),
                               profile=profile)
            self.assertTrue(saved_nvr.is_file(), "OTP profile was not created")
            self.assertEqual(saved_nvr.read_bytes(), first + erased[8:])
            self.assertEqual(nvr.read_bytes(), erased)

            self.run_nvr_check(f"CheckYuntuEFMOTPProfile {base:#x} true", "IPK EFM OTP profile checks passed",
                               with_image=False, firmware=FirmwareImages(pflash, dflash), profile=profile)
            self.assertEqual(saved_nvr.read_bytes(), first + second)
            self.assertEqual(nvr.read_bytes(), erased)
            with self.assertRaisesRegex(ValueError, "base address differs"):
                nvr_profile(FirmwareImages(pflash, dflash, nvr_image=nvr, nvr_base=base + 8), profile)
            with self.assertRaisesRegex(ValueError, "separate file from the backup"):
                nvr_profile(FirmwareImages(pflash, dflash, nvr_image=saved_nvr, nvr_base=base), profile)

    def run_nvr_check(self, check, marker, *, with_image=True, firmware=None, profile=None):
        with tempfile.TemporaryDirectory(prefix="ipk-efm-nvr-", dir="/tmp") as directory:
            scratch = Path(directory)
            checks = scratch / "YuntuEFMNVRTests.cs"
            checks.symlink_to(PROJECT / "tests" / checks.name)
            arguments = f' "{scratch / "nvr.bin"}"' if with_image else ""
            commands = f'''include @{checks}
cpu IsHalted true
machine {check}{arguments}
quit
'''
            self.run_renode(scratch, "A", commands, marker,
                            pflash_state=profile / "pflash.bin" if profile else None,
                            dflash_state=profile / "dflash.bin" if profile else None,
                            load_firmware=firmware is not None, firmware=firmware)

    def test_pflash_instruction_collision(self):
        self.run_flash_check("CheckYuntuPFlashInstructionCollision", "Instruction BusFault and bank recovery verified",
                             load_firmware=False)

    def test_dflash_instruction_collision_and_reprogramming(self):
        self.run_flash_check("CheckYuntuDFlashInstructionCollision", "Instruction BusFault and bank recovery verified",
                             "Rewritten DFlash instructions executed", load_firmware=False)

    def test_dflash_data_collision_cpu_and_dma(self):
        self.run_flash_check("CheckYuntuDFlashDataCollision", "Data BusFault, DMA source error and independent bank verified",
                             load_firmware=False)

    def test_pflash_data_collision_cpu_and_dma(self):
        self.run_flash_check("CheckYuntuPFlashDataCollision", "Data BusFault, DMA source error and independent bank verified",
                             load_firmware=False)

    def test_dflash_launch_blocks_the_following_instruction(self):
        self.run_flash_check("CheckYuntuDFlashLaunchCollision", "Launch completed before the following fetch fault",
                             load_firmware=False)

    def test_pflash_launch_blocks_the_following_instruction(self):
        self.run_flash_check("CheckYuntuPFlashLaunchCollision", "Launch completed before the following fetch fault",
                             load_firmware=False)

    def test_program_flash_command_and_execution(self):
        self.run_flash_check("CheckYuntuPFlashProgramming", "EFM PFlash command and execution checks passed",
                             load_firmware=False)

    def test_boot_swap_guest_reset_and_flash_persist_across_sessions(self):
        firmware = test_firmware()
        backup = firmware.pflash
        original = backup.read_bytes()
        original_dflash = firmware.dflash.read_bytes()
        offset = BANK_PROBE_OFFSET
        upper = BANK_BYTES + offset
        program_a, program_b = 0x01234567, 0x89abcdef
        marker = "EFM bank switch on guest reset and DFlash persistence verified"
        with tempfile.TemporaryDirectory(prefix="ipk-efm-profile-", dir="/tmp") as directory:
            profile = Path(directory)
            pflash = profile / "pflash.bin"
            dflash = profile / "dflash.bin"
            boot = profile / "mcu-boot-bank"
            self.run_flash_check("CheckYuntuPFlashBankSwap false", marker, pflash_state=pflash, dflash_state=dflash)
            self.assertEqual(boot.read_bytes(), b"B")
            expected = bytearray(original)
            expected[upper:upper + 4] = program_b.to_bytes(4, "little")
            self.assertTrue(pflash.read_bytes() == expected, "Bank B was not stored in backup order")
            expected_dflash = bytearray(original_dflash)
            expected_dflash[0x3ff00:0x3ff04] = (0x13250311).to_bytes(4, "little")
            expected_dflash[0x3f400:0x3f404] = (0x792451ae).to_bytes(4, "little")
            # The original firmware may append its journal in the first 64 KiB.
            self.assertTrue(dflash.read_bytes()[0x10000:] == expected_dflash[0x10000:],
                            "The DFlash profile did not preserve both words after switching to bank B")
            self.run_flash_check("CheckYuntuPFlashBankSwap true", marker, bank=None, pflash_state=pflash, dflash_state=dflash)
            self.assertEqual(boot.read_bytes(), b"A")
            expected[offset:offset + 4] = program_a.to_bytes(4, "little")
            self.assertTrue(pflash.read_bytes() == expected, "Bank A was not stored in backup order")
            expected_dflash[0x3f400:0x3f404] = original_dflash[0x3f400:0x3f404]
            self.assertTrue(dflash.read_bytes()[0x10000:] == expected_dflash[0x10000:],
                            "The DFlash profile did not retain the programmed word in place")
        self.assertTrue(backup.read_bytes() == original, "PFlash backup changed")
        self.assertTrue(firmware.dflash.read_bytes() == original_dflash, "DFlash backup changed")

    def test_interrupted_program_and_bank_swap_can_resume_from_profile(self):
        for active, alternate in (("A", "B"), ("B", "A")):
            with self.subTest(active=active, alternate=alternate):
                self.check_interrupted_program_and_bank_swap(active, alternate)

    def test_boot_nvr_erase_selects_bank_a_on_reset(self):
        firmware = test_firmware()
        original_pflash, original_dflash = firmware.pflash.read_bytes(), firmware.dflash.read_bytes()
        with tempfile.TemporaryDirectory(prefix="ipk-efm-boot-nvr-", dir="/tmp") as directory:
            profile = Path(directory)
            pflash, dflash = profile / "pflash.bin", profile / "dflash.bin"
            self.run_flash_check("CheckYuntuBootNVRErase",
                                 "EFM Boot NVR erase selected the original bank A scheduler",
                                 bank="B", pflash_state=pflash, dflash_state=dflash)
            self.assertEqual((profile / "mcu-boot-bank").read_bytes(), b"A")
            self.assertTrue(pflash.read_bytes() == original_pflash, "Boot NVR erase changed PFlash")
            self.assertTrue(dflash.read_bytes() == original_dflash, "Boot NVR erase changed DFlash")

    def check_interrupted_program_and_bank_swap(self, active, alternate):
        firmware = test_firmware()
        original = firmware.pflash.read_bytes()
        original_dflash = firmware.dflash.read_bytes()
        target = BANK_PROBE_OFFSET + (BANK_BYTES if alternate == "B" else 0)
        active_b = str(active == "B").lower()
        alternate_b = str(alternate == "B").lower()
        expected = bytearray(original)
        with tempfile.TemporaryDirectory(prefix="ipk-efm-recovery-", dir="/tmp") as directory:
            profile = Path(directory)
            boot = profile / "mcu-boot-bank"
            pflash = profile / "pflash.bin"
            dflash = profile / "dflash.bin"

            self.run_flash_check(f"CheckYuntuInterruptedPFlashProgram {active_b}",
                                 "Inactive PFlash program still busy at shutdown",
                                 bank=active, pflash_state=pflash, dflash_state=dflash)
            expected[target:target + 4] = (0x71a603d5).to_bytes(4, "little")
            self.assertEqual(boot.read_text(), active)
            self.assertTrue(pflash.read_bytes() == expected, "The unfinished phrase changed the profile")

            self.run_flash_check(f"CheckYuntuInterruptedBootSwap {active_b}",
                                 "Boot swap still busy at shutdown",
                                 bank=None, pflash_state=pflash, dflash_state=dflash)
            second = target + 8
            expected[second:second + 4] = (0x26cb4e89).to_bytes(4, "little")
            self.assertEqual(boot.read_text(), active)
            self.assertTrue(pflash.read_bytes() == expected, "The retried phrase did not persist in place")

            self.run_flash_check(f"CheckYuntuRecoveredBootSwap {active_b}",
                                 "Retried boot swap reached the original alternate bank scheduler",
                                 bank=None, pflash_state=pflash, dflash_state=dflash)
            self.assertEqual(boot.read_text(), alternate)
            self.assertTrue(pflash.read_bytes() == expected, "The retried boot swap changed PFlash")
            self.run_flash_check(f"CheckYuntuRecoveredProfile {alternate_b}",
                                 "Reopened profile booted the original alternate bank",
                                 bank=None, pflash_state=pflash, dflash_state=dflash)
            self.assertEqual(boot.read_text(), alternate)
            self.assertTrue(pflash.read_bytes() == expected, "Booting the recovered profile changed PFlash")
        self.assertTrue(firmware.pflash.read_bytes() == original, "PFlash backup changed")
        self.assertTrue(firmware.dflash.read_bytes() == original_dflash, "DFlash backup changed")

    def run_flash_check(self, check, *markers, bank="A", pflash_state=None, dflash_state=None, load_firmware=True,
                        quiet=False, timeout=45):
        with tempfile.TemporaryDirectory(prefix="ipk-efm-", dir="/tmp") as directory:
            scratch = Path(directory)
            logging = "logLevel 3\n" if quiet else ""
            commands = f'''{include_checks(scratch, "YuntuEFMFlashTests.cs")}
{logging}cpu IsHalted true
machine {check}
quit
'''
            self.run_renode(scratch, bank, commands, *markers, pflash_state=pflash_state, dflash_state=dflash_state,
                            load_firmware=load_firmware, timeout=timeout)

    def run_renode(self, scratch, bank, commands, *markers, pflash_state=None, dflash_state=None, load_firmware=True,
                   firmware=None, timeout=45):
        script = scratch / "test.resc"
        setup = (reset_script(scratch, firmware or test_firmware(), bank, pflash_state=pflash_state, dflash_state=dflash_state)
                 if load_firmware else platform_script(scratch))
        script.write_text(setup + commands)
        run_renode_script(self, script, *markers, timeout=timeout)
