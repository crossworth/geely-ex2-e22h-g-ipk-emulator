#!/usr/bin/env python3
import argparse
from hashlib import sha256
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile

if __package__:
    from .firmware import add_firmware_arguments, firmware_arguments, nvr_source_size
else:
    from firmware import add_firmware_arguments, firmware_arguments, nvr_source_size


PROJECT = Path(__file__).resolve().parents[2] / "mcu"
BANK_BYTES = 512 * 1024
OVERSPEED_WARNING = ("banner", "popup")
PERIPHERALS = sorted(path.name for pattern in ("IPK*.cs", "Yuntu*.cs") for path in PROJECT.glob(pattern))


def find_renode(executable=None):
    command = executable if executable is not None else os.environ.get("RENODE") or "renode"
    path = shutil.which(os.path.expanduser(command))
    if path is None:
        raise FileNotFoundError(f"Cannot execute Renode at {command!r}. Pass --renode or set RENODE.")
    return path


def print_renode_capabilities(executable, output):
    print(f"Renode executable {executable}", flush=True)
    capabilities = re.search(r"^IPK_RENODE_CAPABILITIES ([^\r\n]+)", output, re.MULTILINE)
    if capabilities:
        print(f"MCU native capabilities {capabilities[1]}", flush=True)


def write_renode_config(scratch):
    config = scratch / "renode.conf"
    config.write_text(f"[general]\nhistory-path = {scratch / 'history'}\n")
    return config


def flash_profile(backup, state, size, kind, *, source_files):
    if state.is_symlink():
        raise ValueError(f"The persistent {kind} must be a separate file from the backup")
    if not state.exists():
        if backup is None:
            raise ValueError(f"Missing persistent MCU {kind}")
        with tempfile.TemporaryDirectory(dir=state.parent) as tmp:
            staged = Path(tmp) / state.name
            shutil.copyfile(backup, staged)
            staged.replace(state)
    if not state.is_file() or state.stat().st_nlink != 1 or any(state.samefile(path) for path in source_files):
        raise ValueError(f"The persistent {kind} must be a separate file from the backup")
    if size is not None and state.stat().st_size != size:
        raise ValueError(f"Unexpected size for the persistent MCU {kind}")
    return state


def bind_profile_sources(firmware, pflash_state, dflash_state):
    directory = pflash_state.parent
    identity_file = directory / "mcu-sources.json"
    boot_bank = directory / "mcu-boot-bank"
    if identity_file.is_symlink():
        raise ValueError(f"The MCU profile requires its own source metadata file: {identity_file}")
    if not identity_file.exists():
        state_files = (pflash_state, dflash_state, boot_bank)
        if any(path.exists() or path.is_symlink() for path in state_files) or any(directory.glob("mcu-nvr-*.bin")):
            # Once mutable images exist, they cannot establish which original files seeded the profile.
            return

    def digest(path):
        return sha256(path.read_bytes()).hexdigest() if path is not None else None

    nvr_size = nvr_source_size(firmware.nvr_image, firmware.nvr_base)
    nvr = None if nvr_size is None else {
        "base": firmware.nvr_base, "size": nvr_size, "sha256": digest(firmware.nvr_image),
    }
    identity = {
        "format": 1,
        "PFlash": digest(firmware.pflash),
        "DFlash": digest(firmware.dflash),
        "CIM UID": digest(firmware.uid),
        "HCU NVR": digest(firmware.hcu_nvr),
        "EFM NVR": nvr,
    }
    if identity_file.exists():
        saved = json.loads(identity_file.read_text())
        if (not isinstance(saved, dict) or saved.get("format") != identity["format"]
                or saved.keys() != identity.keys()):
            raise ValueError(f"Invalid MCU source metadata: {identity_file}")
        previous_nvr = saved["EFM NVR"]
        has_nvr = any(directory.glob("mcu-nvr-*.bin"))
        if previous_nvr is None and has_nvr:
            raise ValueError("The MCU profile contains an NVR image without a recorded source")
        if nvr is None and isinstance(previous_nvr, dict):
            base = previous_nvr.get("base")
            if type(base) is not int or not 0 <= base <= 0xffffffff:
                raise ValueError(f"Invalid NVR base in MCU source metadata: {identity_file}")
            state = directory / f"mcu-nvr-{base:08x}.bin"
            if not state.is_file() or state.stat().st_size != previous_nvr.get("size"):
                raise ValueError("The MCU profile requires its original --nvr-image and --nvr-base to restore missing NVR")
            identity["EFM NVR"] = previous_nvr
        differences = [key for key in identity if identity[key] != saved[key]]
        if differences:
            raise ValueError(f"The MCU profile uses different firmware inputs: {', '.join(differences)}")
        # reset_script creates PFlash, the boot marker, DFlash and optional NVR in order.
        # An interrupted setup may lack the last files, but cannot leave a gap.
        later_file_exists = has_nvr
        for path in (dflash_state, boot_bank, pflash_state):
            if path.exists() or path.is_symlink():
                later_file_exists = True
            elif later_file_exists:
                raise ValueError(f"Missing persistent MCU profile file: {path}")
        return

    # The paired launcher already holds the profile lock while resolving firmware and opening the engines.
    with tempfile.TemporaryDirectory(dir=directory) as tmp:
        staged = Path(tmp) / identity_file.name
        staged.write_text(json.dumps(identity, indent=2) + "\n")
        staged.replace(identity_file)


