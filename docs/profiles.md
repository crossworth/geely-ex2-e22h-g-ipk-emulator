# Saved profiles

**English** | [Português (Brasil)](profiles.pt-BR.md)

The Linux app lives in an eMMC **slot**. The MCU boots from a PFlash **bank**.
Each has its own A/B selector.

Run the examples from the repository root after setting `SOC_DUMP`, `MCU_DUMP`
and `RENODE` as described in the [setup guide](setup.md).

## Keep or discard changes

By default, `pair.py` discards writes when you quit. Add `--state DIR` to keep
an eMMC overlay, writable copies of PFlash and DFlash, and the MCU boot bank.
The original dumps remain read-only.

- Open a profile in one process at a time. Keep the original eMMC dump in
  place and reuse the same firmware, starting slot and boot options.
- On subsequent boots, omit `--bank` to follow the MCU's saved bank selection.
  An explicit `--bank` overrides the saved choice for that session.
- To roll back, stop the emulator and reopen a known-good profile. Use a
  fresh directory to start again from the dumps. Back up the entire profile
  while the emulator is stopped.

## Try a saved profile

Create a profile on the first run. Close the emulator with **Ctrl+C** before the second run.

```sh
mkdir -p work
python3 pair.py --dump "$SOC_DUMP" --mcu-dump "$MCU_DUMP" --renode "$RENODE" \
  --boot-chain --slot 2101 --bank A --mali --lcd --can --state work/drive

python3 pair.py --dump "$SOC_DUMP" --mcu-dump "$MCU_DUMP" --renode "$RENODE" \
  --boot-chain --slot 2101 --mali --lcd --can --read-only-state work/drive
```

The second run uses a temporary layer over the saved eMMC and private copies
of the MCU files. The emulator discards both when you quit. Use `--state`
again to save changes. The two options are mutually exclusive.
