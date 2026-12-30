# Geely EX2 (E22H-G) IPK Emulator

**English** | [Português (Brasil)](README.pt-BR.md)

Run the Geely EX2’s digital instrument cluster (IPK) on your Mac with the original firmware.
Simulate vehicle signals, replay a drive, or record cluster audio without connecting to the car.

![Geely EX2 instrument cluster running in QEMU at 88 km/h in Sport mode with adaptive cruise control set to 90 km/h](docs/images/geely-ex2-ipk.png)

[Setup](docs/setup.md) · [Dashboard controls](docs/controls.md) · [Profiles](docs/profiles.md) · [MCU development](mcu/README.md)

## Which EX2 do I have?

This emulator targets the **E22H-G**, which uses the **IHU629G** head unit running **Android 9**.
Both the E22H-G and E22H-GP come in Pro and Max trims. To identify yours, look up your head unit
and Android version in the [EX2 variants and project codes table](https://pedro.dev.br/posts/geely-ex2-variants/#variants-and-project-codes).

## Start the cluster

You'll need an Apple silicon Mac and your own eMMC and MCU dumps.
Follow the [setup guide](docs/setup.md) once to build QEMU, install Renode, and set the paths below.

```sh
python3 pair.py --dump "$SOC_DUMP" --mcu-dump "$MCU_DUMP" --renode "$RENODE" \
  --boot-chain --slot 2101 --bank A --mali --lcd --can
```

The dashboard opens in a 1920 × 480 window. Missing vehicle signals can trigger warnings.
Press **Ctrl+C** to stop. By default, writes are temporary and your dumps stay untouched.

## Try a drive

Open a second terminal in the repository root. Run `read -r CAN0`, paste the path printed after
`IPK CAN0 socket`, and press Enter. Then send a few vehicle signals.

```sh
python3 control.py "$CAN0" --vehicle-can --period-ms 40 \
  --gear D --speed 73 --battery 74 --range 243 --power 31
```

The 2101 firmware shows **D**, **76 km/h**, and **243 km** of range. Press **Ctrl+C** in the second terminal to stop sending frames.

## How it works

[QEMU](ark1668e/) emulates the ARK1668E processor and boots Linux from the eMMC image.
[Renode](mcu/) runs the original FreeRTOS firmware on the YTM32B1ME05 microcontroller.
[`pair.py`](pair.py) connects them over virtual UART and SPI links so the cluster app responds to the MCU.

For a closer look at the hardware and firmware, read [Inside the Geely EX2 instrument cluster](https://pedro.dev.br/posts/geely-ex2-ipk/).

The QEMU device models retain their individual license notices. See [GPLv2](ark1668e/COPYING) and the [Renode FlexCAN license](mcu/renode-flexcan.LICENSE).