def nvr_profile(firmware, directory, *, defer_creation=False):
    backup, base = firmware.nvr_image, firmware.nvr_base
    profiles = list(directory.glob("mcu-nvr-*.bin"))
    if profiles:
        if len(profiles) != 1:
            raise ValueError("Expected a single MCU NVR image in the profile")
        state = profiles[0]
        match = re.fullmatch(r"mcu-nvr-([0-9a-f]{8})\.bin", state.name)
        if match is None:
            raise ValueError("Invalid MCU NVR base address in the profile filename")
        saved_base = int(match[1], 16)
        if base is not None and base != saved_base:
            raise ValueError("The MCU NVR base address differs from the existing profile")
        base = saved_base
    elif backup is not None:
        state = directory / f"mcu-nvr-{base:08x}.bin"
        if defer_creation:
            return state, base
    else:
        return None, None

    size = nvr_source_size(backup, base)
    return flash_profile(backup, state, size, "NVR", source_files=firmware.source_files), base


def platform_script(scratch):
    platform = scratch / "ytm32b1me05.repl"
    platform.symlink_to(PROJECT / platform.name)
    for name in PERIPHERALS:
        (scratch / name).symlink_to(PROJECT / name)
    sources = " ".join(f"@{scratch / name}" for name in PERIPHERALS)
    return f'''mach create "IPK-YTM32B1ME05"
include {sources}
machine LoadPlatformDescription @{platform}
'''


