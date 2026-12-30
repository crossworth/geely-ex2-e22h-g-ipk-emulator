import base64
from contextlib import ExitStack
from functools import partial
import os
import subprocess
import sys
import time

from .boot import BOOT_RAM_MIB, PROJECT, RAM_MIB, VIDEO_LINUX_MIB
from tools.mcu.session import bridge_to_vm, stop


FRAMEBUFFER_OFFSET = (RAM_MIB - 8) * 1024 * 1024
LCD_VRAM_MIB = 16
BRIDGE = PROJECT / "bridge"
SOURCE = BRIDGE / "video"


def sdk_headers(sdk):
    headers = sdk.resolve() / "buildroot-external/package/libmali/include"
    for name in ("EGL/egl.h", "GLES2/gl2.h"):
        if not (headers / name).is_file():
            raise ValueError(f"Missing Arkmicro SDK header: {headers / name}")
    return headers


def video_frameworks(utm):
    if sys.platform != "darwin":
        raise ValueError("--video requires macOS and the EGL/GLES frameworks from UTM")
    frameworks = utm.resolve() / "Contents/Frameworks"
    for name in ("EGL", "GLESv2"):
        if not (frameworks / f"{name}.framework" / name).is_file():
            raise ValueError(f"Framework {name} is missing from {frameworks}")
    return frameworks


def compile_video(scratch, headers, *, native_audio, lcd):
    flags = ["-O2", "-Wall", "-Wextra", "-Werror", "-I", BRIDGE, "-I", headers,
             f"-DIPK_NATIVE_RAM_MIB={RAM_MIB}", f"-DIPK_NATIVE_VISIBLE_MIB={VIDEO_LINUX_MIB}"]
    guest = scratch / "libipkvideo.so"
    audio = None
    audio_preload = None
    renderer = scratch / "ipk-native-renderer"
    window = scratch / "ipk-display"
    compiler_env = dict(os.environ, ZIG_GLOBAL_CACHE_DIR=str(scratch / "zig-global"),
                        ZIG_LOCAL_CACHE_DIR=str(scratch / "zig-local"))
    arm_compiler = ["zig", "cc", "-target", "arm-linux-gnueabihf.2.17", "-mcpu=cortex_a7", "-s", *flags]
    client_flags = ["-DIPK_NATIVE_LCDC"] if lcd else []
    subprocess.run([*arm_compiler, *client_flags, "-shared", SOURCE / "client.c", "-o", guest],
                   env=compiler_env, check=True)
    if not native_audio:
        audio = scratch / "ipk-pcm"
        audio_preload = scratch / "libipkaudio.so"
        subprocess.run([*arm_compiler, SOURCE / "pcm-guest.c", "-o", audio],
                       env=compiler_env, check=True)
        subprocess.run([*arm_compiler, "-shared", BRIDGE / "audio.c", "-ldl", "-o", audio_preload],
                       env=compiler_env, check=True)
    subprocess.run(["clang", *flags, SOURCE / "host.c", SOURCE / "pcm-host.c", "-framework", "AudioToolbox",
                    "-o", renderer], check=True)
    if not lcd:
        subprocess.run(["clang", "-fobjc-arc", "-framework", "Cocoa", BRIDGE / "display.m",
                        "-o", window], check=True)
    return guest, audio, audio_preload, renderer, window


def wait_for_console(log, vm, marker, operation, offset, timeout=25):
    deadline = time.monotonic() + timeout
    with log.open("rb") as output:
        output.seek(offset)
        pending = b""
        while vm.poll() is None and time.monotonic() < deadline:
            pending = (pending + output.read())[-65536:]
            position = pending.find(marker)
            if position >= 0:
                return output.tell() - len(pending) + position + len(marker)
            if b"Kernel panic" in pending:
                break
            time.sleep(0.05)
    raise RuntimeError(f"{operation} failed in the original Linux:\n"
                       + pending[-2200:].decode(errors="replace"))


def write_guest_file(source, destination):
    encoded = base64.b64encode(source.read_bytes())
    lines = [f"base64 -d >{destination} <<'IPK_DATA'".encode()]
    lines.extend(encoded[at:at + 120] for at in range(0, len(encoded), 120))
    lines.append(b"IPK_DATA")
    return lines


def mount_guest_devices(vm, log, library, audio, audio_preload, offset=0, boot_timeout=25):
    wait_for_console(log, vm, b"/ # ", "Starting the bootstrap shell", offset, boot_timeout)
    # The original kernel accepts init=/bin/sh but ignores an external initramfs.
    # Install the app-facing devices in RAM before starting stock init.
    lines = [b"stty -echo 2>/dev/null || true", b"mount -t tmpfs none /tmp"]
    lines.extend(write_guest_file(library, "/tmp/ipk-video.so"))
    egl_mount = b"mount -o bind /tmp/ipk-video.so /usr/lib/libMali.so"
    if audio is None:
        lines.append(egl_mount + b" && printf 'IPK_%s\\n' DEVICES_READY")
    else:
        lines.extend(write_guest_file(audio, "/tmp/ipk-pcm"))
        # The stock init mounts a new tmpfs on /tmp. Keep the PCM endpoint in devtmpfs.
        lines.extend(write_guest_file(audio_preload, "/dev/libipkaudio.so"))
        lines.extend([b"cat >/tmp/asound.conf <<'IPK_ALSA'",
                      b'pcm.ipk_pcm { type file slave.pcm "null" file "/dev/ipk-pcm" format "raw" truncate true }',
                      b'pcm.!default { type plug slave { pcm "ipk_pcm" format S16_LE rate 44100 channels 1 } }',
                      b"IPK_ALSA",
                      b"chmod +x /tmp/ipk-pcm && mkfifo -m 600 /dev/ipk-pcm && " + egl_mount +
                      b" && mount -o bind /tmp/asound.conf /etc/asound.conf && /tmp/ipk-pcm &"])
    vm.stdin.write(b"\n".join([*lines, b""]))
    vm.stdin.flush()
    wait_for_console(log, vm, b"IPK_DEVICES_READY", "Mounting the guest devices", offset)


