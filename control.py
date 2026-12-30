#!/usr/bin/env python3
import argparse
from contextlib import nullcontext
from datetime import datetime
from functools import partial
from io import SEEK_END
from pathlib import Path
import re
import socket
import time

CAN_FRAME = re.compile(
    rb"(?:[0-7][0-9a-fA-F]{2}|[01][0-9a-fA-F]{7})#"
    rb"(?:(?:[0-9a-fA-F]{2}){0,8}|[Rr][0-8]?|(?:[0-9a-fA-F]{16}|[Rr]8)_[9a-fA-F]"
    rb"|#[0-7](?P<fd_payload>(?:[0-9a-fA-F]{2}){0,64}))"
)
CAN_FD_LENGTHS = {*range(9), 12, 16, 20, 24, 32, 48, 64}
ADC_INPUT = 6
ADC_PAD_INPUT = 8
MCU_RESET_INPUT = 9
MCU_VDD_INPUT = 10
MCU_RESET = {"por": 0, "lvd": 1}
GPIO_LEVELS = {"LOW": 0, "HIGH": 1, "RELEASE": 2}
TURN = {"off": 0, "left": 1, "right": 2, "both": 3}
LIGHT_FRAME_TIMEOUT_MS = 250
TURN_HALF_PERIOD_US = 500_000
CAN_TIMESTAMP = re.compile(rb"^\((\d+)\.(\d{6})\) ", re.MULTILINE)
GEAR = {"P": 1, "R": 2, "N": 3, "D": 4}
DRIVE_MODE = {"comfort": 0, "eco": 1, "sport": 2}
DOOR_BITS = {
    "front-left": (0x285, 4, 0x01), "rear-left": (0x285, 4, 0x02),
    "front-right": (0x286, 4, 0x01), "rear-right": (0x286, 4, 0x02),
    "hood": (0x284, 1, 0x01), "tailgate": (0x284, 1, 0x04),
}
REAR_BELT_BITS = {"left": (1, 0x04), "center": (1, 0x08), "right": (0, 0x08)}
ITPMS_STATUS = {"normal": 0, "fault": 1, "low": 2, "flashing": 3}
INDICATOR_STATE = {"off": 0, "on": 1}
UNCHANGED = -1000
UNKNOWN = -1001
CHARGE_SCREEN = {"off": 0, "ac": 1, "dc": 1, "complete": 2, "scheduled": 6}
CHARGE_TIME_STATE = {"over-24h": 1441, "calculating": 1800, "finishing": 0}
ADAS_ROAD = {"straight": 0, "curve": 64, "mirror": 62}
ADAS_LANE = {"solid": 1, "dashed": 2}
ADAS_LANE_COLOR = {"faint": 0, "white": 1, "blue": 2, "red": 3}
ADAS_TARGET = {"car": 1, "pedestrian": 2, "bicycle": 3, "truck": 5}
# Each code selects its tier regardless of the preceding hysteresis state.
ADAS_DISTANCE = {"near": 20, "medium": 55, "far": 100}
ADAS_TARGET_COLOR = {"gray": 0, "blue": 1, "orange": 2, "red": 3}
CLOCK_FRAMES = 4
CLOCK_SPACING = 0.1
KEY_SHIFT = {"right": 0, "left": 2, "up": 4, "down": 6, "ok": 8}
KEY_INTERVAL = 0.04
KEY_TAP_FRAMES = 6
KEY_HOLD_FRAMES = 20
MEDIA_SOURCE = {"usb": 2, "local": 3, "bluetooth": 5, "aux": 6, "other": 7, "online": 9}
MEDIA_STATUS = {"playing": 1, "paused": 2}
MEDIA_BLANK = b" \0"
CALL_STATE = {"incoming": 1, "outgoing": 3, "active": 2, "ended": 0}
MAX_CALL_SECONDS = 128 * 3600 - 1
PRIVATE_CAN_INTERVAL = 0.024
VIRTUAL_MOTOR_RPM = 3000
MOTOR_RPM_OFFSET = 12000
MOTOR_TORQUE_OFFSET = 20000
POWER_PRODUCT_DIVISOR = 9550


def reading(label, minimum, maximum):
    def parse(value):
        if value == "unknown":
            return UNKNOWN
        try:
            number = int(value)
            if minimum <= number <= maximum:
                return number
        except ValueError:
            pass
        raise argparse.ArgumentTypeError(f"{label} must be {minimum} to {maximum} or unknown")
    return parse


def positions(names, empty):
    def parse(value):
        if value == empty:
            return set()
        selected = set(value.split(","))
        if selected <= names.keys():
            return selected
        raise argparse.ArgumentTypeError(f"use {empty} or a comma-separated list of {', '.join(names)}")
    return parse


def minutes_of_day(value):
    if not re.fullmatch(r"[0-9]{2}:[0-9]{2}", value):
        raise argparse.ArgumentTypeError("use HH:MM in 24-hour time")
    hour, minute = map(int, value.split(":"))
    if hour > 23 or minute > 59:
        raise argparse.ArgumentTypeError("use a time between 00:00 and 23:59")
    return 60 * hour + minute


def tenths(value):
    if not re.fullmatch(r"[0-9]{1,4}(?:\.[0-9])?", value):
        raise argparse.ArgumentTypeError("use a nonnegative number with up to one decimal place")
    whole, _, fraction = value.partition(".")
    return int(whole) * 10 + int(fraction or "0")


