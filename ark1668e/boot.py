#!/usr/bin/env python3
import argparse
from binascii import crc32
from contextlib import contextmanager
from fcntl import LOCK_EX, LOCK_NB, flock
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile


PROJECT = Path(__file__).resolve().parent.parent
DEFAULT_QEMU = PROJECT / "work/ark-qemu/qemu-system-arm"
GUEST_NAME = "Geely EX2 E22H-G - IPK Emulator"
SLOTS = {"1601": ("kernel.bin", 10), "2101": ("kernel_b.bin", 14)}
APP_SLOTS = {"1601": b"A", "2101": b"B"}
RECOVERY_MEDIA = ("sd", "usb")
RAM_MIB = 480
BOOT_RAM_MIB = 512
VIDEO_LINUX_MIB = 448
ENV_SIZE = 0x1000
ENV_COPIES = (0, 0x100000)
MMC_SECTOR = 512
BOOT_PROFILE_FORMAT = 8
USB0_NODE = "/soc/usb@e0100000"
ECSPI_NODE = "/soc/ecspi@e4f00000"
DMAC_NODE = "/soc/dmac@e0000000"
HSUART0_NODE = "/soc/hsuart@e8000000"
LCDC_NODE = "/soc/lcd@e0500000"
AXI_SCALE_NODE = "/soc/axi-scale@e0600000"
VDEC_NODE = "/soc/vdec@e0900000"
PLAYBACK_NODES = ("/sound", "/soc/i2s-dac@e4200000", "/soc/ark-adac@e4900000")

# Keep the historical property insertion order to recognize older overlays.
LEGACY_DISABLED_NODES = ("/sound", DMAC_NODE, "/soc/i2s-adc@e4000000",
                         "/soc/i2s-dac@e4200000", "/soc/i2s2-dac@e4800000",
                         "/soc/ark-adac@e4900000", ECSPI_NODE, VDEC_NODE,
                         "/soc/gpu@e9000000", LCDC_NODE, AXI_SCALE_NODE)
VERSION3_DISABLED_NODES = tuple(node for node in LEGACY_DISABLED_NODES if node != ECSPI_NODE)
VERSION4_DISABLED_NODES = tuple(node for node in VERSION3_DISABLED_NODES if node != DMAC_NODE)
VERSION5_DISABLED_NODES = tuple(node for node in VERSION4_DISABLED_NODES if node not in PLAYBACK_NODES)
VERSION6_DISABLED_NODES = tuple(node for node in VERSION5_DISABLED_NODES if node != LCDC_NODE)
VERSION7_DISABLED_NODES = tuple(node for node in VERSION6_DISABLED_NODES if node != AXI_SCALE_NODE)
DISABLED_NODES = tuple(node for node in VERSION7_DISABLED_NODES if node != VDEC_NODE)


def parse_soc_arguments(parser):
    files = parser.add_argument_group("SoC files")
    files.add_argument("--dump", type=Path, required=True, metavar="DIR",
                       help="eMMC backup containing UserData.BIN and UserBin/partitions/")
    files.add_argument("--qemu", type=Path, default=DEFAULT_QEMU,
                       help="custom QEMU executable (default: work/ark-qemu/qemu-system-arm)")
    args = parser.parse_args()
    if not args.qemu.is_file() or not os.access(args.qemu, os.X_OK):
        parser.error(f"Cannot execute {args.qemu}. Build QEMU with ark1668e/build.sh or pass --qemu.")
    return args


def partition_layout(environment):
    pattern = rb"(?:^|\x00)emmcparts=(blkdevparts=mmcblk0:[0-9A-Za-z_(),@-]+)\x00"
    match = re.search(pattern, environment)
    if match is None:
        raise ValueError("No eMMC partition layout in the original U-Boot environment")
    return match[1].decode("ascii")


def partition_regions(layout):
    regions = {}
    offset = 0
    for partition in layout.split(":", 1)[1].split(","):
        match = re.fullmatch(r"(\d+)([km])\(([^()]+)\)", partition)
        if not match:
            break
        size = int(match[1]) * (1024 if match[2] == "k" else 1024 * 1024)
        regions[match[3]] = (offset, size)
        offset += size
    return regions


