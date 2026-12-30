#!/usr/bin/env python3
import argparse
from contextlib import ExitStack, contextmanager
from fcntl import LOCK_NB, LOCK_SH, flock
import os
from pathlib import Path
import shutil
import subprocess
import tempfile

from ark1668e.boot import RECOVERY_MEDIA, SLOTS, boot_command, emmc_session, make_overlay, parse_soc_arguments
from ark1668e.power import SocPower
from ark1668e.video import run_video, sdk_headers, video_frameworks
from tools.mcu.firmware import add_firmware_arguments, firmware_arguments
from tools.mcu.probe import OVERSPEED_WARNING, find_renode
from tools.mcu.session import bridge_to_vm, start_mcu, stop


@contextmanager
def readonly_profile(source):
    source = source.resolve()
    disk = source / "emmc.qcow2"
    if disk.is_symlink() or not disk.is_file() or not (source / "profile.json").is_file():
        raise ValueError(f"Expected a saved eMMC profile in {source}")
    with (source / ".lock").open("rb") as lock, tempfile.TemporaryDirectory(prefix="ipk-state-", dir="/tmp") as tmp:
        # QEMU reads the backing image throughout the session.
        try:
            flock(lock, LOCK_SH | LOCK_NB)
        except BlockingIOError as error:
            raise ValueError(f"The eMMC profile is already in use: {source}") from error
        state = Path(tmp)
        names = ("profile.json", "mcu-sources.json", "pflash.bin", "dflash.bin", "mcu-boot-bank")
        for path in source.iterdir():
            if path.name in names or path.match("mcu-nvr-*.bin"):
                if path.is_symlink() or not path.is_file():
                    raise ValueError(f"Expected a regular profile file: {path}")
                shutil.copyfile(path, state / path.name)
        make_overlay(disk, state / disk.name, [], backing_format="qcow2")
        yield state


