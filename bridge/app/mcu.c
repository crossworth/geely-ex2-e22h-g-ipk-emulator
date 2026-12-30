#define _DEFAULT_SOURCE
#define _XOPEN_SOURCE 700
#include <errno.h>
#include <fcntl.h>
#include <poll.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <termios.h>
#include <time.h>
#include <unistd.h>

enum {
    OP_HANDSHAKE = 0x0101,
    OP_POWER_MODE = 0x1001,
    OP_POWER_ENABLE = 0x1002,
    OP_WORK_MODE = 0x1101,
    OP_SPEED = 0x3000,
    OP_POWER = 0x3001,
    OP_BATTERY = 0x3002,
    OP_GEAR = 0x3101,
    OP_RANGE = 0x320b,
    OP_TELLTALES = 0x4200,
    OP_CHIMES = 0x4601,
    OP_HEARTBEAT = 0x7201,
    POWER_ON = 8,
    DRIVE_GEAR = 4,
    DISPLAY_SPEED_MAX = 260,
    DISPLAY_RANGE_MAX = 999,
    POWER_METER_FULL_SCALE = 85,
    BATTERY_COUNTS_PER_PERCENT = 80,
    SPEED_COUNTS_PER_KMH = 30,
    CONTROL_UNCHANGED = -1000,
    CONTROL_UNKNOWN = -1001,
    TURN_CHIME_HOLD_TICKS = 5,
    TURN_TICK = 1 << 4,
    TURN_TOCK = 1 << 5,
};

struct gauge {
    uint8_t data[4];
    int configured;
};

struct vehicle {
    uint8_t gear;
    uint8_t lamps[16];
    struct gauge speed;
    struct gauge battery;
    struct gauge range;
    struct gauge power;
    uint8_t chimes[16];
    unsigned chime_ticks;
};

struct control {
    int fd;
    char line[48];
    size_t length;
    int receiving;
};

static int valid_measurement(int value, int minimum, int maximum)
{
    return value == CONTROL_UNCHANGED || value == CONTROL_UNKNOWN ||
           (value >= minimum && value <= maximum);
}

static void set_unsigned_gauge(struct gauge *gauge, int reading, unsigned scale)
{
    if (reading == CONTROL_UNCHANGED)
        return;
    unsigned raw = reading >= 0 ? reading * scale : 0;
    gauge->data[0] = raw;
    gauge->data[1] = raw >> 8;
    gauge->data[2] = reading >= 0;
    gauge->configured = 1;
}

static void apply_control(struct control *control, struct vehicle *vehicle)
{
    int turn, speed, gear, battery, range, power, consumed = 0;
    control->line[control->length] = '\0';
    if (sscanf(control->line, "%5d %5d %5d %5d %5d %5d%n",
               &turn, &speed, &gear, &battery, &range, &power, &consumed) != 6 ||
        (size_t)consumed != control->length ||
        (turn != CONTROL_UNCHANGED && (turn < 0 || turn > 3)) ||
        (gear != CONTROL_UNCHANGED && (gear < 1 || gear > 4)) ||
        !valid_measurement(speed, 0, DISPLAY_SPEED_MAX) ||
        !valid_measurement(battery, 0, 100) ||
        !valid_measurement(range, 0, DISPLAY_RANGE_MAX) ||
        !valid_measurement(power, -POWER_METER_FULL_SCALE, POWER_METER_FULL_SCALE)) {
        (void)write(control->fd, "error\n", 6);
        return;
    }
    if (turn >= 0 && turn != vehicle->lamps[0]) {
        vehicle->chimes[7] = (turn & ~vehicle->lamps[0]) ? TURN_TICK : TURN_TOCK;
        vehicle->chime_ticks = TURN_CHIME_HOLD_TICKS;
        vehicle->lamps[0] = turn;
    }
    set_unsigned_gauge(&vehicle->speed, speed, SPEED_COUNTS_PER_KMH);
    set_unsigned_gauge(&vehicle->range, range, 1);
    set_unsigned_gauge(&vehicle->battery, battery, BATTERY_COUNTS_PER_PERCENT);
    if (battery != CONTROL_UNCHANGED) {
        // The SOC bar uses the firmware's red and green palette indices.
        vehicle->battery.data[3] = battery == CONTROL_UNKNOWN ? 0 : (battery <= 10 ? 1 : 4);
    }
    if (power != CONTROL_UNCHANGED) {
        int valid = power != CONTROL_UNKNOWN;
        unsigned magnitude = valid ? abs(power) : 0;
        vehicle->power.data[0] = magnitude * 100 / POWER_METER_FULL_SCALE;
        vehicle->power.data[1] = valid ? (power < 0 ? 0x11 : 0x01) : 0;
        vehicle->power.data[2] = magnitude;
        vehicle->power.configured = 1;
    }
    if (gear > 0)
        vehicle->gear = gear;
    (void)write(control->fd, "ok\n", 3);
}

static void read_control(struct control *control, struct vehicle *vehicle)
{
    char bytes[128];
    ssize_t count = read(control->fd, bytes, sizeof(bytes));
    for (ssize_t i = 0; i < count; i++) {
        char byte = bytes[i];
        if (byte == '@') {
            control->receiving = 1;
            control->length = 0;
        } else if (control->receiving && byte == '\n') {
            apply_control(control, vehicle);
            control->receiving = 0;
        } else if (control->receiving) {
            if (control->length == sizeof(control->line) - 1) {
                (void)write(control->fd, "error\n", 6);
                control->receiving = 0;
            } else {
                control->line[control->length++] = byte;
            }
        }
    }
}