def active_environment(image, layout):
    region = partition_regions(layout).get("bootloaderenv")
    if region is None:
        raise ValueError("Could not locate bootloaderenv in the eMMC partition layout")
    partition_offset, _ = region
    copies = []
    with image.open("rb") as raw:
        for offset in ENV_COPIES:
            raw.seek(partition_offset + offset)
            record = raw.read(ENV_SIZE)
            if len(record) == ENV_SIZE and crc32(record[5:]) == int.from_bytes(record[:4], "little"):
                copies.append((partition_offset + offset, record))
    if not copies:
        raise ValueError("No valid redundant U-Boot environment in the original eMMC")
    active_offset, active = copies[0]
    if len(copies) == 2:
        next_offset, other = copies[1]
        first, second = active[4], other[4]
        # U-Boot's MMC backend uses an incrementing redundancy flag.
        if (first, second) == (255, 0) or ((first, second) != (0, 255) and first < second):
            active_offset, active = next_offset, other
    return active_offset, active


def environment_values(payload):
    entries = payload.split(b"\0\0", 1)[0].split(b"\0")
    return dict(bytes(entry).split(b"=", 1) for entry in entries)


@contextmanager
def emmc_session(directory, dump, slot, *, boot_chain=False, shell=False, video=False):
    base = dump.resolve() / "UserData.BIN"
    partitions = base.parent / "UserBin/partitions"
    images = [base, partitions / "bootloaderenv.bin"]
    if not boot_chain:
        images.append(partitions / SLOTS[slot][0])
    for image in images:
        if not image.is_file():
            raise ValueError(f"Missing original image: {image}")
    if directory is None:
        yield None
        return

    source = base.stat()
    profile = {"format": BOOT_PROFILE_FORMAT if boot_chain else 1, "base": str(base), "size": source.st_size,
               "mtime_ns": source.st_mtime_ns, "slot": slot, "boot_chain": boot_chain,
               "shell": shell, "video": video}
    directory = directory.resolve()
    directory.mkdir(exist_ok=True)
    disk = directory / "emmc.qcow2"
    config = directory / "profile.json"
    with (directory / ".lock").open("ab") as lock:
        try:
            flock(lock, LOCK_EX | LOCK_NB)
        except BlockingIOError as error:
            raise ValueError(f"The eMMC profile is already in use: {directory}") from error
        if disk.is_symlink():
            raise ValueError(f"The eMMC profile requires its own overlay file: {disk}")
        needs_config = not config.exists()
        if not needs_config:
            stored = json.loads(config.read_text())
            previous_format = stored.get("format")
            legacy = boot_chain and previous_format in range(1, BOOT_PROFILE_FORMAT) and stored == {**profile, "format": previous_format}
            if stored != profile and not legacy:
                raise ValueError(f"The eMMC profile uses a different dump, slot or boot mode: {directory}")
            if legacy and disk.exists():
                migrate_boot_dtb(dump, base, disk, previous_format)
            needs_config = legacy
        elif disk.exists():
            raise ValueError(f"Missing eMMC profile metadata in {directory}")
        if needs_config:
            with tempfile.TemporaryDirectory(dir=directory) as tmp:
                staged = Path(tmp) / config.name
                staged.write_text(json.dumps(profile, indent=2) + "\n")
                staged.replace(config)
        yield disk


def app_disk(image, layout, slot, scratch, *, boot_chain=False, state_disk=None):
    if state_disk is not None and state_disk.exists():
        return state_disk, "qcow2"

    offset, active = active_environment(image, layout)
    payload = bytearray(active[5:])
    found = re.search(rb"(?:^|\x00)app_part=([AB])\x00", payload)
    if found is None:
        raise ValueError("The active U-Boot environment is missing the app_part selector")
    same_slot = found[1] == APP_SLOTS[slot]
    if state_disk is None and not boot_chain and same_slot:
        return image, "raw"
    payload[found.start(1)] = APP_SLOTS[slot][0]
    writes = []
    if not same_slot:
        patched = scratch / "bootenv.bin"
        patched.write_bytes(crc32(payload).to_bytes(4, "little") + active[4:5] + payload)
        writes.append((offset, patched))
    if state_disk is not None:
        with tempfile.TemporaryDirectory(dir=state_disk.parent) as tmp:
            staged = Path(tmp) / state_disk.name
            make_overlay(image, staged, writes)
            staged.replace(state_disk)
        return state_disk, "qcow2"
    overlay = scratch / "emmc.qcow2"
    make_overlay(image, overlay, writes)
    return overlay, "qcow2"


