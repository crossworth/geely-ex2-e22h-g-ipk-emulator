import os
import socket
import struct
import subprocess
import tempfile
import time
import unittest
from pathlib import Path

from ark1668e.boot import DEFAULT_QEMU


class ECSPITest(unittest.TestCase):
    def test_partial_octets(self):
        override = os.environ.get("IPK_TEST_QEMU")
        executable = Path(override).expanduser().absolute() if override else DEFAULT_QEMU
        if not override and not executable.exists():
            self.skipTest("Build the IPK QEMU with ark1668e/build.sh or set IPK_TEST_QEMU")
        self.assertTrue(executable.is_file() and os.access(executable, os.X_OK),
                        f"Cannot execute QEMU at {executable}")

        with tempfile.TemporaryDirectory(prefix="ipk-ecspi-", dir="/tmp") as directory:
            scratch = Path(directory)
            disk = scratch / "emmc.img"
            with disk.open("wb") as image:
                image.write(b"\0\0\0\0ARKB")
                image.truncate(2 * 1024 * 1024)

            peer, spi_child = socket.socketpair()
            qtest, qtest_child = socket.socketpair()
            log_path = scratch / "qemu.log"
            with peer, spi_child, qtest, qtest_child, log_path.open("wb") as log:
                command = [
                    str(executable), "-machine", "virt,highmem=off,gic-version=2,ipk-boot-chain=on",
                    "-accel", "qtest", "-cpu", "cortex-a7", "-m", "512", "-smp", "2",
                    "-nodefaults", "-display", "none", "-serial", "none", "-monitor", "none",
                    "-audio", "none", "-drive", f"if=sd,format=raw,file={disk}",
                    "-chardev", f"socket,id=ipk-spi-link,fd={spi_child.fileno()}",
                    "-chardev", f"socket,id=ipk-qtest,fd={qtest_child.fileno()}",
                    "-qtest", "chardev:ipk-qtest", "-qtest-log", "/dev/null",
                ]
                qemu = subprocess.Popen(command, stdout=log, stderr=subprocess.STDOUT,
                                        pass_fds=(spi_child.fileno(), qtest_child.fileno()))
                spi_child.close()
                qtest_child.close()
                peer.settimeout(5)
                qtest.settimeout(5)
                try:
                    with qtest.makefile("rb") as responses:
                        self.check_exchanges(qtest, responses, peer)
                except (OSError, AssertionError) as error:
                    self.fail(f"{error}\n{log_path.read_text(errors='replace')}")
                finally:
                    qemu.terminate()
                    try:
                        qemu.wait(timeout=3)
                    except subprocess.TimeoutExpired:
                        qemu.kill()
                        qemu.wait()

    def check_exchanges(self, qtest, responses, peer):
        def request(message):
            qtest.sendall(f"{message}\n".encode())
            reply = responses.readline().decode().split()
            self.assertEqual(reply[:1], ["OK"], f"{message}: {reply}")
            return reply[1:]

        def read(address):
            return int(request(f"readl {address:#x}")[0], 0)

        def write(address, value):
            request(f"writel {address:#x} {value:#x}")

        ctrl, stat, tx, rx = (0xe4f00008, 0xe4f00018, 0xe4f00460, 0xe4f00050)
        gpio5_direction, gpio5_level = 0xe4600284, 0xe46002d0
        ready, transfer_complete, rx_ready = 1 << 31, 1 << 7, 1 << 3
        receive_enable = 1 << 8

        write(0xe4900228, 0x40)  # 24 MHz XTAL divided by two.
        write(0xe4900048, read(0xe4900048) | (1 << 24))
        write(gpio5_direction, 1 << 1)  # Drive CS low using the reset data value.

        def exchange(bits, words, header, payload, response, received, ready_level):
            settings = ((bits - 1) << 20) | (11 << 12) | (1 << 4) | 1  # Master, SCK = 1 MHz.
            write(ctrl, settings)
            write(stat, receive_enable | transfer_complete)
            for word in words:
                write(tx, word)
            write(ctrl, settings | (1 << 2))  # Exchange the two FIFO entries together.

            self.assertEqual(read_bytes(peer, 2), header)
            self.assertEqual(read_bytes(peer, 8), struct.pack("<Q", 8000))
            self.assertEqual(read_bytes(peer, len(payload)), payload)
            peer.sendall(struct.pack("<H", len(response)) + response + bytes((0, 0, ready_level)))
            # The READY message follows the data reply on the same ordered stream.
            wait_until(lambda: bool(read(gpio5_level) & ready) == bool(ready_level), "SPI reply did not arrive")
            request(f"clock_step {2 * bits * 1000 - 1}")
            self.assertEqual(read(stat) & (transfer_complete | rx_ready), 0, f"{bits}-bit words complete too early")
            request("clock_step 1")
            self.assertEqual(read(stat) & (transfer_complete | rx_ready), transfer_complete | rx_ready,
                             f"{bits}-bit words complete at the clock boundary")
            self.assertEqual(tuple(read(rx) for _ in received), received)
            self.assertEqual(read(stat) & rx_ready, 0)

        exchange(9, (0xffffffa6, 0xfffffe5b), bytes.fromhex("04 60"),
                 bytes.fromhex("08 01 08 01 a6 01 5b 00"), bytes.fromhex("c1 fe 3d ff"), (0x0c1, 0x13d), 1)
        exchange(8, (0xa6, 0x5b), bytes.fromhex("02 40"),
                 bytes.fromhex("a6 5b"), bytes.fromhex("c1 3d"), (0xc1, 0x3d), 0)


def wait_until(condition, failure):
    deadline = time.monotonic() + 5
    while not condition():
        if time.monotonic() >= deadline:
            raise TimeoutError(failure)
        time.sleep(0.005)


def read_bytes(connection, size):
    data = bytearray()
    while len(data) < size:
        block = connection.recv(size - len(data))
        if not block:
            raise ConnectionError("SPI socket closed during a request")
        data.extend(block)
    return bytes(data)