def can_frame_input(value):
    frame = value.encode("ascii", errors="replace")
    match = CAN_FRAME.fullmatch(frame)
    if match is None:
        raise argparse.ArgumentTypeError(
            "use a three- or eight-digit CAN ID with #DATA, #R[0-8], or ##<flags><data> with flags 0-7. "
            "An eight-byte classic frame or R8 can end in _9 through _F"
        )
    fd_payload = match["fd_payload"]
    if fd_payload is not None and len(fd_payload) // 2 not in CAN_FD_LENGTHS:
        raise argparse.ArgumentTypeError("CAN FD payload must be 0-8, 12, 16, 20, 24, 32, 48, or 64 bytes")
    return frame


def can_frame(frame_id, fields):
    data = bytearray(8)
    for index, value in fields.items():
        data[index] = value
    return f"{frame_id:03X}#{data.hex()}".encode("ascii")


def lighting_frame(turn, high_beam, rear_fog):
    arrows = (turn & 1) | ((turn & 2) << 2)
    lamps = (int(bool(high_beam)) << 2) | (int(bool(rear_fog)) << 7)
    return can_frame(0x1F0, {0: arrows, 1: lamps})


def body_frames(args):
    frames = []
    if args.doors is not None:
        doors = {0x285: {}, 0x286: {}, 0x284: {}}
        for name in args.doors:
            frame_id, index, mask = DOOR_BITS[name]
            fields = doors[frame_id]
            fields[index] = fields.get(index, 0) | mask
        frames.extend(can_frame(frame_id, fields) for frame_id, fields in doors.items())
    if args.dow_left is not None or args.dow_right is not None:
        warning = ((args.dow_left or 0) << 2) | ((args.dow_right or 0) << 4)
        frames.append(can_frame(0x2E4, {2: warning}))
    if any(value is not None for value in (args.driver_belt, args.passenger_belt, args.rear_belt_warnings)):
        front = int(args.driver_belt == "warning")
        if args.passenger_belt in ("normal", "warning"):
            front |= 0x04
        if args.passenger_belt == "warning":
            front |= 0x02
        belts = {0: front, 1: 0}
        for name in args.rear_belt_warnings or ():
            index, mask = REAR_BELT_BITS[name]
            belts[index] |= mask
        frames.append(can_frame(0x380, belts))
    return frames


def telltale_frames(args):
    frames = []
    if args.itpms is not None:
        frames.append(can_frame(0x1EB, {1: ITPMS_STATUS[args.itpms] << 2}))
    if args.avas_off_indicator is not None:
        frames.append(can_frame(0x2B2, {0: INDICATOR_STATE[args.avas_off_indicator]}))
    return frames


def battery_frame(percent):
    soc = percent * 10
    return can_frame(0x17A, {4: soc >> 4, 5: (soc & 0xf) << 4})


def range_frames(km):
    distance = 1000 if km == UNKNOWN else km
    fields = {0: distance >> 4, 1: (distance & 0xf) << 4}
    # The MCU selects its DTE source according to the vehicle state.
    return [can_frame(frame_id, fields) for frame_id in (0x214, 0x315)]


def motor_power_frame(kw):
    if kw == UNKNOWN:
        return can_frame(0x0A8, dict.fromkeys((1, 2, 3, 4), 0xff))
    # Supply a synthetic RPM/torque pair. The MCU computes and filters the power.
    rpm = MOTOR_RPM_OFFSET + VIRTUAL_MOTOR_RPM
    torque = (abs(kw) * 10 * POWER_PRODUCT_DIVISOR + VIRTUAL_MOTOR_RPM - 1) // VIRTUAL_MOTOR_RPM
    torque = MOTOR_TORQUE_OFFSET + (-torque if kw < 0 else torque)
    return can_frame(0x0A8, {1: rpm >> 8, 2: rpm & 0xff,
                             3: torque >> 8, 4: torque & 0xff})


def vehicle_controls(args, parser):
    frames = []
    if args.drive_mode is not None:
        frames.append(can_frame(0x283, {2: DRIVE_MODE[args.drive_mode]}))
    if not args.vehicle_can:
        return frames
    if args.gear is not None:
        frames.append(can_frame(0x165, {1: GEAR[args.gear]}))
    if args.speed is not None:
        if args.speed == UNKNOWN:
            frames.append(can_frame(0x125, {1: 0xff, 2: 0xf8}))
        else:
            speed = (args.speed * 160 + 4) // 9
            frames.append(can_frame(0x125, {1: speed >> 5, 2: (speed & 0x1f) << 3}))
    if args.charge is None:
        if args.battery == UNKNOWN:
            parser.error("--battery with --vehicle-can expects a percentage")
        if args.battery is not None:
            frames.append(battery_frame(args.battery))
        if args.range is not None:
            frames.extend(range_frames(args.range))
    if args.power is not None:
        frames.append(motor_power_frame(args.power))
    return frames


def can_text(value):
    try:
        encoded = value.encode("utf-16le")
    except UnicodeEncodeError as error:
        raise argparse.ArgumentTypeError("use valid Unicode text") from error
    return clip_can_text(encoded, 31)


