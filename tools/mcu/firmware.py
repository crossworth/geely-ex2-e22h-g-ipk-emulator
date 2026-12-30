from dataclasses import dataclass
from pathlib import Path
from typing import Optional


@dataclass(frozen=True)
class FirmwareImages:
    pflash: Path
    dflash: Path
    hcu_nvr: Optional[Path] = None
    nvr_image: Optional[Path] = None
    nvr_base: Optional[int] = None
    uid: Optional[Path] = None

    @property
    def source_files(self):
        return tuple(path for path in (self.pflash, self.dflash, self.hcu_nvr, self.nvr_image, self.uid)
                     if path is not None)


def nvr_source_size(image, base):
    if image is None:
        return None
    size = image.stat().st_size
    if (base is None or size == 0 or base % 8 != 0 or size % 8 != 0
            or base < 0x10000000 or base + size > 0x11040400):
        raise ValueError("The NVR image must cover aligned 8-byte phrases in the NVR address range")
    return size


def add_firmware_arguments(parser, *, directory_option="--mcu-dump"):
    group = parser.add_argument_group("MCU")
    group.add_argument("--renode", help="Renode executable (default: RENODE or renode on PATH)")
    group.add_argument(directory_option, dest="mcu_dump", type=Path,
                       help="directory containing ipk_pflash.bin and ipk_dflash.bin")
    group.add_argument("--pflash", type=Path, help="original MCU PFlash image (1 MiB, banks A then B)")
    group.add_argument("--dflash", type=Path, help="original MCU DFlash image (256 KiB)")
    group.add_argument("--hcu-nvr", type=Path, help="optional HCU NVR image")
    group.add_argument("--nvr-image", type=Path, help="optional EFM NVR image, loaded into the emulator without modifying the file")
    group.add_argument("--nvr-base", type=lambda value: int(value, 0),
                       help="MCU address of the first byte in --nvr-image, e.g. 0x100103f8")
    group.add_argument("--mcu-uid", type=Path, help="optional 16-byte image of CIM.UID0 through CIM.UID3")


def firmware_arguments(parser, args, *, required=True, directory_option="--mcu-dump"):
    if not required and all(value is None for value in
                            (args.mcu_dump, args.pflash, args.dflash, args.hcu_nvr, args.nvr_image, args.nvr_base,
                             args.mcu_uid)):
        return None

    pflash, dflash, hcu_nvr = args.pflash, args.dflash, args.hcu_nvr
    if args.mcu_dump is not None:
        if pflash is not None or dflash is not None:
            parser.error(f"{directory_option} cannot be combined with --pflash or --dflash")
        pflash = args.mcu_dump / "ipk_pflash.bin"
        dflash = args.mcu_dump / "ipk_dflash.bin"
        conventional_hcu_nvr = args.mcu_dump / "ipk_hcu_nvr.bin"
        if hcu_nvr is None and conventional_hcu_nvr.exists():
            hcu_nvr = conventional_hcu_nvr
    if pflash is None or dflash is None:
        parser.error(f"MCU firmware requires --pflash and --dflash or {directory_option}")
    if (args.nvr_image is None) != (args.nvr_base is None):
        parser.error("--nvr-image and --nvr-base must be provided together")
    if args.nvr_base is not None and not 0 <= args.nvr_base <= 0xffffffff:
        parser.error("--nvr-base must be a 32-bit unsigned address")
    for image in (pflash, dflash, hcu_nvr, args.nvr_image, args.mcu_uid):
        if image is not None and not image.is_file():
            parser.error(f"Missing MCU firmware file: {image}")
    if args.mcu_uid is not None and args.mcu_uid.stat().st_size != 16:
        parser.error("--mcu-uid must contain exactly 16 bytes")
    try:
        nvr_source_size(args.nvr_image, args.nvr_base)
    except (OSError, ValueError) as error:
        parser.error(str(error))
    return FirmwareImages(pflash, dflash, hcu_nvr, args.nvr_image, args.nvr_base, uid=args.mcu_uid)
