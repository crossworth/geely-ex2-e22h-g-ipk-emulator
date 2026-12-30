from contextlib import contextmanager
import json
import socket

from tools.mcu.session import connect_uart


RESUME_SOURCES = {b"\x01": "MCU PA11 high", b"\x02": "MCU RESET_b release",
                  b"\x03": "internal MCU reset"}


class SocPower:
    def __init__(self, scratch, cleanup, *, physical_inputs=True):
        self.monitor_path = scratch / "qmp.sock"
        self.events_path = None
        self.events = None
        if physical_inputs:
            self.events_path = scratch / "power.sock"
            self.events = cleanup.enter_context(socket.socket(socket.AF_UNIX, socket.SOCK_DGRAM))
            self.events.bind(str(self.events_path))
        self.is_on = True

    @contextmanager
    def attach(self, process):
        with socket.socket(socket.AF_UNIX) as monitor:
            connect_uart(monitor, self.monitor_path, process)
            monitor.settimeout(5)
            with monitor.makefile("rb", buffering=0) as replies:
                self.monitor, self.replies = monitor, replies
                if "QMP" not in self.read_reply():
                    raise RuntimeError("QEMU did not open a QMP session")
                self.execute("qmp_capabilities")
                yield

    def read_reply(self):
        line = self.replies.readline()
        if not line:
            raise RuntimeError("QEMU closed the power monitor")
        return json.loads(line)

    def execute(self, command):
        message = json.dumps({"execute": command, "id": command}).encode()
        self.monitor.sendall(message + b"\r\n")
        while True:
            reply = self.read_reply()
            if reply.get("id") == command:
                if "return" not in reply:
                    raise RuntimeError(f"QMP {command}: {reply.get('error', reply)}")
                return

    def guest_reset(self):
        event = self.read_reply()
        return event.get("event") == "RESET" and event["data"]["guest"]

    def update(self, suspend=None, resume=None):
        event = self.events.recv(2)
        if event == b"\x00" and self.is_on:
            self.execute("stop")
            self.execute("system_reset")
            self.is_on = False
            print("SoC powered down on MCU PA11 low", flush=True)
            if suspend:
                suspend()
            return True
        # After reset the MCU may wait for the Linux UCOM handshake before raising PA11.
        source = RESUME_SOURCES.get(event)
        if source and not self.is_on:
            self.execute("cont")
            self.is_on = True
            print(f"SoC booting after {source}", flush=True)
            if resume:
                resume()
            return True
        return False