def main():
    parser = argparse.ArgumentParser(description="Run the original IPK SoC and MCU firmware over a virtual UART.")
    parser.add_argument("--slot", choices=SLOTS, default="2101")
    parser.add_argument("--bank", choices=("A", "B"), help="override the MCU boot bank (new profiles start in A)")
    add_firmware_arguments(parser)
    parser.add_argument("--seconds", type=int, help="end the run after this many wall-clock seconds")
    parser.add_argument("--can", action="store_true", help="accept classic CAN0 and CAN1 frames over local Unix sockets")
    parser.add_argument("--uart1", action="store_true", help="expose the secondary SoC UART on a local Unix socket")
    parser.add_argument("--qmp", action="store_true", help="expose a local QEMU monitor socket")
    graphics = parser.add_mutually_exclusive_group()
    graphics.add_argument("--video", action="store_true", help="render through the host graphics bridge on macOS")
    graphics.add_argument("--mali", action="store_true", help="use the original Mali driver and the emulated GPU")
    parser.add_argument("--lcd", action="store_true", help="enable the LCD controller scanout")
    parser.add_argument("--brightness", type=int, choices=range(101), metavar="0-100",
                        help="override the MCU backlight level with a fixed LCD brightness percentage")
    parser.add_argument("--headless", action="store_true", help="keep LCD scanout active without a window")
    parser.add_argument("--mute", action="store_true", help="discard host audio output from the virtual sound hardware")
    parser.add_argument("--boot-chain", action="store_true", help="start from the original SPL and U-Boot")
    parser.add_argument("--soc-power", action="store_true",
                        help="cycle the virtual SoC with MCU PA11, RESET_b, and PowerDown wake")
    parser.add_argument("--audio-input", type=Path, metavar="PCM",
                        help="feed raw stereo S16_LE data to the original audio capture device")
    parser.add_argument("--audio-output", type=Path, metavar="WAV",
                        help="record stereo 48 kHz audio to a new WAV file without host playback")
    parser.add_argument("--usb-image", type=Path, metavar="RAW",
                        help="attach a raw USB disk image with disposable writes")
    parser.add_argument("--sd-image", type=Path, metavar="RAW",
                        help="attach a raw SD card image with disposable writes to the card")
    parser.add_argument("--recover-from", choices=RECOVERY_MEDIA,
                        help="select the original U-Boot recovery strap for the attached medium")
    parser.add_argument("--follow-reboot", action="store_true",
                        help="keep the VM and window running after a guest reboot")
    profile = parser.add_mutually_exclusive_group()
    profile.add_argument("--state", type=Path, metavar="DIR",
                         help="keep eMMC and MCU flash writes and boot bank in this profile")
    profile.add_argument("--read-only-state", type=Path, metavar="DIR",
                         help="boot an existing profile and discard changes on exit")
    parser.add_argument("--adas-scene", action="store_true",
                        help="enable ACC, lane and speed sign displays in a new virtual DFlash")
    parser.add_argument("--overspeed-warning", choices=OVERSPEED_WARNING,
                        help="enable the fixed 120 km/h warning in a new virtual DFlash")
    parser.add_argument("--utm", type=Path, help="path to the UTM.app used for --video")
    parser.add_argument("--sdk", type=Path, help="Arkmicro SDK root for --video")
    parser.add_argument("--soc-log", type=Path, help="keep the Linux console at this new path")
    parser.add_argument("--mcu-log", type=Path, help="keep the Renode log at this new path")
    parser.add_argument("--trace-ucom", type=Path, help="save forwarded bytes per direction in this new directory")
    parser.add_argument("--trace-can", type=Path, help="save transmitted MCU CAN frames in this new directory")
    args = parse_soc_arguments(parser)
    if args.seconds is not None and args.seconds < 1:
        parser.error("--seconds must be positive")
    if args.soc_power and not args.boot_chain:
        parser.error("--soc-power requires --boot-chain")
    if args.uart1 and not args.boot_chain:
        parser.error("--uart1 requires --boot-chain")
    if args.mali and not args.boot_chain:
        parser.error("--mali requires --boot-chain")
    if args.lcd and not (args.boot_chain and (args.video or args.mali)):
        parser.error("--lcd requires --boot-chain and either --video or --mali")
    if args.brightness is not None and not args.lcd:
        parser.error("--brightness requires --lcd")
    if args.headless and args.video:
        parser.error("--headless cannot be used with --video")
    if args.mute and args.video:
        parser.error("--mute cannot be used with --video")
    if args.video and not (args.utm and args.sdk):
        parser.error("--video requires --utm and --sdk")
    if not args.video and (args.utm or args.sdk):
        parser.error("--utm and --sdk are only used with --video")
    firmware = firmware_arguments(parser, args)

    try:
        executable = find_renode(args.renode)
        if args.video:
            headers = sdk_headers(args.sdk)
            frameworks = video_frameworks(args.utm)
        with tempfile.TemporaryDirectory(prefix="ipk-pair-", dir="/tmp") as directory, ExitStack() as cleanup:
            state = args.state
            if args.read_only_state:
                state = cleanup.enter_context(readonly_profile(args.read_only_state))
            state_disk = cleanup.enter_context(emmc_session(state, args.dump, args.slot, boot_chain=args.boot_chain,
                                                            shell=args.video, video=args.video))
            scratch = Path(directory)
            power = None
            if args.soc_power or (args.video and args.follow_reboot):
                power = SocPower(scratch, cleanup, physical_inputs=args.soc_power)
            spi_path = scratch / "spi.sock" if args.boot_chain else None
            uart1_socket = scratch / "uart1.sock" if args.uart1 else None
            monitor_socket = scratch / "monitor.sock" if args.qmp else None
            backlight_path = scratch / "backlight" if args.video or args.lcd else None
            if backlight_path:
                level = 0 if args.brightness is None else round(args.brightness * 255 / 100)
                backlight_path.write_bytes(bytes([level]))
            command = boot_command(args.qemu, args.dump, args.slot, scratch, shell=args.video,
                                   ucom_socket=scratch / "ucom.sock", wait_for_ucom=not args.video,
                                   spi_socket=spi_path,
                                   uart1_socket=uart1_socket,
                                   boot_chain=args.boot_chain, video=args.video, lcd=args.lcd, state_disk=state_disk,
                                   usb_image=args.usb_image, sd_image=args.sd_image, recovery=args.recover_from,
                                   qmp_socket=power.monitor_path if power else None,
                                   follow_reboot=args.follow_reboot, monitor_socket=monitor_socket, mali=args.mali,
                                   audio_input=args.audio_input, audio_output=args.audio_output,
                                   headless=args.headless, mute=args.mute)
            if args.lcd:
                command += ["-global", f"ipk-lcdc.backlight-file={backlight_path}"]
            bank_label = args.bank or ("from profile" if state_disk else "A")
            print(f"Starting SoC slot {args.slot} and original MCU bank {bank_label}", flush=True)
            if uart1_socket:
                print(f"IPK UART1 socket: {uart1_socket}", flush=True)
            if monitor_socket:
                print(f"IPK QMP socket: {monitor_socket}", flush=True)
            dflash_state = state_disk.with_name("dflash.bin") if state_disk else None
            pflash_state = state_disk.with_name("pflash.bin") if state_disk else None
            with start_mcu(scratch, executable, firmware, args.bank, args.mcu_log,
                           can_directory=scratch if args.can else None,
                           trace_can=args.trace_can, dflash_state=dflash_state, pflash_state=pflash_state,
                           gpio_path=scratch / "gpio.sock",
                           power_path=power.events_path if power else None, spi_path=spi_path,
                           backlight_path=backlight_path if args.brightness is None else None, adas_scene=args.adas_scene,
                           overspeed_warning=args.overspeed_warning) as (renode, mcu):
                if args.video:
                    run_video(command, scratch, renode, mcu, frameworks=frameworks, headers=headers, can=args.can,
                              trace=args.trace_ucom, seconds=args.seconds, soc_log=args.soc_log,
                              boot_chain=args.boot_chain, lcd=args.lcd, power=power,
                              recovery=args.recover_from, follow_reboot=args.follow_reboot,
                              backlight_path=backlight_path)
                    return
                soc_log = cleanup.enter_context(args.soc_log.open("xb")) if args.soc_log else None
                with subprocess.Popen(command, stdin=subprocess.DEVNULL, stdout=soc_log,
                                      stderr=subprocess.STDOUT if soc_log else None,
                                      env=dict(os.environ, TMPDIR=str(scratch)), start_new_session=True) as qemu:
                    try:
                        bridge_to_vm(scratch, renode, mcu, qemu, can=args.can,
                                     trace=args.trace_ucom, seconds=args.seconds, power=power)
                        if qemu.poll() not in (0, None):
                            raise RuntimeError(f"QEMU exited with status {qemu.returncode}")
                    finally:
                        stop(qemu)
    except KeyboardInterrupt:
        parser.exit(130)
    except (KeyError, OSError, RuntimeError, ValueError, subprocess.SubprocessError) as error:
        parser.exit(1, f"{error}\n")


if __name__ == "__main__":
    main()