def reset_script(scratch, firmware, bank, dflash_state=None, *, pflash_state=None, adas_scene=False,
                 overspeed_warning=None):
    if bank not in (None, "A", "B"):
        raise ValueError("Expected MCU bank A or B")
    pflash, dflash = firmware.pflash, firmware.dflash
    if pflash.stat().st_size != 2 * BANK_BYTES or dflash.stat().st_size != 256 * 1024:
        raise ValueError("Unexpected size for the MCU PFlash or DFlash dump")
    if firmware.uid is not None and firmware.uid.stat().st_size != 16:
        raise ValueError("The MCU UID dump must contain exactly 16 bytes")
    if firmware.hcu_nvr is not None and firmware.hcu_nvr.stat().st_size != 1024:
        raise ValueError("Unexpected size for the MCU HCU NVR dump")
    nvr_source_size(firmware.nvr_image, firmware.nvr_base)
    seed = adas_scene or overspeed_warning is not None
    if overspeed_warning is not None and overspeed_warning not in OVERSPEED_WARNING:
        raise ValueError("Expected banner or popup for the overspeed warning")
    if seed and dflash_state is not None and (dflash_state.exists() or dflash_state.is_symlink()):
        option = "--adas-scene" if adas_scene else "--overspeed-warning"
        raise ValueError(f"{option} seeds new profiles only. Reopen the profile without configuration options.")
    if (pflash_state is not None and dflash_state is not None
            and pflash_state.parent.resolve() == dflash_state.parent.resolve()):
        bind_profile_sources(firmware, pflash_state, dflash_state)
    load_uid = ""
    if firmware.uid is not None:
        uid = scratch / "cim-uid.bin"
        uid.symlink_to(firmware.uid.resolve())
        load_uid = f'sysbus.cim LoadUID "{uid}"\n'
    program = scratch / "pflash.bin"
    if pflash_state is not None:
        pflash = flash_profile(pflash, pflash_state, 2 * BANK_BYTES, "PFlash", source_files=firmware.source_files)
        boot_bank = pflash.with_name("mcu-boot-bank")
        if boot_bank.is_symlink():
            raise ValueError("The MCU boot bank must be stored in a separate profile file")
        if not boot_bank.exists():
            with tempfile.TemporaryDirectory(dir=boot_bank.parent) as tmp:
                staged = Path(tmp) / boot_bank.name
                staged.write_bytes((bank or "A").encode("ascii"))
                staged.replace(boot_bank)
        if (not boot_bank.is_file() or boot_bank.stat().st_nlink != 1
                or any(boot_bank.samefile(path) for path in firmware.source_files)):
            raise ValueError("The MCU boot bank must be stored in a separate profile file")
        if boot_bank.read_bytes() not in (b"A", b"B"):
            raise ValueError("Invalid MCU boot bank in the profile")
        selection = scratch / boot_bank.name
        selection.symlink_to(boot_bank.resolve())
    program.symlink_to(pflash.resolve())
    initialize = ""
    session_dflash = scratch / "dflash.bin"
    if seed:
        source = scratch / "original-dflash.bin"
        source.symlink_to(dflash.resolve())
        if dflash_state is not None:
            directory = scratch / "dflash-profile"
            directory.symlink_to(dflash_state.parent.resolve(), target_is_directory=True)
            session_dflash = directory / dflash_state.name
        initialize = (f'machine SeedIPKDFlash "{source}" "{session_dflash}" '
                      f'{str(adas_scene).lower()} "{overspeed_warning or "default"}"\n')
    else:
        if dflash_state is not None:
            dflash = flash_profile(dflash, dflash_state, 256 * 1024, "DFlash", source_files=firmware.source_files)
        session_dflash.symlink_to(dflash.resolve())
    if pflash_state is not None and dflash_state is not None:
        load_flash = f'sysbus.efm LoadFlashProfile "{program}" "{session_dflash}" "{selection}" "{bank or "auto"}"'
    else:
        if pflash_state is not None:
            load_flash = f'sysbus.efm LoadProgramFlashProfile "{program}" "{selection}" "{bank or "auto"}"'
        else:
            load_flash = f'sysbus.efm LoadProgramFlash "{program}" {str(bank == "B").lower()} false'
        load_flash += f'\nsysbus.efm LoadDataFlash "{session_dflash}" {str(dflash_state is not None).lower()}'
    load_nvr = ""
    if firmware.hcu_nvr is not None:
        nvr = scratch / "hcu-nvr.bin"
        nvr.symlink_to(firmware.hcu_nvr.resolve())
        load_nvr = f'sysbus.efm LoadHcuNvr "{nvr}"\n'
    nvr_image, nvr_base = firmware.nvr_image, firmware.nvr_base
    load_nvr_command = "LoadNvrReadImage"
    if pflash_state is not None:
        nvr_image, nvr_base = nvr_profile(firmware, pflash_state.parent, defer_creation=seed)
        load_nvr_command = "LoadNvrState"
    if nvr_image is not None:
        nvr = scratch / "efm-nvr.bin"
        if seed and pflash_state is not None and not nvr_image.exists():
            # A failed F101 check must not leave an NVR file after a missing DFlash.
            source = scratch / "original-nvr.bin"
            source.symlink_to(firmware.nvr_image.resolve())
            directory = scratch / "nvr-profile"
            directory.symlink_to(nvr_image.parent.resolve(), target_is_directory=True)
            nvr = directory / nvr_image.name
            initialize += f'machine SeedIPKNVR "{source}" "{nvr}"\n'
        else:
            nvr.symlink_to(nvr_image.resolve())
        load_nvr += f'sysbus.efm {load_nvr_command} "{nvr}" {nvr_base:#x}\n'
    return platform_script(scratch) + f'''{initialize}{load_flash}
{load_nvr}{load_uid}cpu VectorTableOffset 0x00000000
'''


