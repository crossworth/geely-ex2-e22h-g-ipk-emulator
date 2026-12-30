#!/usr/bin/env python3
import argparse
from contextlib import ExitStack
from functools import partial
import json
import lzma
import os
from pathlib import Path
import shutil
import struct
import subprocess
import sys
import tempfile
import time
import zlib

from ark1668e.boot import GUEST_NAME, PROJECT
from ark1668e.video import BRIDGE, sdk_headers
from tools.mcu.firmware import add_firmware_arguments, firmware_arguments
from tools.mcu.probe import find_renode
from tools.mcu.session import bridge_to_vm, start_mcu, stop


APP = BRIDGE / "app"
FIRMWARE = {"1601": ("app.bin", "rootfs"), "2101": ("app_b.bin", "rootfs_b")}
MODULES = ("virtio_mmio", "virtio_blk", "crc32c_generic", "crc16", "mbcache", "jbd2", "ext4")
LIVE_MODULES = ("drm", "drm_kms_helper", "drm_shmem_helper", "virtio_dma_buf", "virtio-gpu")
AUDIO_MODULES = ("soundcore", "snd", "snd-timer", "snd-pcm", "virtio_snd")
SCREEN_WIDTH = 1920
SCREEN_HEIGHT = 480
RAM_MIB = 1024
SCREEN_RAM_MIB = 8


def extract_deb(package, directory):
    members = subprocess.check_output(["ar", "-t", package], text=True).splitlines()
    archive = next((name for name in members if name.startswith("data.tar")), None)
    if archive is None:
        raise ValueError(f"Invalid Debian package: {package}")
    with subprocess.Popen(["ar", "-p", package, archive], stdout=subprocess.PIPE) as source:
        subprocess.run(["bsdtar", "-xpf", "-", "-C", directory], stdin=source.stdout, check=True)
        if source.wait() != 0:
            raise ValueError(f"Could not extract Debian package: {package}")


def compile_guest_programs(guest, scratch, sdk, audio, original_mcu):
    compiler_env = dict(os.environ, ZIG_GLOBAL_CACHE_DIR=str(scratch / "zig-global"),
                        ZIG_LOCAL_CACHE_DIR=str(scratch / "zig-local"))
    cc = ["zig", "cc", "-mcpu=cortex_a7", "-O2", "-Wall", "-Wextra", "-Werror"]
    subprocess.run(cc + ["-target", "arm-linux-gnueabihf.2.36", "-shared", "-I", BRIDGE, "-I", sdk,
                         "-o", guest / "run/ipk-egl.so", APP / "egl.c", APP / "screen.c",
                         APP / "gbm.c", "-ldl"],
                   env=compiler_env, check=True)
    if not original_mcu:
        subprocess.run(cc + ["-target", "arm-linux-musleabihf", "-static",
                             "-o", guest / "run/ipk-mcu", APP / "mcu.c"],
                       env=compiler_env, check=True)
    if audio:
        subprocess.run(cc + ["-target", "arm-linux-gnueabihf.2.17", "-shared",
                             "-o", guest / "run/ipk-audio.so", BRIDGE / "audio.c", "-ldl"],
                       env=compiler_env, check=True)