def make_overlay(image, overlay, writes, *, backing_format="raw"):
    subprocess.run(["qemu-img", "create", "-q", "-f", "qcow2", "-F", backing_format, "-b", image, overlay], check=True)
    write_overlay(overlay, writes)


def write_overlay(overlay, writes):
    if writes:
        commands = []
        for offset, source in writes:
            commands += ["-c", f"write -q -s {source} {offset} {source.stat().st_size}"]
        subprocess.run(["qemu-io", "-f", "qcow2", *commands, overlay], check=True)


def fdt_window(values):
    return (int(values[b"fdtsize"], 16) + MMC_SECTOR - 1) & ~(MMC_SECTOR - 1)


def prepare_dtb(raw, region, fdt, limit, disabled, *, uart_dma=False):
    offset, capacity = region
    raw.seek(offset)
    header = raw.read(8)
    size = int.from_bytes(header[4:8], "big")
    if header[:4] != b"\xd0\x0d\xfe\xed" or not 40 <= size <= min(capacity, limit):
        raise ValueError(f"Invalid original DTB for {fdt.name}")
    fdt.write_bytes(header + raw.read(size - len(header)))
    for node in disabled:
        subprocess.run(["fdtput", "-t", "s", fdt, node, "status", "disabled"], check=True)
    if not uart_dma:
        subprocess.run(["fdtput", "-d", fdt, HSUART0_NODE, "dmas", "dma-names"], check=True)
    data = fdt.read_bytes()
    if len(data) > limit:
        raise ValueError(f"The session DTB for {fdt.name} exceeds the original U-Boot read size")
    fdt.write_bytes(data.ljust(limit, b"\0"))


def migrate_boot_dtb(dump, base, disk, previous_format):
    layout = partition_layout((dump / "UserBin/partitions/bootloaderenv.bin").read_bytes())
    regions = partition_regions(layout)
    _, environment = active_environment(base, layout)
    limit = fdt_window(environment_values(environment[5:]))
    disabled = {
        1: (*LEGACY_DISABLED_NODES, USB0_NODE),
        2: LEGACY_DISABLED_NODES,
        3: VERSION3_DISABLED_NODES,
        4: VERSION4_DISABLED_NODES,
        5: VERSION5_DISABLED_NODES,
        6: VERSION6_DISABLED_NODES,
        7: VERSION7_DISABLED_NODES,
    }[previous_format]
    writes = []
    with tempfile.TemporaryDirectory(prefix="ipk-profile-dtb-", dir="/tmp") as tmp, base.open("rb") as raw:
        scratch = Path(tmp)
        for name in ("fdt", "fdt_b"):
            offset, _ = regions[name]
            saved = scratch / "saved.dtb"
            start = offset // MMC_SECTOR
            subprocess.run(["qemu-img", "dd", "-f", "qcow2", "-O", "raw", f"if={disk}", f"of={saved}",
                            f"bs={MMC_SECTOR}", f"skip={start}",
                            f"count={start + limit // MMC_SECTOR}"], check=True)
            legacy = scratch / "legacy.dtb"
            prepare_dtb(raw, regions[name], legacy, limit, disabled, uart_dma=previous_format >= 4)
            # A firmware update may have replaced the profile's DTB.
            if saved.read_bytes() == legacy.read_bytes():
                fdt = scratch / f"{name}.dtb"
                prepare_dtb(raw, regions[name], fdt, limit, DISABLED_NODES, uart_dma=True)
                writes.append((offset, fdt))
        write_overlay(disk, writes)


