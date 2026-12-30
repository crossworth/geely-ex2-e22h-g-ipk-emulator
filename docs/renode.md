# Build Renode for MCU development

**English** | [Português (Brasil)](renode.pt-BR.md)

The standard Renode app can boot the cluster. Use this build for flash programming,
instruction timing, and Cortex-M debug tests. It adds the [MCU patches](../mcu/renode/)
to a separate copy of the app.

## Inputs

Use macOS on Apple silicon with CMake, Ninja, the .NET 11 SDK, and the Xcode command line tools.
Download these matching revisions and keep the two source archives compressed.

| Component | Revision |
| --- | --- |
| [Renode portable for macOS ARM64](https://github.com/renode/renode/releases/tag/v1.17.1) | 1.17.1, November 23, 2026 ([`e91f8232b`](https://github.com/renode/renode/tree/e91f8232b77f0b73d8f0804da6d2b231be4af046)) |
| [Renode Infrastructure](https://github.com/renode/renode-infrastructure/archive/137582ff0564c25f0bf3ea24870018c87a66f88c.tar.gz) | `137582ff` |
| [TLib](https://github.com/antmicro/tlib/archive/c04522a9c886ba743c77a86b0c879103a2ef46d0.tar.gz) | `c04522a9` |

## Build and check

Run from the repository root. Adjust the download paths to match your files.

```sh
./mcu/renode/build.sh /Applications/Renode.app \
  "$HOME/Downloads/renode-infrastructure-137582ff0564c25f0bf3ea24870018c87a66f88c.tar.gz" \
  "$HOME/Downloads/tlib-c04522a9c886ba743c77a86b0c879103a2ef46d0.tar.gz" \
  "$PWD/work/Renode.app"
```

The script checks the original `Infrastructure.dll` against the expected build,
applies the patches in order, and compiles the ARM-M translator with two build jobs.
Choose an unused output path to keep existing installations intact.

```sh
export RENODE="$PWD/work/Renode.app/Contents/MacOS/renode"
./mcu/tests/run.sh crc "$RENODE"
```

Expect `IPK completed CRC`. Pass `--renode "$RENODE"` to `pair.py` or the
[MCU boot probe](../mcu/README.md#boot-the-original-firmware).
The launcher reports `flash_write_traps=1` when it finds the patched translator.