def run_video(command, scratch, renode, mcu, *, frameworks, headers, can, trace, seconds, soc_log,
              boot_chain=False, lcd=False, power=None, recovery=None, follow_reboot=False,
              backlight_path=None):
    guest, audio, audio_preload, renderer, window = compile_video(scratch, headers, native_audio=boot_chain, lcd=lcd)
    ram = scratch / "guest-ram.bin"
    physical_mib = BOOT_RAM_MIB if boot_chain else RAM_MIB
    with ram.open("xb") as backing:
        backing.truncate(physical_mib * 1024 * 1024)
    command[command.index("-machine") + 1] += ",memory-backend=ipkram"
    if not boot_chain:
        command[command.index("-append") + 1] += f" mem={VIDEO_LINUX_MIB}M loglevel=4"
        command[command.index("-smp") + 1] = "2"
    command += ["-object", f"memory-backend-file,id=ipkram,size={physical_mib}M,mem-path={ram},share=on"]
    panel_path = None
    if boot_chain and not lcd:
        panel_path = scratch / "panel-ready"
        panel_path.write_bytes(b"\0")
        command += ["-global", f"ipk-lcdc.panel-ready-file={panel_path}"]
    console = soc_log or scratch / "soc.log"
    with ExitStack() as cleanup:
        log = cleanup.enter_context(console.open("xb"))
        vm = subprocess.Popen(command, stdin=subprocess.PIPE, stdout=log, stderr=subprocess.STDOUT,
                              env=dict(os.environ, TMPDIR=str(scratch)), start_new_session=True)
        cleanup.callback(vm.stdin.close)
        cleanup.callback(stop, vm)
        gpu = None
        boot_offset = 0
        boot_timeout = 300 if recovery or follow_reboot else 25

        def start_renderer():
            nonlocal gpu
            mount_guest_devices(vm, console, guest, audio, audio_preload, boot_offset,
                                boot_timeout=boot_timeout)
            render_command = [renderer, ram, frameworks]
            if lcd:
                render_command.append("--native-lcd")
            elif boot_chain:
                render_command.append("--native-audio")
            gpu = subprocess.Popen(render_command, stdin=subprocess.DEVNULL, start_new_session=True)

        def stop_renderer():
            nonlocal gpu
            if gpu is not None:
                stop(gpu)
                gpu = None

        def suspend_video(*, capture_offset=True):
            nonlocal boot_offset
            stop_renderer()
            if capture_offset:
                boot_offset = console.stat().st_size
            # QEMU is stopped. Drop the old GPU commands, PCM samples and frame.
            with ram.open("r+b") as memory:
                memory.seek(VIDEO_LINUX_MIB * 1024 * 1024)
                memory.write(bytes((RAM_MIB - VIDEO_LINUX_MIB) * 1024 * 1024))
                if lcd:
                    memory.seek((BOOT_RAM_MIB - LCD_VRAM_MIB) * 1024 * 1024)
                    memory.write(bytes(LCD_VRAM_MIB * 1024 * 1024))

        cleanup.callback(stop_renderer)
        start_renderer()
        view = None
        if not lcd:
            view_command = [window, ram, str(FRAMEBUFFER_OFFSET)]
            if backlight_path:
                view_command.append(backlight_path)
            if panel_path:
                if not backlight_path:
                    view_command.append("-")
                view_command.append(panel_path)
            view = subprocess.Popen(view_command, stdin=subprocess.DEVNULL,
                                    start_new_session=True)
            cleanup.callback(stop, view)
        print("Starting original Linux services with the Metal renderer", flush=True)

        def start_services():
            nonlocal boot_offset
            boot_offset = console.stat().st_size
            if boot_chain:
                vm.stdin.write(b"exec /sbin/init\n")
            else:
                vm.stdin.write(b"export LD_PRELOAD=/dev/libipkaudio.so; exec /sbin/init\n")
            vm.stdin.flush()

        def resume_video():
            start_renderer()
            start_services()

        def guest_reboot():
            nonlocal boot_offset
            print("SoC restarted by the guest", flush=True)
            power.execute("stop")
            suspend_video(capture_offset=False)
            power.execute("cont")
            boot_offset = wait_for_console(console, vm, b"Run /bin/sh as init process",
                                           "Restarting the original Linux", boot_offset,
                                           boot_timeout)
            # The bootloader may reset again before reaching this Linux shell.
            power.execute("query-status")
            resume_video()

        bridge_to_vm(scratch, renode, mcu, vm, view, can=can, trace=trace, seconds=seconds,
                     renderer_poll=lambda: gpu.poll() if gpu else None, on_connected=start_services,
                     power=power, update_power=partial(power.update, suspend_video, resume_video) if power else None,
                     on_reset=guest_reboot if follow_reboot else None)
        for name, process in (("QEMU", vm), ("Metal renderer", gpu), ("Display window", view)):
            if process is not None and process.poll() not in (0, None):
                raise RuntimeError(f"{name} exited with status {process.returncode}")