def main():
    parser = argparse.ArgumentParser(description="Run the original IPK MCU reset in Renode.")
    parser.add_argument("--bank", choices=("A", "B"), default="A")
    add_firmware_arguments(parser, directory_option="--dump")
    parser.add_argument("--duration-ms", type=int, default=10, help="virtual time to run (default: 10)")
    parser.add_argument("--require-scheduler", action="store_true",
                        help="fail unless the original firmware reaches the FreeRTOS scheduler")
    parser.add_argument("--benchmark", action="store_true", help="measure wall time of the virtual run")
    parser.add_argument("--log", type=Path, help="save the full Renode output to a new file")
    args = parser.parse_args()
    if not 1 <= args.duration_ms <= 0xffffffff:
        parser.error("--duration-ms must be a positive 32-bit integer")
    firmware = firmware_arguments(parser, args, directory_option="--dump")

    try:
        renode = find_renode(args.renode)
        with tempfile.TemporaryDirectory(prefix="ipk-mcu-", dir="/tmp") as directory:
            scratch = Path(directory)
            script = scratch / "reset.resc"
            probe = scratch / "YuntuFirmwareCheck.cs"
            probe.symlink_to(PROJECT / "tests" / probe.name)
            options = f"{args.bank == 'B'} {args.duration_ms} {args.require_scheduler} {args.benchmark}".lower()
            script.write_text(reset_script(scratch, firmware, args.bank) + f'''cpu GetRuntimeCapabilities
include @{probe}
machine CheckYuntuBootProbe {options}
echo "IPK completed BootProbe"
quit
''')
            result = subprocess.run([renode, "--plain", "--disable-gui", "--console",
                                     "--config", write_renode_config(scratch), script],
                                    stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                                    stderr=subprocess.STDOUT, text=True, timeout=30 + args.duration_ms / 100)
            if args.log:
                with args.log.open("x") as log:
                    log.write(result.stdout)
            lines = result.stdout.splitlines()
            summary = [line.removeprefix("IPK_BOOT ") for line in lines if line.startswith("IPK_BOOT ")]
            if (result.returncode or "IPK completed BootProbe" not in lines
                    or "There was an error executing" in result.stdout
                    or not any(line.startswith(f"Bank {args.bank} reset PC=") for line in summary)
                    or not any(line.startswith(f"After {args.duration_ms} ms of simulated time, PC=") for line in summary)):
                raise ValueError("Renode did not complete the boot probe.\n" + result.stdout[-4000:])
            if args.require_scheduler and "Original FreeRTOS scheduler reached" not in summary:
                raise ValueError(f"Original FreeRTOS scheduler was not reached on bank {args.bank} "
                                 f"within {args.duration_ms} ms of simulated time.")
            if args.benchmark and not any(line.startswith("Wall time ") for line in summary):
                raise ValueError("Renode did not report the run time.\n" + result.stdout[-4000:])
            print_renode_capabilities(renode, result.stdout)
            print(*summary, sep="\n")
            unmodeled = set(re.findall(r"non existing peripheral at (0x[0-9a-fA-F]+)", result.stdout))
            print(f"Unmodeled peripheral register addresses accessed: {len(unmodeled)}")
            if args.log:
                print(f"Renode log saved to {args.log}")
    except (OSError, ValueError, subprocess.SubprocessError) as error:
        parser.exit(1, f"{error}\n")


if __name__ == "__main__":
    main()