def boot_command(qemu, dump, slot, scratch, *, shell=False, ucom_socket=None, wait_for_ucom=False,
                 spi_socket=None, uart1_socket=None, boot_chain=False, video=False, lcd=False, state_disk=None,
                 usb_image=None, sd_image=None, recovery=None, qmp_socket=None, follow_reboot=False,
                 monitor_socket=None, mali=False, audio_input=None, audio_output=None, headless=False, mute=False):
    qemu = qemu.resolve()
    dump = dump.resolve()
    partitions = dump / "UserBin/partitions"
    kernel_name, root_partition = SLOTS[slot]
    kernel = partitions / kernel_name
    user_area = dump / "UserData.BIN"
    if headless and video:
        raise ValueError("--headless cannot be used with --video")
    if lcd and not boot_chain:
        raise ValueError("--lcd requires --boot-chain")
    windowed_lcd = lcd and not headless
    if windowed_lcd and sys.platform != "darwin":
        raise ValueError("--lcd requires macOS or --headless")
    if uart1_socket and not boot_chain:
        raise ValueError("--uart1 requires --boot-chain")
    if mali and not boot_chain:
        raise ValueError("--mali requires --boot-chain")
    if audio_output is not None:
        if not boot_chain or video or mute:
            raise ValueError("--audio-output requires --boot-chain without --video or --mute")
        if os.path.lexists(audio_output):
            raise ValueError(f"Audio output already exists: {audio_output}")
    if audio_input is not None:
        if not boot_chain:
            raise ValueError("--audio-input requires --boot-chain")
        if not audio_input.is_file() or audio_input.stat().st_size % 4:
            raise ValueError("--audio-input requires a raw stereo S16_LE file with complete frames")
    for option, medium, media_name in (("--usb-image", usb_image, "USB disk"),
                                       ("--sd-image", sd_image, "SD card")):
        if medium is None:
            continue
        if not boot_chain:
            raise ValueError(f"{option} requires --boot-chain")
        if not medium.is_file():
            raise ValueError(f"Missing raw {media_name} image: {medium}")
    if recovery is not None:
        if recovery not in RECOVERY_MEDIA:
            raise ValueError("Recovery medium must be sd or usb")
        if not boot_chain or (sd_image if recovery == "sd" else usb_image) is None:
            raise ValueError(f"--recover-from {recovery} requires --boot-chain and --{recovery}-image")
    layout = partition_layout((partitions / "bootloaderenv.bin").read_bytes())
    boot_args = (f"console=ttyS0,115200 loglevel=8 clk_ignore_unused {layout} "
                 f"root=/dev/mmcblk0p{root_partition} rootfstype=ext2 rootwait ro")
    if shell:
        boot_args += " init=/bin/sh"
    disk, disk_format = app_disk(user_area, layout, slot, scratch, boot_chain=boot_chain, state_disk=state_disk)
    image_path = str(disk).replace(",", ",,")
    if boot_chain:
        handoff = []
        if shell:
            handoff.append("init=/bin/sh")
        if video:
            handoff.append(f"mem={VIDEO_LINUX_MIB}M")
        handoff.append("loglevel=8")
        machine = "virt,highmem=off,gic-version=2,ipk-boot-chain=on"
        machine += ",ipk-boot-args=" + " ".join(handoff)
        if recovery:
            machine += f",ipk-recovery={recovery}"
        host_audio = not mute and (video or (lcd and sys.platform == "darwin"))
        audio = "coreaudio" if host_audio else "none"
        if audio_output is not None:
            path = str(audio_output.resolve()).replace(",", ",,")
            audio = f"wav,path={path},out.frequency=48000"
        command = [qemu, "-machine", machine,
                   "-cpu", "cortex-a7,cntfrq=24000000", "-m", f"{BOOT_RAM_MIB}M", "-smp", "2",
                   "-audio", audio]
    else:
        command = [qemu, "-machine", "virt,highmem=off", "-cpu", "cortex-a7",
                   "-m", f"{RAM_MIB}M", "-smp", "1", "-kernel", kernel, "-append", boot_args]
    snapshot = "on" if state_disk is None else "off"
    command += ["-drive", f"if=sd,index=0,format={disk_format},snapshot={snapshot},file={image_path}",
               "-display", "cocoa" if windowed_lcd else "none", "-serial", "stdio", "-monitor", "none",
               "-nic", "none"]
    if windowed_lcd:
        command += ["-name", GUEST_NAME]
    if qmp_socket is None:
        if recovery is None and not follow_reboot:
            command.append("-no-reboot")
    else:
        command += ["-qmp", f"unix:{qmp_socket},server=on,wait=off"]
    if monitor_socket:
        command += ["-qmp", f"unix:{monitor_socket},server=on,wait=off"]
    if mali:
        command += ["-global", "ipk-mali.enabled=on"]
    if lcd and headless:
        command += ["-global", "ipk-lcdc.force-scanout=on"]
    if audio_input is not None:
        command += ["-global", f"ipk-i2s.input-file={audio_input.resolve()}"]
    if usb_image is not None:
        usb_path = str(usb_image.resolve()).replace(",", ",,")
        command += ["-drive", f"if=none,id=ipk-usb-disk,format=raw,snapshot=on,file={usb_path}",
                    "-device", "usb-storage,bus=usb-bus.0,port=1,drive=ipk-usb-disk"]
    if sd_image is not None:
        sd_path = str(sd_image.resolve()).replace(",", ",,")
        command += ["-drive", f"if=sd,index=1,format=raw,snapshot=on,file={sd_path}"]
    if ucom_socket:
        wait = "on" if wait_for_ucom else "off"
        command += ["-chardev", f"socket,id=ipk-ucom,path={ucom_socket},server=on,wait={wait}"]
    if spi_socket:
        command += ["-chardev", f"socket,id=ipk-spi-link,path={spi_socket},server=off"]
    if uart1_socket:
        command += ["-chardev", f"socket,id=ipk-uart1,path={uart1_socket},server=on,wait=off"]
    return command