def prepare_guest(scratch, rootfs, debian, sdk, turn, scene, renderer, original_mcu):
    guest = scratch / "guest"
    for name in ("bin", "dev", "proc", "sys", "tmp", "data", "lib", "modules",
                 "cluster", "run/ipk-mesa", "usr/lib"):
        (guest / name).mkdir(parents=True)
    shutil.copy2(rootfs / "bin/busybox", guest / "bin/busybox")
    for folder in ("lib", "usr/lib"):
        for library in (rootfs / folder).glob("*.so*"):
            if library.is_file() or library.is_symlink():
                shutil.copy2(library, guest / folder / library.name, follow_symlinks=False)

    packages = sorted((debian / "graphics").glob("*.deb"))
    if not packages:
        raise ValueError(f"ARMv7 Mesa packages are missing from {debian / 'graphics'}")
    for package in packages:
        extract_deb(package, guest)
    debian_lib = "/usr/lib/arm-linux-gnueabihf"
    for name, library in (("libEGL.so", "libEGL.so.1"), ("libGLESv2.so", "libGLESv2.so.2")):
        installed = guest / debian_lib.lstrip("/") / library
        if not installed.is_file():
            raise ValueError(f"Mesa package set is missing {library}")
        (guest / "run/ipk-mesa" / name).symlink_to(f"{debian_lib}/{library}")

    kernel_tree = scratch / "kernel"
    kernel_tree.mkdir()
    extract_deb(debian / "linux-image-armmp.deb", kernel_tree)
    kernel, = (kernel_tree / "boot").glob("vmlinuz-*")
    modules = MODULES
    if scene == "live":
        modules += LIVE_MODULES + AUDIO_MODULES
        shutil.copytree(rootfs / "usr/share/alsa", guest / "usr/share/alsa", symlinks=True)
        (guest / "etc").mkdir(exist_ok=True)
        (guest / "etc/asound.conf").write_text("pcm.!default { type hw card 0 device 0 }\n")
        (guest / "usr/bin").mkdir(exist_ok=True)
        shutil.copy2(rootfs / "usr/bin/amixer", guest / "usr/bin/amixer")
    for name in modules:
        module, = kernel_tree.rglob(f"{name}.ko.xz")
        (guest / "modules" / f"{name}.ko").write_bytes(lzma.decompress(module.read_bytes()))
    (guest / "modules/load-order").write_text("\n".join(modules) + "\n")

    compile_guest_programs(guest, scratch, sdk, scene == "live", original_mcu)
    (guest / "run/turn").write_text(turn + "\n")
    (guest / "run/scene").write_text(scene + "\n")
    (guest / "run/renderer").write_text(renderer + "\n")
    if original_mcu:
        (guest / "run/original-mcu").touch()
    shutil.copy2(APP / "guest-init", guest / "init")
    (guest / "init").chmod(0o755)
    paths = [".", *sorted(str(path.relative_to(guest)) for path in guest.rglob("*"))]
    initrd = scratch / "initrd.cpio"
    with initrd.open("wb") as archive:
        subprocess.run(["cpio", "-o", "-H", "newc"], cwd=guest, stdout=archive,
                       input=("\n".join(paths) + "\n").encode(), check=True)
    return kernel, initrd


def run_accelerated(args, scratch, utm, link):
    contents = utm / "Contents"
    frameworks = contents / "Frameworks"
    qemu = frameworks / "qemu-arm-softmmu.framework/qemu-arm-softmmu"
    if not qemu.is_file():
        raise ValueError(f"Missing the ARM QEMU framework from UTM: {qemu}")
    launcher = scratch / "utm-qemu"
    display = scratch / "ipk-display"
    cc = ["clang", "-O2", "-Wall", "-Wextra", "-Werror"]
    subprocess.run(cc + ["-Xlinker", "-rpath", "-Xlinker", frameworks,
                         "-o", launcher, APP / "utm-qemu.c"],
                   check=True)
    subprocess.run(cc + ["-fobjc-arc", "-framework", "Cocoa", "-o", display, BRIDGE / "display.m"],
                   check=True)
    ram = scratch / "guest-ram.bin"
    with ram.open("xb") as backing:
        backing.truncate(RAM_MIB * 1024 * 1024)
    spice = scratch / "graphics.sock"
    command = [launcher, qemu, "-L", contents / "Resources/qemu", *args,
               "-object", f"memory-backend-file,id=ipkram,mem-path={ram},size={RAM_MIB}M,share=on",
               "-spice", f"unix=on,addr={spice},disable-ticketing=on,gl=core"]
    with subprocess.Popen(command, stdin=subprocess.DEVNULL) as vm:
        try:
            with subprocess.Popen([display, ram], stdin=subprocess.DEVNULL) as window:
                try:
                    if link:
                        link(vm, window)
                    else:
                        while vm.poll() is None and window.poll() is None:
                            time.sleep(0.2)
                    for process, process_args in ((vm, command), (window, [display, ram])):
                        if process.returncode:
                            raise subprocess.CalledProcessError(process.returncode, process_args)
                finally:
                    stop(window)
        finally:
            stop(vm)


