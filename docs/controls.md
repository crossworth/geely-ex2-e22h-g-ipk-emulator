# Drive the virtual cluster

**English** | [Português (Brasil)](controls.pt-BR.md)

[Start the emulator](../README.md) with `--can` and wait for the dashboard to appear. Open a second terminal at the repository root. Run the following command, paste the path printed after `IPK CAN0 socket`, and press Enter.

```sh
read -r CAN0
```

Each session creates new sockets. CAN0 carries vehicle signals. CAN1 carries media and phone messages from the head unit.

## Show speed, range and power

```sh
python3 control.py "$CAN0" --vehicle-can --period-ms 40 \
  --gear D --speed 73 --battery 74 --range 243 --power 31
```

The MCU processes the inputs before the cluster draws them. Builds 2101/A and 1601/B display **76 km/h** for a 73 km/h input. Some warnings stay on because this example sends only a subset of the vehicle's signals.

Press **Ctrl+C** in the second terminal to stop sending frames. The emulator keeps running. The firmware times out missing signals, so stop the previous sender before trying a different scenario.

| To try | Change the command above |
| --- | --- |
| Regenerative braking | Replace `--power 31` with `--power -12` |
| Low battery | Set `--battery 8 --range 16` |
| Hazard lights | Add `--turn both --blink-turn` |
| Unavailable speed reading | Set `--speed unknown` |

## Pace inputs with the MCU

By default, `control.py` uses the Mac's clock. The turn signal changes every 500 ms,
independently of the frame repeat interval. For a slow simulation, start `pair.py`
with `--can --trace-can drive-can` and use the live CAN0 log as a clock.

```sh
python3 control.py "$CAN0" --vehicle-can --gear P --speed 0 --turn both \
  --blink-turn --can-clock drive-can/can0.log
```

The controller waits for the first timestamp, pauses if the MCU stops transmitting,
and skips missed intervals. Use a new trace directory for each session.

## Navigate the dashboard

Keep the cluster in Park at 0 km/h with these two raw CAN frames. The first sets the gear and the second sets speed.

```sh
python3 control.py "$CAN0" --period-ms 40 \
  --can-frame '165#0001000000000000' --can-frame '125#0000000000000000'
```

In a third terminal, set `CAN0` to the same path. Use `ok` to dismiss a warning, then `right` or `left` to switch pages. Each command sends a key press and release.

```sh
python3 control.py "$CAN0" --key ok
python3 control.py "$CAN0" --key right
```

After a cold boot, you can set the dashboard clock to your Mac's local time.

```sh
python3 control.py "$CAN0" --clock "$(date +%Y-%m-%dT%H:%M:%S)"
```

## Adjust the backlight

The MCU controls brightness by default. To hold it constant, add `--brightness 0`
through `--brightness 100` to `pair.py --lcd`. Omit this option for the CAN test below.

Send the exterior lighting state and the head unit's brightness setting together.

```sh
python3 control.py "$CAN0" --period-ms 40 \
  --can-frame '1F0#0008000000000000' --can-frame '2A4#0000000048000000'
```

This selects level 9. For level 1, replace the second frame with `2A4#0000000008000000`.
For daytime brightness, replace the first frame with `1F0#0000000000000000`.

## Replay a drive

Stop any repeating inputs first. Set `VHAL_LOG` to the path of an IHU629G Android `main_log` or `sys_log` containing `GetMcuData` batches. This example plays 16 seconds starting at the first batch.

```sh
python3 replay.py "$CAN0" "$VHAL_LOG" --seconds 16
```

Use `--skip` to start later, in seconds. The replay follows the log timestamps and skips IDs the cluster transmits itself.

## Reset the MCU

A power-on reset clears SRAM and resets the clock. Let any flash write finish first. Run `read -r GPIO`, paste the separate `IPK GPIO socket` path and press Enter. Then request the reset.

```sh
python3 control.py "$GPIO" --mcu-reset por
```

To stop the entire session, press **Ctrl+C** in the terminal running `pair.py`. For more inputs, including doors, charging and CAN FD, run `python3 control.py --help`.
