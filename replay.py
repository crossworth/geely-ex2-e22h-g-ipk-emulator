#!/usr/bin/env python3
import argparse
from datetime import datetime
import errno
import math
from pathlib import Path
import re
import socket
import time


VHAL_BATCH = re.compile(
    r"^(\d\d-\d\d \d\d:\d\d:\d\d\.\d{1,6})\s+.*GetMcuData.*"
    r"cmdsmd=0x1001, DATA=0x\[([0-9a-fA-F \t]+)\]"
)
# The panel regenerates these CAN0 messages from its original firmware.
PANEL_TX = {0x26D, 0x2C5, 0x2C6, 0x3F0, 0x3F1, 0x3F6, 0x3F7, 0x402, 0x729}


def read_batches(log):
    for number, line in enumerate(log, 1):
        match = VHAL_BATCH.search(line)
        if not match:
            continue
        stamp = datetime.strptime("2000-" + match[1], "%Y-%m-%d %H:%M:%S.%f")
        data = bytes.fromhex(match[2])
        if not data:
            raise ValueError(f"Empty CAN batch at line {number}")
        frames = []
        offset = 1
        for _ in range(data[0] & 0x7F):
            header = data[offset:offset + 8]
            if len(header) != 8 or offset + 8 + header[3] > len(data):
                raise ValueError(f"Incomplete CAN batch at line {number}")
            frame_id = int.from_bytes(header[:2], "little")
            end = offset + 8 + header[3]
            if header[2] == 0 and header[3] <= 8 and frame_id <= 0x7FF and frame_id not in PANEL_TX:
                payload = data[offset + 8:end].hex()
                frames.append(f"{frame_id:03X}#{payload}".encode("ascii"))
            offset = end
        if offset != len(data):
            raise ValueError(f"Unexpected trailing data in CAN batch at line {number}")
        yield stamp, frames


def replay(client, endpoint, batches, skip, duration):
    first = None
    wall_start = None
    sent = 0
    for stamp, frames in batches:
        if first is None:
            first = stamp
        offset = (stamp - first).total_seconds() - skip
        if offset < 0:
            continue
        if duration is not None and offset >= duration:
            break
        if wall_start is None:
            wall_start = time.monotonic() - offset
        delay = wall_start + offset - time.monotonic()
        if delay > 0:
            time.sleep(delay)
        for frame in frames:
            send_frame(client, endpoint, frame)
            sent += 1
    return sent


def send_frame(client, endpoint, frame):
    deadline = time.monotonic() + client.gettimeout()
    while True:
        try:
            client.sendto(frame, str(endpoint))
            return
        except OSError as error:
            if error.errno != errno.ENOBUFS or time.monotonic() >= deadline:
                raise
            time.sleep(0.001)


def main():
    parser = argparse.ArgumentParser(description="Replay classic CAN0 frames from a retained IHU629G VHAL log.")
    parser.add_argument("socket", type=Path, help="IPK CAN0 socket printed by the emulator")
    parser.add_argument("log", type=Path, help="Android main_log or sys_log containing GetMcuData batches")
    parser.add_argument("--skip", type=float, default=0, help="seconds to skip from the first captured batch")
    parser.add_argument("--seconds", type=float, help="maximum duration of the captured segment")
    args = parser.parse_args()
    if not math.isfinite(args.skip) or args.skip < 0:
        parser.error("--skip must be finite and nonnegative")
    if args.seconds is not None and (not math.isfinite(args.seconds) or args.seconds <= 0):
        parser.error("--seconds must be finite and positive")
    try:
        with args.log.open(encoding="utf-8", errors="replace") as log:
            with socket.socket(socket.AF_UNIX, socket.SOCK_DGRAM) as client:
                client.settimeout(3)
                sent = replay(client, args.socket, read_batches(log), args.skip, args.seconds)
        if not sent:
            raise ValueError("No classical CAN0 frames in the requested segment")
        print(f"Replayed {sent} virtual CAN0 frames")
    except KeyboardInterrupt:
        parser.exit(130)
    except (OSError, ValueError) as error:
        parser.exit(1, f"{error}\n")


if __name__ == "__main__":
    main()