def run_vm(kernel, initrd, application, frame, timeout, utm, link):
    machine = "virt,highmem=off"
    kernel_args = "console=ttyAMA0,115200 rdinit=/init loglevel=3 consoleblank=0 vt.global_cursor_default=0"
    if utm is not None:
        machine += ",memory-backend=ipkram"
        kernel_args += f" mem={RAM_MIB - SCREEN_RAM_MIB}M"
    args = ["-machine", machine, "-cpu", "cortex-a7",
            "-m", f"{RAM_MIB}M", "-smp", "2", "-kernel", kernel, "-initrd", initrd,
            "-append", kernel_args,
            "-serial", "stdio", "-monitor", "none", "-nic", "none", "-no-reboot"]
    disks = [("app", application, True, "IPK-FIRMWARE")]
    if frame is None:
        control = initrd.parent / "control.sock"
        audio_backend = "coreaudio" if sys.platform == "darwin" else "none"
        gpu = "virtio-gpu-gl-device" if utm is not None else "virtio-gpu-device"
        args += ["-global", "virtio-mmio.force-legacy=false",
                 "-device", f"{gpu},xres={SCREEN_WIDTH},yres={SCREEN_HEIGHT}",
                 "-audiodev", f"{audio_backend},id=ipk-audio",
                 "-device", "virtio-sound-device,audiodev=ipk-audio,streams=1"]
        if link:
            uart = initrd.parent / "ucom.sock"
            args += ["-chardev", f"socket,id=ipk-ucom,path={uart},server=on,wait=on",
                     "-serial", "chardev:ipk-ucom"]
        else:
            args += ["-device", "virtio-serial-device,id=ipk-serial",
                     "-chardev", f"socket,id=ipk-control,path={control},server=on,wait=off",
                     "-device", "virtserialport,bus=ipk-serial.0,chardev=ipk-control,name=ipk.control"]
            print(f"IPK control socket: {control}", flush=True)
        if utm is not None:
            args += ["-display", "none"]
        elif sys.platform == "darwin":
            args += ["-display", "cocoa", "-name", GUEST_NAME]
    else:
        args += ["-display", "none"]
        disks.append(("frame", frame, False, "IPK-FRAME"))
        with frame.open("wb") as output:
            output.truncate(4 * 1024 * 1024)
    for node, path, read_only, serial in disks:
        drive = {"driver": "raw", "node-name": node, "read-only": read_only,
                 "file": {"driver": "file", "filename": str(path)}}
        args += ["-blockdev", json.dumps(drive), "-device",
                 f"virtio-blk-device,drive={node},serial={serial}"]
    if utm is not None:
        run_accelerated(args, initrd.parent, utm, link)
    elif link:
        with subprocess.Popen(["qemu-system-arm", *args], stdin=subprocess.DEVNULL) as vm:
            try:
                link(vm)
                if vm.poll() not in (0, None):
                    raise subprocess.CalledProcessError(vm.returncode, vm.args)
            finally:
                stop(vm)
    else:
        subprocess.run(["qemu-system-arm", *args], stdin=subprocess.DEVNULL, check=True, timeout=timeout)


def chunk(kind, data):
    return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data))


def save_frame(frame, output):
    expected_header = f"P6\n{SCREEN_WIDTH} {SCREEN_HEIGHT}\n255\n".encode()
    row_width = SCREEN_WIDTH * 3
    size = row_width * SCREEN_HEIGHT
    with frame.open("rb") as disk:
        if disk.read(len(expected_header)) != expected_header:
            raise ValueError("QEMU did not return a 1920 × 480 frame. See the guest log above.")
        pixels = disk.read(size)
    if len(pixels) != size or pixels == pixels[:3] * (SCREEN_WIDTH * SCREEN_HEIGHT):
        raise ValueError("QEMU returned an incomplete or uniform frame")
    scanlines = b"".join(b"\0" + pixels[offset:offset + row_width]
                         for offset in range(0, size, row_width))
    png_header = struct.pack(">IIBBBBB", SCREEN_WIDTH, SCREEN_HEIGHT, 8, 2, 0, 0, 0)
    output.parent.mkdir(parents=True, exist_ok=True)
    with output.open("xb") as image:
        image.write(b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", png_header)
                    + chunk(b"IDAT", zlib.compress(scanlines)) + chunk(b"IEND", b""))