static uint16_t crc_xmodem(const uint8_t *message, size_t length)
{
    uint16_t crc = 0;
    for (size_t i = 0; i < length; i++) {
        crc ^= (uint16_t)message[i] << 8;
        for (unsigned bit = 0; bit < 8; bit++)
            crc = (uint16_t)((crc << 1) ^ ((crc & 0x8000) ? 0x1021 : 0));
    }
    return crc;
}

static void send_frame(int tty, uint16_t opcode, const uint8_t *payload,
                       size_t size, unsigned *sequence)
{
    uint8_t frame[27] = {0x9f, 0x02, size + 4, 0x7d,
                         opcode >> 8, opcode, (*sequence)++ & 0x0f};
    memcpy(frame + 7, payload, size);
    uint16_t crc = crc_xmodem(frame + 4, size + 3);
    frame[7 + size] = crc >> 8;
    frame[8 + size] = crc;
    frame[9 + size] = 0x9f;
    frame[10 + size] = 0x03;
    ssize_t written = write(tty, frame, size + 11);
    if (written < 0 && (errno == EAGAIN || errno == EINTR))
        return;
    if (written != (ssize_t)(size + 11)) {
        fprintf(stderr, "Incomplete UCOM frame write (%zd bytes)\n", written);
        exit(1);
    }
}

static void send_gauge(int tty, uint16_t opcode, const struct gauge *gauge, unsigned *sequence)
{
    if (gauge->configured)
        send_frame(tty, opcode, gauge->data, sizeof(gauge->data), sequence);
}

static int open_uart(void)
{
    int master = posix_openpt(O_RDWR | O_NOCTTY | O_NONBLOCK);
    if (master < 0 || grantpt(master) < 0 || unlockpt(master) < 0)
        return -1;

    const char *path = ptsname(master);
    if (!path)
        return -1;
    // Keep the slave open while the original process starts and opens ttyHS0.
    int slave = open(path, O_RDWR | O_NOCTTY);
    struct termios settings;
    if (slave < 0 || tcgetattr(slave, &settings) < 0)
        return -1;
    cfmakeraw(&settings);
    if (tcsetattr(slave, TCSANOW, &settings) < 0 || symlink(path, "/dev/ttyHS0") < 0)
        return -1;
    return master;
}

int main(int argc, char **argv)
{
    if (argc < 2 || argc > 3) {
        fputs("Usage: ipk-mcu off|left|right|both [control-port]\n", stderr);
        return 2;
    }
    const char *const turn_names[] = {"off", "left", "right", "both"};
    size_t turn = 0;
    for (; turn < sizeof(turn_names) / sizeof(turn_names[0]); turn++) {
        if (strcmp(argv[1], turn_names[turn]) == 0)
            break;
    }
    if (turn >= sizeof(turn_names) / sizeof(turn_names[0])) {
        fputs("Invalid turn state\n", stderr);
        return 2;
    }
    struct vehicle vehicle = {.gear = DRIVE_GEAR, .lamps = {turn}};
    struct control control = {.fd = -1};
    if (argc == 3) {
        control.fd = open(argv[2], O_RDWR | O_NONBLOCK | O_NOCTTY | O_CLOEXEC);
        if (control.fd < 0) {
            perror("Open IPK control port");
            return 1;
        }
    }
    int tty = open_uart();
    if (tty < 0) {
        perror("Open virtual MCU UART");
        return 1;
    }
    struct pollfd incoming = {.fd = tty, .events = POLLIN};
    if (poll(&incoming, 1, 10000) <= 0) {
        fputs("No startup traffic on virtual MCU UART\n", stderr);
        return 1;
    }

    const uint8_t handshake[] = {0x55};
    const uint8_t power[] = {POWER_ON};
    const uint8_t enabled[] = {1};
    const struct timespec pause = {.tv_nsec = 200000000};
    unsigned sequence = 0;
    fprintf(stderr, "IPK UCOM active (turn %s)\n", argv[1]);
    for (uint32_t heartbeat = 0;; heartbeat++) {
        if (control.fd >= 0)
            read_control(&control, &vehicle);
        uint8_t discard[1024];
        while (read(tty, discard, sizeof(discard)) > 0) {
            // Drain responses from the original Linux process.
        }
        const uint8_t tick[] = {heartbeat, heartbeat >> 8, heartbeat >> 16, heartbeat >> 24};
        if (heartbeat < 15)
            send_frame(tty, OP_HANDSHAKE, handshake, sizeof(handshake), &sequence);
        send_frame(tty, OP_POWER_MODE, power, sizeof(power), &sequence);
        send_frame(tty, OP_POWER_ENABLE, enabled, sizeof(enabled), &sequence);
        send_frame(tty, OP_WORK_MODE, enabled, sizeof(enabled), &sequence);
        send_frame(tty, OP_GEAR, &vehicle.gear, sizeof(vehicle.gear), &sequence);
        send_gauge(tty, OP_SPEED, &vehicle.speed, &sequence);
        send_gauge(tty, OP_BATTERY, &vehicle.battery, &sequence);
        send_gauge(tty, OP_RANGE, &vehicle.range, &sequence);
        send_gauge(tty, OP_POWER, &vehicle.power, &sequence);
        send_frame(tty, OP_TELLTALES, vehicle.lamps, sizeof(vehicle.lamps), &sequence);
        if (control.fd >= 0) {
            send_frame(tty, OP_CHIMES, vehicle.chimes, sizeof(vehicle.chimes), &sequence);
            if (vehicle.chime_ticks && --vehicle.chime_ticks == 0)
                vehicle.chimes[7] = 0;
        }
        send_frame(tty, OP_HEARTBEAT, tick, sizeof(tick), &sequence);
        nanosleep(&pause, NULL);
    }
}