def clip_can_text(text, limit):
    # Keep a UTF-16 surrogate pair together when applying the IHU length limit.
    return text[:2 * limit].decode("utf-16le", errors="ignore").encode("utf-16le")


def can_text_frames(frame_id, header, text):
    first_bytes = 8 - len(header)
    first = header + text[:first_bytes]
    frames = [can_frame(frame_id, dict(enumerate(first)))]
    if len(text) <= first_bytes:
        return frames
    checksum = sum(first)
    for sequence, offset in enumerate(range(first_bytes, len(text) + 1, 7), 1):
        packet = bytes((sequence << 4,)) + text[offset:offset + 7]
        checksum += sum(packet)
        if len(packet) < 8:
            packet += bytes((checksum & 0xff,))
        frames.append(can_frame(frame_id, dict(enumerate(packet))))
    return frames


def fm_frequency(value):
    if re.fullmatch(r"[0-9]{2,3}(?:\.[0-9]{1,2})?", value):
        whole, _, fraction = value.partition(".")
        frequency = int(whole) * 100 + int(fraction.ljust(2, "0"))
        if 8750 <= frequency <= 10800:
            return frequency
    raise argparse.ArgumentTypeError("use 87.50 to 108.00 MHz with at most two decimal places")


def media_frames(args, parser):
    text = args.media_title is not None or args.media_artist is not None
    radio = args.radio_am is not None or args.radio_fm is not None
    if radio and text:
        parser.error("select music metadata or a radio frequency")
    if args.media_source is not None and not text:
        parser.error("--media-source requires --media-title or --media-artist")
    if args.media_volume is not None and args.media_status is None:
        parser.error("--media-volume requires --media-status")

    frames = []
    if text:
        fields = [args.media_title or MEDIA_BLANK, args.media_artist or MEDIA_BLANK, MEDIA_BLANK]
        if sum(map(len, fields)) > 108:
            fields = [clip_can_text(field, 18) for field in fields]
        source = MEDIA_SOURCE[args.media_source or "bluetooth"]
        for field, data in enumerate(fields):
            header = bytes((source, (len(data) // 2 << 3) | (field << 1)))
            frames.extend(can_text_frames(0xF1, header, data))
    if radio:
        am = args.radio_am
        if am is not None and not 522 <= am <= 1728:
            parser.error("--radio-am must be 522 to 1728 kHz")
        frequency = am if am is not None else args.radio_fm
        frames.append(can_frame(0xF1, {0: int(am is None), 2: frequency & 0xff, 3: frequency >> 8}))
    if args.media_status is not None:
        # The MCU ignores volume codes above 39, leaving the last volume in place.
        volume = args.media_volume if args.media_volume is not None else 0x3f
        frames.append(can_frame(0xF7, {5: (volume << 2) | MEDIA_STATUS[args.media_status]}))
    return frames


def call_duration(value):
    if re.fullmatch(r"[0-9]{1,3}:[0-5][0-9]:[0-5][0-9]", value):
        hours, minutes, seconds = map(int, value.split(":"))
        total = hours * 3600 + minutes * 60 + seconds
        if total <= MAX_CALL_SECONDS:
            return total
    raise argparse.ArgumentTypeError("use HH:MM:SS from 00:00:00 through 127:59:59")


def call_frames(args, parser):
    if args.call_state is None:
        if args.caller is not None or args.call_time is not None:
            parser.error("--caller and --call-time require --call-state")
        return []
    if args.call_time is not None and args.call_state != "active":
        parser.error("--call-time requires --call-state active")
    state = CALL_STATE[args.call_state]
    if not state and args.caller is not None:
        parser.error("--caller requires a call in progress or pending")
    text = args.caller or b""
    units = len(text) // 2
    header = bytes(((8 | state) if state else 0, units >> 3, (units & 7) << 5))
    return can_text_frames(0xF2, header, text)


def call_timer_frame(elapsed):
    hours, rest = divmod(min(elapsed, MAX_CALL_SECONDS), 3600)
    minutes, seconds = divmod(rest, 60)
    return can_frame(0xF5, {0: seconds >> 2, 1: ((seconds & 3) << 6) | minutes,
                           2: hours << 1})


def send_private_frames(client, endpoint, frames):
    for index, frame in enumerate(frames):
        if index:
            time.sleep(PRIVATE_CAN_INTERVAL)
        client.sendto(frame, str(endpoint))


def can_time_us(trace):
    if trace is None:
        return time.monotonic_ns() // 1000
    # Only the newest timestamp matters, even for a long-running capture.
    size = trace.seek(0, SEEK_END)
    trace.seek(max(0, size - 512))
    stamps = CAN_TIMESTAMP.findall(trace.read(512))
    if stamps:
        seconds, micros = stamps[-1]
        return int(seconds) * 1_000_000 + int(micros)
    return None


def can_events(period_ms, blink, trace):
    start = None
    next_frame = 0
    next_edge = TURN_HALF_PERIOD_US if blink else float("inf")
    while True:
        now = can_time_us(trace)
        if now is None:
            time.sleep(0.005)
            continue
        if start is None:
            start = now
        elapsed = now - start
        regular = elapsed >= next_frame
        if regular or elapsed >= next_edge:
            # Skip missed deadlines after a stall. A turn edge between two
            # vehicle frames must not shift the other signals' deadlines.
            phase = elapsed // TURN_HALF_PERIOD_US if blink else 0
            yield elapsed // 1_000_000, regular, phase % 2
            if period_ms is None:
                return
            if regular:
                period = period_ms * 1000
                next_frame = (elapsed // period + 1) * period
            if blink:
                next_edge = (phase + 1) * TURN_HALF_PERIOD_US
        if trace is None:
            delay = start + min(next_edge, next_frame) - can_time_us(None)
            time.sleep(max(0, delay) / 1_000_000)
        else:
            time.sleep(0.005)


def send_key(client, endpoint, name, *, held, backlight):
    def button_frame(switch):
        return can_frame(0x2A4, {0: switch & 0xff, 1: 0x10 | (switch >> 8),
                                4: backlight << 3})

    idle = button_frame(0)
    active = button_frame((2 if held else 1) << KEY_SHIFT[name])
    client.sendto(idle, endpoint)
    time.sleep(KEY_INTERVAL)
    try:
        for _ in range(KEY_HOLD_FRAMES if held else KEY_TAP_FRAMES):
            client.sendto(active, endpoint)
            time.sleep(KEY_INTERVAL)
    finally:
        for _ in range(3):
            client.sendto(idle, endpoint)
            time.sleep(KEY_INTERVAL)


def lane_input(value):
    if value == "off":
        return (0, 0)
    kind, _, color = value.partition(":")
    if kind not in ADAS_LANE or color not in ADAS_LANE_COLOR:
        raise argparse.ArgumentTypeError("use off or solid|dashed:faint|white|blue|red")
    return ADAS_LANE[kind], ADAS_LANE_COLOR[color]


def target_input(value, *, front=False):
    if value == "off":
        return (0xff, 0)
    kind, _, rest = value.partition(":")
    distance, color_separator, color = rest.partition(":")
    if (kind not in ADAS_TARGET or distance not in ADAS_DISTANCE
            or (color_separator and (not front or color not in ADAS_TARGET_COLOR))):
        suffix = "[:gray|blue|orange|red]" if front else ""
        raise argparse.ArgumentTypeError(
            f"use off or car|pedestrian|bicycle|truck:near|medium|far{suffix}")
    packed = ADAS_TARGET[kind] | (ADAS_TARGET_COLOR.get(color, 0) << 3)
    return ADAS_DISTANCE[distance], packed


def adas_frames(args):
    frames = []
    if args.adas_road is not None or args.lane_left is not None or args.lane_right is not None:
        left, left_color = args.lane_left or (0, 0)
        right, right_color = args.lane_right or (0, 0)
        frames.append(can_frame(0x1B2, {0: left << 6, 1: (left_color << 1) | (right_color << 5),
                                       2: right << 6, 3: ADAS_ROAD.get(args.adas_road, 0)}))
    if args.adas_front is not None:
        distance, target = args.adas_front
        frames.append(can_frame(0x1A6, {0: distance, 2: target}))
    if args.adas_left is not None or args.adas_right is not None:
        left_distance, left = args.adas_left or (0xff, 0)
        right_distance, right = args.adas_right or (0xff, 0)
        frames.append(can_frame(0x1A7, {0: left_distance, 2: left, 3: right_distance, 5: right}))
    if any(value is not None for value in (args.acc_speed, args.acc_gap, args.acc_status)):
        speed = args.acc_speed if args.acc_speed is not None else 0xff
        status = args.acc_status if args.acc_status is not None else 5
        frames.append(can_frame(0x1A3, {0: speed, 1: 0x40 | ((args.acc_gap or 0) << 3),
                                       2: 0x20 | status}))
    if args.speed_sign is not None:
        fields = {} if args.speed_sign == UNKNOWN else {1: args.speed_sign, 2: 1 << 5}
        if args.speed_sign_warning:
            fields[3] = 0x14  # SLIF warning bit and acoustic warning mode.
        frames.append(can_frame(0x2E0, fields))
    return frames


def clock_frame(value):
    try:
        clock = datetime.fromisoformat(value)
    except ValueError as error:
        raise argparse.ArgumentTypeError("use YYYY-MM-DDTHH:MM:SS") from error
    if not 2000 <= clock.year <= 2063 or clock.isoformat() != value:
        raise argparse.ArgumentTypeError("use YYYY-MM-DDTHH:MM:SS with a year from 2000 to 2063")
    fields = (clock.second, clock.minute, clock.hour, clock.day, clock.month, clock.year - 2000)
    return can_frame(0x2AF, dict(enumerate(fields)))


def gpio_input(value):
    name, _, level = value.upper().partition("=")
    if name == "RESET" and level in ("LOW", "HIGH"):
        return bytes((5, 0, level == "HIGH"))
    wakeup = re.fullmatch(r"WKU([0-9]{1,2})", name)
    if wakeup and int(wakeup[1]) <= 31 and level in ("LOW", "HIGH"):
        return bytes((7, int(wakeup[1]), level == "HIGH"))
    pin = re.fullmatch(r"P([A-E])([0-9]{1,2})", name)
    if pin is None or int(pin[2]) > 31 or level not in GPIO_LEVELS:
        raise argparse.ArgumentTypeError(
            "use PA0 through PE31 with =low, =high, or =release, or RESET or WKU0 through WKU31 with =low or =high"
        )
    return bytes((ord(pin[1]) - ord("A"), int(pin[2]), GPIO_LEVELS[level]))


def adc_input(value, *, source=ADC_INPUT):
    match = re.fullmatch(r"ADC([01]):([0-9]{1,2})=(0x[0-9a-f]{1,3}|[0-9]{1,4})", value, re.IGNORECASE)
    if match:
        converter, channel = int(match[1]), int(match[2])
        sample = int(match[3], 16 if match[3].lower().startswith("0x") else 10)
        if channel <= 31 and sample <= 0xFFF:
            return bytes((source, converter, channel)) + sample.to_bytes(2, "little")
    raise argparse.ArgumentTypeError("use ADC0 or ADC1, a channel 0 to 31, and a raw code 0 to 4095")


def charging_frames(args, parser):
    telemetry = (args.remaining_minutes, args.remaining_state, args.charge_voltage,
                 args.charge_current, args.charge_power)
    if any(value is not None for value in telemetry) and args.charge not in ("ac", "dc"):
        parser.error("charging telemetry requires --charge ac or --charge dc")
    if (args.charge_at is not None) != (args.charge == "scheduled"):
        parser.error("--charge scheduled and --charge-at HH:MM are required together")
    if args.charge is None:
        return []

    dc = args.charge == "dc"
    current = args.charge_current
    status = {5: 5 if dc else int(args.charge == "ac"), 7: CHARGE_SCREEN[args.charge]}
    frames = []
    if dc:
        if current is not None and current > 5000:
            parser.error("DC --charge-current must be 0 to 500 A")
        raw = 0x3FFF if current is None else 5000 + current
        status.update({0: raw >> 6, 1: (raw & 0x3F) << 2})
        if current is not None:
            # Bank A gives 0x359 priority. Both banks accept the 0x250 field.
            frames.append(can_frame(0x359, {5: raw >> 8, 6: raw & 0xFF}))
    frames.append(can_frame(0x250, status))
    if args.charge_at is not None:
        minutes = args.charge_at
        frames.append(can_frame(0x293, {1: minutes >> 3, 2: (minutes & 7) << 5}))
    minutes = args.remaining_minutes
    if minutes is not None and not 0 <= minutes <= 1440:
        parser.error("--remaining-minutes must be between 0 and 1440")
    minutes = CHARGE_TIME_STATE.get(args.remaining_state, minutes)
    if minutes is not None:
        frames.append(can_frame(0x17B, {4: minutes >> 7, 5: (minutes & 0x7F) << 1}))
    battery = args.battery
    if battery == UNKNOWN:
        parser.error("--battery with --charge expects a percentage")
    if args.remaining_state == "finishing":
        if battery not in (None, 100):
            parser.error("--remaining-state finishing requires --battery 100 if set")
        battery = 100
    if battery is not None:
        # Above 99%, the firmware substitutes its finishing indication for the time.
        frames.append(battery_frame(battery))
    if args.range is not None:
        frames.extend(range_frames(args.range))
    voltage = args.charge_voltage
    if dc and voltage is not None:
        if voltage > 6000:
            parser.error("DC --charge-voltage must be 0 to 600 V")
        frames.append(can_frame(0x178, {4: voltage >> 8, 5: voltage & 0xFF}))
    if not dc and (voltage is not None or current is not None):
        if voltage is not None and voltage > 0x1FFE:
            parser.error("AC --charge-voltage must be 0 to 819 V")
        if current is not None and current > 0x3FC:
            parser.error("AC --charge-current must be 0 to 102 A")
        voltage = 0x1FFF if voltage is None else voltage
        current = 0x3FF if current is None else current
        frames.append(can_frame(0x221, {4: current >> 2,
                                       5: ((current & 3) << 6) | (voltage >> 8),
                                       6: voltage & 0xFF}))
    if args.charge_power is not None:
        power = args.charge_power
        if dc:
            if power > 5110 or power % 5:
                parser.error("DC --charge-power must be 0 to 511 kW in 0.5 kW increments")
            raw = power // 5
            frames.append(can_frame(0x0B7, {0: raw >> 2, 1: (raw & 3) << 6}))
        else:
            if power > 254:
                parser.error("AC --charge-power must be 0 to 25.4 kW")
            frames.append(can_frame(0x3A2, {4: power}))
    return frames


def main():
    parser = argparse.ArgumentParser(description="Change the inputs of a running IPK emulator.")
    parser.add_argument("socket", type=Path, help="control socket printed by the emulator")
    parser.add_argument("--can-frame", action="append", type=can_frame_input, metavar="FRAME",
                        help="queue classic CAN (ID#DATA or ID#R[DLC], optional _9 through _F on eight-byte frames) "
                             "or CAN FD (ID##<flags><data>)")
    parser.add_argument("--can-ack", choices=("on", "off"),
                        help="control whether the virtual peer acknowledges MCU transmissions on this CAN socket")
    parser.add_argument("--can-bit-error", choices=("on", "off"),
                        help="force or release a transmit bit error on this virtual CAN socket")
    parser.add_argument("--period-ms", type=int, help="repeat vehicle, raw CAN or phone inputs until Ctrl+C")
    parser.add_argument("--can-clock", type=Path, metavar="TRACE",
                        help="pace periodic inputs using MCU timestamps from a live --trace-can log")
    parser.add_argument("--media-title", type=can_text, metavar="TEXT", help="send a song title via virtual CAN1")
    parser.add_argument("--media-artist", type=can_text, metavar="TEXT", help="send an artist name via virtual CAN1")
    parser.add_argument("--media-source", choices=MEDIA_SOURCE, help="music source for CAN1 metadata, default bluetooth")
    parser.add_argument("--media-status", choices=MEDIA_STATUS, help="playback state via virtual CAN1")
    parser.add_argument("--media-volume", type=int, choices=range(40), metavar="0-39",
                        help="media volume indicator via virtual CAN1")
    radio = parser.add_mutually_exclusive_group()
    radio.add_argument("--radio-am", type=int, metavar="KHZ", help="send an AM frequency via virtual CAN1")
    radio.add_argument("--radio-fm", type=fm_frequency, metavar="MHZ", help="send an FM frequency via virtual CAN1")
    parser.add_argument("--call-state", choices=CALL_STATE, help="change the phone indication via virtual CAN1")
    parser.add_argument("--caller", type=can_text, metavar="TEXT", help="caller name or number")
    parser.add_argument("--call-time", type=call_duration, metavar="HH:MM:SS",
                        help="elapsed time at the start of an active call indication")
    parser.add_argument("--clock", type=clock_frame, metavar="YYYY-MM-DDTHH:MM:SS",
                        help="synchronize the panel clock via virtual CAN0")
    keys = parser.add_mutually_exclusive_group()
    keys.add_argument("--key", choices=KEY_SHIFT, help="tap a steering-wheel key via virtual CAN0")
    keys.add_argument("--hold-key", choices=KEY_SHIFT, help="send the sustained steering-wheel key state")
    parser.add_argument("--key-backlight", type=int, choices=range(1, 10), metavar="LEVEL",
                        help="include an IHU brightness level in the key frames")
    parser.add_argument("--gpio", action="append", type=gpio_input, metavar="PE9=high",
                        help="drive or release an MCU GPIO pad, or drive a WKU or RESET input")
    parser.add_argument("--mcu-reset", action="append", choices=MCU_RESET,
                        help="request one MCU power-on or low-voltage reset through the virtual GPIO socket")
    parser.add_argument("--mcu-vdd-mv", action="append", type=int, metavar="NUMBER",
                        help="set the virtual MCU supply voltage in millivolts (0 to 5500) through the GPIO socket")
    parser.add_argument("--mcu-ramp-us", action="append", type=int, metavar="NUMBER",
                        help="ramp to --mcu-vdd-mv over 1 to 4294967295 virtual microseconds")
    parser.add_argument("--adc", action="append", type=adc_input, metavar="ADC0:9=0x900",
                        help="set a raw 12-bit MCU ADC channel input through the virtual GPIO socket")
    parser.add_argument("--adc-pad", dest="adc", action="append", type=partial(adc_input, source=ADC_PAD_INPUT),
                        metavar="ADC0:9=0x900", help="drive a bonded 12-bit MCU ADC pad through its pin mux")
    parser.add_argument("--doors", type=positions(DOOR_BITS, "closed"), metavar="OPEN[,OPEN...]",
                        help="open doors, hood or tailgate via virtual CAN0, or closed")
    parser.add_argument("--dow-left", type=int, choices=range(3),
                        help="left Door Opening Warning state via CAN0 (2 animates the warning)")
    parser.add_argument("--dow-right", type=int, choices=range(3),
                        help="right Door Opening Warning state via CAN0 (2 animates the warning)")
    parser.add_argument("--driver-belt", choices=("normal", "warning"), help="driver belt indication via CAN0")
    parser.add_argument("--passenger-belt", choices=("empty", "normal", "warning"),
                        help="front passenger belt indication via CAN0")
    parser.add_argument("--rear-belt-warnings", type=positions(REAR_BELT_BITS, "none"), metavar="SEAT[,SEAT...]",
                        help="rear belt warnings for left, center or right seats, or none")
    parser.add_argument("--itpms", choices=ITPMS_STATUS,
                        help="set the indirect tire-pressure indication on virtual CAN0")
    parser.add_argument("--avas-off-indicator", choices=INDICATOR_STATE,
                        help="set the instrument cluster's AVAS OFF indication on virtual CAN0")
    parser.add_argument("--charge", choices=CHARGE_SCREEN, help="set the original charging page via virtual CAN0")
    parser.add_argument("--charge-at", type=minutes_of_day, metavar="HH:MM", help="scheduled charging time")
    remaining = parser.add_mutually_exclusive_group()
    remaining.add_argument("--remaining-minutes", type=int, help="remaining time in AC or DC mode")
    remaining.add_argument("--remaining-state", choices=CHARGE_TIME_STATE,
                           help="special remaining-time display in AC or DC mode")
    parser.add_argument("--charge-voltage", type=tenths, metavar="VOLTS", help="voltage in AC or DC mode")
    parser.add_argument("--charge-current", type=tenths, metavar="AMPS", help="current in AC or DC mode")
    parser.add_argument("--charge-power", type=tenths, metavar="KW", help="power in AC or DC mode")
    parser.add_argument("--adas-road", choices=ADAS_ROAD, help="road shape on virtual CAN0")
    parser.add_argument("--lane-left", type=lane_input, metavar="TYPE:COLOR", help="left lane or off")
    parser.add_argument("--lane-right", type=lane_input, metavar="TYPE:COLOR", help="right lane or off")
    parser.add_argument("--adas-front", type=lambda value: target_input(value, front=True),
                        metavar="TYPE:TIER[:COLOR]", help="lead target or off")
    parser.add_argument("--adas-left", type=target_input, metavar="TYPE:TIER", help="left target or off")
    parser.add_argument("--adas-right", type=target_input, metavar="TYPE:TIER", help="right target or off")
    parser.add_argument("--acc-speed", type=int, choices=range(30, 151), metavar="KMH",
                        help="indicated ACC set speed from 30 to 150 km/h")
    parser.add_argument("--acc-gap", type=int, choices=range(4), help="number of ACC gap bars")
    parser.add_argument("--acc-status", type=int, choices=range(16), metavar="0-15",
                        help="raw ACC indication status on virtual CAN0, default 5")
    parser.add_argument("--speed-sign", type=reading("speed sign in km/h", 1, 255), metavar="KMH|unknown",
                        help="indicate a recognized speed-limit sign via virtual CAN0")
    parser.add_argument("--speed-sign-warning", action="store_true",
                        help="send a SLIF overspeed warning with a recognized speed sign")
    parser.add_argument("--vehicle-can", action="store_true",
                        help="send gear, speed, turn, battery, range and power through virtual CAN0")
    parser.add_argument("--drive-mode", choices=DRIVE_MODE, help="indicate the selected drive mode via CAN0")
    parser.add_argument("--turn", choices=TURN)
    parser.add_argument("--blink-turn", action="store_true",
                        help="flash the selected virtual CAN0 turn signals, repeating every 40 ms by default")
    parser.add_argument("--high-beam", action=argparse.BooleanOptionalAction,
                        help="set the high-beam indication with --vehicle-can")
    parser.add_argument("--rear-fog", action=argparse.BooleanOptionalAction,
                        help="set the rear fog lamp indication with --vehicle-can")
    parser.add_argument("--speed", type=reading("speed in km/h", 0, 260), metavar="KMH|unknown")
    parser.add_argument("--gear", choices=GEAR, type=str.upper)
    parser.add_argument("--battery", type=reading("battery percent", 0, 100), metavar="PCT|unknown",
                        help="battery gauge input on the control socket or via CAN0 with --vehicle-can or --charge")
    parser.add_argument("--range", type=reading("range in km", 0, 999), metavar="KM|unknown",
                        help="remaining range on the control socket or via CAN0 with --vehicle-can or --charge")
    parser.add_argument("--power", type=reading("power in kW", -85, 85), metavar="KW|unknown")
    args = parser.parse_args()
    gpio_inputs = (args.gpio or []) + (args.adc or [])
    if args.mcu_ramp_us:
        if not args.mcu_vdd_mv:
            parser.error("--mcu-ramp-us requires --mcu-vdd-mv")
        if len(args.mcu_ramp_us) != 1 or not 1 <= args.mcu_ramp_us[0] <= 0xFFFFFFFF:
            parser.error("specify --mcu-ramp-us once with a duration of 1 to 4294967295 microseconds")
    for option in ("mcu_reset", "mcu_vdd_mv"):
        inputs = getattr(args, option)
        if inputs is None:
            continue
        if len(inputs) != 1 or any(value != parser.get_default(name) for name, value in vars(args).items()
                                   if name not in ("socket", option, "mcu_ramp_us")):
            parser.error(f"specify --{option.replace('_', '-')} once and without other inputs")
    if args.mcu_reset:
        gpio_inputs.append(bytes((MCU_RESET_INPUT, MCU_RESET[args.mcu_reset[0]], 1)))
    if args.mcu_vdd_mv:
        millivolts = args.mcu_vdd_mv[0]
        if not 0 <= millivolts <= 5500:
            parser.error("--mcu-vdd-mv must be 0 to 5500")
        duration = args.mcu_ramp_us[0] if args.mcu_ramp_us else 0
        message = bytes((MCU_VDD_INPUT, duration != 0)) + millivolts.to_bytes(2, "little")
        if duration:
            message += duration.to_bytes(4, "little")
        gpio_inputs.append(message)
    ack_control = args.can_ack is not None
    error_control = args.can_bit_error is not None
    bus_control = ack_control or error_control
    values = ((None,) * 6 if args.vehicle_can else
              (TURN.get(args.turn), args.speed, GEAR.get(args.gear), args.battery, args.range, args.power))
    key = args.key or args.hold_key
    if args.key_backlight is not None and key is None:
        parser.error("--key-backlight requires --key or --hold-key")
    if args.speed_sign_warning and args.speed_sign in (None, UNKNOWN):
        parser.error("--speed-sign-warning requires a numeric --speed-sign")
    if not args.vehicle_can and (args.high_beam is not None or args.rear_fog is not None):
        parser.error("--high-beam and --rear-fog require --vehicle-can")
    if args.blink_turn:
        if not args.vehicle_can or args.turn in (None, "off"):
            parser.error("--blink-turn requires --vehicle-can and --turn left, right or both")
        if args.period_ms is None:
            args.period_ms = 40
        if not 1 <= args.period_ms < LIGHT_FRAME_TIMEOUT_MS:
            parser.error(f"--blink-turn requires --period-ms between 1 and {LIGHT_FRAME_TIMEOUT_MS - 1}")
    frames = args.can_frame or []
    vehicle_frames = (vehicle_controls(args, parser) + body_frames(args) + telltale_frames(args)
                      + charging_frames(args, parser) + adas_frames(args))
    light_frames = []
    if args.vehicle_can and any(value is not None for value in (args.turn, args.high_beam, args.rear_fog)):
        light_frames.append(lighting_frame(TURN.get(args.turn, 0), args.high_beam, args.rear_fog))
        if args.blink_turn:
            light_frames.append(lighting_frame(0, args.high_beam, args.rear_fog))
    frames.extend(vehicle_frames)
    media = media_frames(args, parser)
    call = call_frames(args, parser)
    sending_can = bool(frames or light_frames or call)
    if (media or call) and (vehicle_frames or light_frames or args.clock or key):
        parser.error("send private CAN1 inputs separately from CAN0 vehicle inputs")
    if args.period_ms is not None and (not sending_can or args.period_ms < 1):
        parser.error("--period-ms requires CAN input and must be positive")
    if args.can_clock and not args.period_ms:
        parser.error("--can-clock requires --period-ms or --blink-turn")
    if gpio_inputs:
        if sending_can or bus_control or media or args.clock or key or any(value is not None for value in values):
            parser.error("--gpio, --adc and --adc-pad use the virtual GPIO socket")
        try:
            with socket.socket(socket.AF_UNIX, socket.SOCK_DGRAM) as client:
                client.settimeout(6)
                for message in gpio_inputs:
                    client.sendto(message, str(args.socket))
        except OSError as error:
            parser.exit(1, f"IPK GPIO control: {error}\n")
        if args.gpio:
            print(f"Queued {len(args.gpio)} virtual GPIO input(s)")
        if args.adc:
            print(f"Queued {len(args.adc)} virtual ADC input(s)")
        if args.mcu_reset:
            print(f"Queued virtual MCU {args.mcu_reset[0].upper()} reset")
        if args.mcu_ramp_us:
            print(f"Queued virtual MCU VDD ramp to {millivolts} mV over {duration} us")
        elif args.mcu_vdd_mv:
            print(f"Queued virtual MCU VDD of {millivolts} mV")
        return
    if sending_can or bus_control or media or args.clock or key:
        legacy_values = values if args.charge is None else (*values[:3], values[-1])
        if any(value is not None for value in legacy_values):
            parser.error("CAN inputs use the virtual CAN socket")
        try:
            with socket.socket(socket.AF_UNIX, socket.SOCK_DGRAM) as client:
                client.settimeout(6)
                if ack_control:
                    client.sendto(b"ACK#1" if args.can_ack == "on" else b"ACK#0", str(args.socket))
                if error_control:
                    client.sendto(b"ERR#1" if args.can_bit_error == "on" else b"ERR#0", str(args.socket))
                send_private_frames(client, args.socket, media)
                if args.clock:
                    for index in range(CLOCK_FRAMES):
                        if index:
                            time.sleep(CLOCK_SPACING)
                        client.sendto(args.clock, str(args.socket))
                if key:
                    send_key(client, str(args.socket), key, held=args.hold_key is not None,
                             backlight=args.key_backlight or 0)
                    print(f"Queued {key} key on virtual CAN0", flush=True)
                if sending_can:
                    with args.can_clock.open("rb") if args.can_clock else nullcontext() as trace:
                        for seconds, regular, phase in can_events(args.period_ms, args.blink_turn, trace):
                            if call:
                                elapsed = (args.call_time or 0) + seconds if args.call_state == "active" else 0
                                send_private_frames(client, args.socket, [*call, call_timer_frame(elapsed)])
                            if regular:
                                for frame in frames:
                                    client.sendto(frame, str(args.socket))
                            if light_frames:
                                client.sendto(light_frames[phase], str(args.socket))
        except KeyboardInterrupt:
            return
        except OSError as error:
            parser.exit(1, f"IPK CAN control: {error}\n")
        count = len(frames) + bool(light_frames) + (CLOCK_FRAMES if args.clock else 0)
        if ack_control:
            print(f"Queued virtual CAN ACK {args.can_ack}")
        if error_control:
            print(f"Queued virtual CAN transmit bit error {args.can_bit_error}")
        if media:
            print(f"Queued {len(media)} virtual CAN1 media frame(s)")
        if call:
            print(f"Queued phone state {args.call_state} on virtual CAN1")
        if count:
            print(f"Queued {count} virtual CAN frame(s)")
        return
    if all(value is None for value in values):
        parser.error("specify at least one input option")
    command = "@" + " ".join(str(UNCHANGED if value is None else value) for value in values) + "\n"
    try:
        with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as client:
            client.settimeout(6)
            client.connect(str(args.socket))
            client.sendall(command.encode("ascii"))
            with client.makefile("rb") as replies:
                reply = replies.readline(16)
    except OSError as error:
        parser.exit(1, f"IPK control: {error}\n")
    if reply != b"ok\n":
        parser.exit(1, f"IPK control did not acknowledge the command ({reply!r})\n")
    print("IPK inputs applied")


if __name__ == "__main__":
    main()