def main():
    parser = argparse.ArgumentParser(description="Run the original EX2 cluster application.")
    parser.add_argument("--slot", choices=FIRMWARE, default="2101")
    parser.add_argument("--turn", choices=("off", "left", "right", "both"))
    parser.add_argument("--scene", choices=("startup", "driving"))
    parser.add_argument("--live", action="store_true", help="show the continuously rendered cluster in QEMU")
    parser.add_argument("--renderer", choices=("virgl", "llvmpipe", "softpipe"), default="llvmpipe")
    parser.add_argument("--utm", type=Path, help="path to the UTM.app used by the VirGL renderer")
    parser.add_argument("--dump", type=Path, required=True, metavar="DIR",
                        help="extracted eMMC backup or its UserBin directory")
    parser.add_argument("--debian", type=Path, required=True, metavar="DIR",
                        help="directory containing linux-image-armmp.deb and graphics/*.deb")
    parser.add_argument("--sdk", type=Path, required=True, metavar="DIR", help="Arkmicro SDK root")
    parser.add_argument("--output", type=Path)
    parser.add_argument("--mcu-bank", choices=("A", "B"), help="run this original MCU bank in Renode")
    add_firmware_arguments(parser)
    parser.add_argument("--mcu-log", type=Path, help="keep the Renode log at this new path")
    parser.add_argument("--trace-ucom", type=Path, help="save forwarded bytes in this new directory")
    options = parser.parse_args()
    if options.live and (options.scene or options.output):
        parser.error("--scene and --output are available for snapshots")
    if options.renderer == "virgl" and (not options.live or sys.platform != "darwin"):
        parser.error("--renderer virgl requires --live on macOS")
    if options.renderer == "virgl" and not options.utm:
        parser.error("--renderer virgl requires --utm")
    if options.utm and options.renderer != "virgl":
        parser.error("--utm requires --renderer virgl")
    if options.mcu_bank and (not options.live or options.turn is not None):
        parser.error("--mcu-bank requires --live and uses the virtual CAN socket for input")
    if not options.mcu_bank and (options.renode or options.mcu_log or options.trace_ucom):
        parser.error("--renode, --mcu-log and --trace-ucom require --mcu-bank")
    firmware = firmware_arguments(parser, options, required=bool(options.mcu_bank))
    if firmware is not None and not options.mcu_bank:
        parser.error("MCU firmware arguments require --mcu-bank")
    turn = options.turn or "left"
    scene = "live" if options.live else (options.scene or "startup")
    output = None if options.live else (
        options.output or PROJECT / "work" / f"frame-{options.slot}-{scene}-{turn}.png"
    )
    if output is not None and output.exists():
        parser.error(f"Output already exists: {output}. Choose a new --output path.")

    app, rootfs = FIRMWARE[options.slot]
    dump = options.dump.resolve()
    if (dump / "UserBin").is_dir():
        dump = dump / "UserBin"
    application = dump / "partitions" / app
    debian = options.debian.resolve()
    utm = options.utm.resolve() if options.utm else None
    program = "clang" if utm else "qemu-system-arm"
    try:
        if options.mcu_bank:
            executable = find_renode(options.renode)
        if not application.is_file():
            raise ValueError(f"Missing original app partition: {application}")
        for tool in ("ar", "bsdtar", "cpio", "zig", program):
            if shutil.which(tool) is None:
                raise ValueError(f"Required command is missing: {tool}")
        headers = sdk_headers(options.sdk)
        with ExitStack() as cleanup:
            scratch = Path(cleanup.enter_context(tempfile.TemporaryDirectory(prefix="ipk-emulator.", dir="/tmp")))
            print(f"Preparing ARMv7 guest for application {options.slot}", flush=True)
            kernel, initrd = prepare_guest(scratch, dump / "files" / rootfs,
                                          debian, headers, turn, scene, options.renderer, bool(options.mcu_bank))
            frame = None if options.live else scratch / "frame.raw"
            timeout = None if options.live else (360 if scene == "driving" else 120)
            link = None
            if options.mcu_bank:
                mcu_scratch = scratch / "mcu"
                mcu_scratch.mkdir()
                renode, tty = cleanup.enter_context(
                    start_mcu(mcu_scratch, executable, firmware, options.mcu_bank, options.mcu_log,
                              can_directory=scratch)
                )
                link = partial(bridge_to_vm, scratch, renode, tty, can=True, trace=options.trace_ucom)
            run_vm(kernel, initrd, application, frame, timeout, utm, link)
            if frame is not None:
                save_frame(frame, output)
    except (OSError, RuntimeError, ValueError, subprocess.SubprocessError) as error:
        parser.exit(1, f"{error}\n")
    except KeyboardInterrupt:
        parser.exit(130)
    if output is not None:
        print(f"Saved {output.resolve()}")


if __name__ == "__main__":
    main()