def main():
    parser = argparse.ArgumentParser(description="Boot the original IPK kernel and full eMMC dump.")
    parser.add_argument("--slot", choices=SLOTS, default="2101")
    parser.add_argument("--shell", action="store_true", help="enter the original root filesystem shell")
    parser.add_argument("--boot-chain", action="store_true", help="start from the original SPL and U-Boot")
    parser.add_argument("--lcd", action="store_true", help="enable the LCD controller scanout")
    parser.add_argument("--headless", action="store_true", help="keep LCD scanout active without a window")
    parser.add_argument("--mali", action="store_true", help="enable the experimental Mali-400 model and original driver")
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
                        help="keep the VM running after a guest reboot")
    parser.add_argument("--state", type=Path, metavar="DIR", help="keep virtual eMMC writes in this profile")
    parser.add_argument("--ucom", action="store_true", help="expose the MCU UART on a local Unix socket")
    parser.add_argument("--uart1", action="store_true", help="expose the secondary SoC UART on a local Unix socket")
    parser.add_argument("--qmp", action="store_true", help="expose a local QEMU monitor socket")
    args = parse_soc_arguments(parser)
    if args.uart1 and not args.boot_chain:
        parser.error("--uart1 requires --boot-chain")

    try:
        with (emmc_session(args.state, args.dump, args.slot, boot_chain=args.boot_chain,
                           shell=args.shell) as state_disk,
              tempfile.TemporaryDirectory(prefix="ipk-ark-", dir="/tmp") as tmp):
            ucom_socket = Path(tmp) / "ucom.sock" if args.ucom else None
            uart1_socket = Path(tmp) / "uart1.sock" if args.uart1 else None
            monitor_socket = Path(tmp) / "monitor.sock" if args.qmp else None
            command = boot_command(args.qemu, args.dump, args.slot, Path(tmp), shell=args.shell,
                                   ucom_socket=ucom_socket, boot_chain=args.boot_chain, state_disk=state_disk,
                                   uart1_socket=uart1_socket,
                                   usb_image=args.usb_image, sd_image=args.sd_image, recovery=args.recover_from,
                                   lcd=args.lcd, follow_reboot=args.follow_reboot,
                                   monitor_socket=monitor_socket, mali=args.mali, audio_input=args.audio_input,
                                   audio_output=args.audio_output, headless=args.headless)
            if ucom_socket:
                print(f"IPK UCOM socket: {ucom_socket}", flush=True)
            if uart1_socket:
                print(f"IPK UART1 socket: {uart1_socket}", flush=True)
            if monitor_socket:
                print(f"IPK QMP socket: {monitor_socket}", flush=True)
            with subprocess.Popen(command, env=dict(os.environ, TMPDIR=tmp)) as vm:
                try:
                    status = vm.wait()
                except KeyboardInterrupt:
                    vm.terminate()
                    try:
                        vm.wait(timeout=5)
                    except subprocess.TimeoutExpired:
                        vm.kill()
                        vm.wait()
                    raise
                if status:
                    raise subprocess.CalledProcessError(status, command)
    except KeyboardInterrupt:
        parser.exit(130)
    except (KeyError, OSError, ValueError, subprocess.SubprocessError) as error:
        parser.exit(1, f"{error}\n")


if __name__ == "__main__":
    main()
