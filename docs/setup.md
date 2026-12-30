# Set up the emulator

**English** | [Português (Brasil)](setup.pt-BR.md)

These instructions target macOS on Apple silicon. Run all commands from the repository root.
The standard setup uses the original bootloader, kernel, graphics driver, and cluster app.

## Build QEMU

Install the Xcode command line tools and have Python 3.11 or later, Ninja, pkg-config,
GLib, Pixman, and libfdt available. The launcher also needs `qemu-img` and `qemu-io` on your
`PATH` to create a writable layer over the eMMC dump.

Download the [QEMU 10.0.12 source archive](https://download.qemu.org/qemu-10.0.12.tar.xz).
Pass the archive directly to the build script. This example limits the build to two jobs.

```sh
IPK_BUILD_JOBS=2 ./ark1668e/build.sh "$HOME/Downloads/qemu-10.0.12.tar.xz"
```

The script applies the [ARK1668E device models](../ark1668e/) and builds
`work/ark-qemu/qemu-system-arm`. A stock QEMU build lacks these devices.
If you keep the custom executable elsewhere, pass its path with `--qemu` to
`pair.py` or `ark1668e/boot.py`.
If detection fails, set `IPK_BUILD_PYTHON` to a Python executable or
`IPK_FDT_PREFIX` to the directory containing libfdt's `include/` and `lib/`.

## Set the firmware paths

Use your own dumps. The eMMC image and its bootloader environment must come from the same backup.
Keep the files outside the checkout.

| Directory | Required files |
| --- | --- |
| `SOC_DUMP` | `UserData.BIN` and `UserBin/partitions/bootloaderenv.bin` |
| `MCU_DUMP` | `ipk_pflash.bin` (1 MiB) and `ipk_dflash.bin` (256 KiB) |

Copy [Renode 1.17.1 for macOS ARM64](https://github.com/renode/renode/releases/tag/v1.17.1)
to your Applications folder. Set these paths in the terminal you'll use to start the emulator.

```sh
export SOC_DUMP="$HOME/ipk/emmc"
export MCU_DUMP="$HOME/ipk/mcu"
export RENODE="/Applications/Renode.app/Contents/MacOS/renode"
```

The launchers use `--renode` first, then `RENODE`, then `renode` on `PATH`.
If your MCU files have different names, replace `--mcu-dump "$MCU_DUMP"` with
`--pflash /path/to/program.bin --dflash /path/to/data.bin`.
For timing-sensitive peripheral tests, use the [patched build of Renode](renode.md).

## Check the first boot

[Open the cluster window](../README.md#start-the-cluster) or run this short check without a window or audio.

```sh
python3 pair.py --dump "$SOC_DUMP" --mcu-dump "$MCU_DUMP" --renode "$RENODE" \
  --boot-chain --slot 2101 --bank A --mali --lcd --headless --mute --seconds 15
```

Look for `Welcome to Buildroot` and `[start Display]` on the Linux console.
The launcher prints `UCOM connected to the original MCU` when the UART opens.
When the app reports its version, the launcher prints `Linux app version over UCOM` after checking the frame CRC.
On exit, the UCOM summary should report bytes in both directions.

## Choose a boot mode

| Goal | Options for `pair.py` |
| --- | --- |
| Open the original dashboard | `--boot-chain --mali --lcd --can` |
| Check Linux and UART startup only | `--boot-chain --headless --mute` (the graphics driver stays off) |
| Boot the other tested firmware pair | Replace `--slot 2101 --bank A` with `--slot 1601 --bank B` |
| Keep changes after exit | Add [`--state DIR`](profiles.md) |
| Try a saved profile and discard changes | Add [`--read-only-state DIR`](profiles.md) |
| Set a fixed LCD brightness | Add `--brightness 65` to `--lcd` for 65% |
| Record stereo audio at 48 kHz | Add `--audio-output panel.wav` with `--boot-chain`. Use a new file and omit `--mute` and `--video`. |
| Diagnose a startup issue | Add `--soc-log linux.log --mcu-log mcu.log` with new filenames |

The slot selects the Linux app and the bank selects the MCU image. The two choices are independent.

## Run a single processor

- [`ark1668e/boot.py`](../ark1668e/boot.py) boots the SoC on its own. Pass
  `--dump "$SOC_DUMP" --boot-chain` for the original SPL and U-Boot.
  Direct kernel boot also needs `kernel_b.bin` (2101)
  or `kernel.bin` (1601) in `UserBin/partitions/`.
- The [MCU boot probe](../mcu/README.md#boot-the-original-firmware) runs FreeRTOS without the Linux image.

## Optional graphics bridge

The [graphics and audio bridge](../bridge/) uses Zig and the Arkmicro SDK.
Set `SDK` to the SDK root. Its `buildroot-external/package/libmali/include/`
directory must contain `EGL/egl.h` and `GLES2/gl2.h`.
For host rendering in the paired emulator, replace `--mali` with
`--video --sdk "$SDK" --utm /Applications/UTM.app`. The standard Mali mode needs none of these inputs.

To run just the cluster app on a Debian ARM kernel, [`run.py`](../run.py) uses
`qemu-system-arm` on `PATH`. For 2101, extract the app partition to
`$SOC_DUMP/UserBin/partitions/app_b.bin` and the root filesystem to
`$SOC_DUMP/UserBin/files/rootfs_b/`. For 1601, use `app.bin` and `rootfs/`.
Set `DEBIAN` to a directory with the ARM kernel package named `linux-image-armmp.deb`
and the ARMv7 Mesa packages and their dependencies in `graphics/*.deb`.

```sh
python3 run.py --dump "$SOC_DUMP" --sdk "$SDK" --debian "$DEBIAN" --slot 2101 --output cluster.png
```

Replace `--output cluster.png` with `--live` to open a window.
For VirGL, add `--renderer virgl --utm /Applications/UTM.app` to the live command.
