# YTM32B1ME05 MCU

**English** | [Português (Brasil)](README.pt-BR.md)

Renode runs the cluster's FreeRTOS firmware on an Arm Cortex-M33. You can boot it
and test its peripherals independently of QEMU and the eMMC image.

Run the examples from the repository root. Set `RENODE` to the Renode executable
and `MCU_DUMP` to your flash directory as described in the [setup guide](../docs/setup.md).

## Check the platform

Start with the CRC peripheral. This headless check needs only Renode and the repository.

```sh
./mcu/tests/run.sh crc "$RENODE"
```

Expect `IPK completed CRC`. The [test runner](tests/run.sh) creates a fresh machine
for each case and checks that all cases finish in order. Run it without arguments
to list the suites and their required inputs.

## Boot the original firmware

| File in `$MCU_DUMP` | Size | Contents |
| --- | ---: | --- |
| `ipk_pflash.bin` | 1 MiB | Program flash, bank A followed by bank B |
| `ipk_dflash.bin` | 256 KiB | Data flash, including cluster settings |

```sh
./mcu/tests/run.sh probe "$RENODE" \
  "$MCU_DUMP/ipk_pflash.bin" "$MCU_DUMP/ipk_dflash.bin"
```

The [boot probe](tests/YuntuFirmwareCheck.cs) runs each bank for 500 ms of
virtual time and checks that the CPU reaches the FreeRTOS scheduler. The runner
works on temporary copies. To inspect a single bank, run the probe directly.

```sh
python3 tools/mcu/probe.py --renode "$RENODE" --dump "$MCU_DUMP" \
  --bank A --duration-ms 500 --require-scheduler
```

Look for `Original FreeRTOS scheduler reached`. If your filenames differ,
pass `--pflash` and `--dflash` together in place of `--dump`. The
[launcher](../tools/mcu/probe.py) also accepts optional NVR and chip ID images.

## Choose a regression test

| Suite | Inputs | What it checks |
| --- | --- | --- |
| `rtc` | Renode | RTC alarms, clock sources and repeated wake-ups |
| `dma` | Renode | Transfers, arbitration, counter reloads and interrupts |
| `wake` | Renode and both flash files | Two sleep cycles, FreeRTOS restart, SPI4 and backlight restoration |
| `ucom` | Renode and both flash files | UART framing errors, missed heartbeats and reset recovery |

Use the [patched Renode build](../docs/renode.md) for timing-sensitive checks.

### Python integration tests

Run a single module from the repository root, for example
`python3 -m unittest tools.mcu.test_sram`. The tests use `RENODE` or look for
`renode` on `PATH`. Set `IPK_TEST_RENODE` to select a separate build for Python tests.

Firmware tests skip cases that require dumps until you supply both images.

```sh
export IPK_TEST_PFLASH="$MCU_DUMP/ipk_pflash.bin"
export IPK_TEST_DFLASH="$MCU_DUMP/ipk_dflash.bin"
python3 -m unittest tools.mcu.test_spi_firmware
```

Use `python3 -m unittest discover` to run the full Python suite. Many cases
start a fresh Renode process. The [SoC SPI test](../tools/test_ecspi.py)
uses the local QEMU build or the executable selected by `IPK_TEST_QEMU`.

## Extend the model

The launcher loads `IPK*.cs` and `Yuntu*.cs` from this directory. The
[platform file](ytm32b1me05.repl) maps registers and connects clocks, DMA
requests, interrupts and pins. The [session bridge](../tools/mcu/session.py)
connects LINFlexD4 to the Linux UCOM port. With `pair.py --boot-chain`,
it also connects SPI4 to the SoC.

For a new peripheral, follow [YuntuCRC.cs](YuntuCRC.cs) and its
[C# tests](tests/YuntuCRCTests.cs). Wire the device in the platform file,
then register the test source and case name in [run.sh](tests/run.sh).
The case `CRC` invokes the Monitor command `machine CheckYuntuCRC`.

## Coverage limits

The platform maps all 63 peripheral base addresses in the
[Yuntu device pack](https://doc.ytmicro.com/keil/YTMicro.YTM32B1ME0_DFP.1.4.0.pack).
Of 142 named external interrupts, 140 have a modeled source. The trigger for
`RCU_IRQn` is unknown and `ALIGN_0_IRQn` may be vector table padding.
The STU clock measurement sequence and PPU write protection rules remain unconfirmed.
Some clock transitions, DMA routes, and flash timings still rely on inference.
