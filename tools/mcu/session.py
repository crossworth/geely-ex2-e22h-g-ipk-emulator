from binascii import crc_hqx
from contextlib import ExitStack, contextmanager
import os
import re
import select
import socket
import subprocess
import time
import tty

from .probe import print_renode_capabilities, reset_script, write_renode_config


CAN_BUSES = (0, 1)
VERSION_FRAME = re.compile(rb"\x9f\x02\x14\x7d(\x91\x01.94243010211([0-9]{4}) )(.{2})\x9f\x03", re.DOTALL)
VERSION_FRAME_SIZE = 27


def stop(process):
    if process.poll() is None:
        process.terminate()
        try:
            process.wait(timeout=5)
        except subprocess.TimeoutExpired:
            process.kill()
            process.wait()


def wait_for(endpoint, process):
    deadline = time.monotonic() + 20
    while not endpoint.exists():
        if process.poll() is not None or time.monotonic() >= deadline:
            raise RuntimeError(f"{endpoint.name} did not appear")
        time.sleep(0.025)


def connect_uart(connection, endpoint, process):
    deadline = time.monotonic() + 20
    while True:
        try:
            connection.connect(str(endpoint))
            return
        except (FileNotFoundError, ConnectionRefusedError) as error:
            if process.poll() is not None or time.monotonic() >= deadline:
                raise RuntimeError(f"{endpoint.name} did not accept connections") from error
            time.sleep(0.025)


def relay(mcu, soc, processes, seconds, captures, *, power=None, update_power=None,
          renderer_poll=None, on_reset=None):
    other = {mcu: soc, soc: mcu}
    pending = {mcu: b"", soc: b""}
    forwarded = {mcu: 0, soc: 0}
    version = None
    tail = b""
    os.set_blocking(mcu, False)
    os.set_blocking(soc, False)
    deadline = time.monotonic() + seconds if seconds is not None else float("inf")

    def flush(fd):
        nonlocal version, tail
        data = pending[fd]
        try:
            count = os.write(fd, data)
        except BlockingIOError:
            return
        source = other[fd]
        if captures:
            captures[source].write(data[:count])
        if source == soc:
            # The Linux version report can span multiple UART writes.
            stream = tail + data[:count]
            for message, reported, crc in VERSION_FRAME.findall(stream):
                if reported != version and crc_hqx(message, 0) == int.from_bytes(crc, "big"):
                    version = reported
                    print(f"Linux app version over UCOM: {version.decode('ascii')}", flush=True)
            tail = stream[-(VERSION_FRAME_SIZE - 1):]
        forwarded[source] += count
        pending[fd] = data[count:]

    try:
        while (time.monotonic() < deadline and all(p.poll() is None for p in processes)
               and (renderer_poll is None or renderer_poll() is None)):
            readers = [fd for fd in other if not pending[other[fd]]]
            writers = [fd for fd in other if pending[fd]]
            if power and power.events:
                readers.append(power.events)
            if on_reset:
                readers.append(power.monitor)
            ready, writable, _ = select.select(readers, writers, [], 0.1)
            if power and power.events in ready:
                ready.remove(power.events)
                if update_power():
                    pending[mcu] = pending[soc] = b""
                    continue
            if on_reset and power.monitor in ready:
                ready.remove(power.monitor)
                if power.guest_reset() and power.is_on:
                    pending[mcu] = pending[soc] = b""
                    on_reset()
                    continue
            for fd in writable:
                flush(fd)
            for fd in ready:
                try:
                    data = os.read(fd, 4096)
                except BlockingIOError:
                    continue
                if not data:
                    return
                if not power or power.is_on:
                    destination = other[fd]
                    pending[destination] = data
                    flush(destination)
    finally:
        print(f"UCOM bytes forwarded: MCU → SoC {forwarded[mcu]}, SoC → MCU {forwarded[soc]}", flush=True)


@contextmanager
def start_mcu(scratch, renode_path, firmware, bank, log_path=None, *, can_directory=None, trace_can=None,
              dflash_state=None, pflash_state=None, gpio_path=None, power_path=None, spi_path=None, backlight_path=None,
              adas_scene=False, overspeed_warning=None):
    terminal = scratch / "ucom.tty"
    script = scratch / "mcu.resc"
    can_paths = [(bus, can_directory / f"can{bus}.sock") for bus in CAN_BUSES] if can_directory else []
    open_can = "".join(f'sysbus.can{bus} OpenHostInput "{path}"\n' for bus, path in can_paths)
    traces = []
    if trace_can:
        trace_can.mkdir()
        trace_path = scratch / "can-trace"
        trace_path.symlink_to(trace_can.resolve(), target_is_directory=True)
        for bus in CAN_BUSES:
            name = f"can{bus}"
            basename = f"{name}.log"
            traces.append(trace_can / basename)
            open_can += f'sysbus.{name} OpenHostTrace "{trace_path / basename}" "{name}"\n'
    open_gpio = f'sysbus.boardInputs OpenHostInput "{gpio_path}"\n' if gpio_path else ""
    monitor_power = f'sysbus.boardInputs ConnectSocPower "{power_path}"\n' if power_path else ""
    monitor_backlight = f'sysbus.boardInputs ConnectBacklight "{backlight_path}"\n' if backlight_path else ""
    open_spi = f'sysbus.spiLink OpenHostLink "{spi_path}"\n' if spi_path else ""
    script.write_text(reset_script(scratch, firmware, bank, dflash_state=dflash_state,
                                  pflash_state=pflash_state,
                                  adas_scene=adas_scene, overspeed_warning=overspeed_warning) + f'''
cpu GetRuntimeCapabilities
emulation CreateUartPtyTerminal "ucom" "{terminal}" true
connector Connect sysbus.socUart ucom
{open_can}{open_spi}{open_gpio}{monitor_power}{monitor_backlight}logLevel 3
start
''')
    log_path = log_path or scratch / "mcu.log"
    with ExitStack() as cleanup:
        log = cleanup.enter_context(log_path.open("x"))
        renode = subprocess.Popen([renode_path, "--plain", "--disable-gui", "--console",
                                   "--config", write_renode_config(scratch), script],
                                  stdin=subprocess.PIPE, stdout=log, stderr=subprocess.STDOUT,
                                  start_new_session=True)
        cleanup.callback(renode.stdin.close)
        cleanup.callback(stop, renode)
        try:
            wait_for(terminal, renode)
            if gpio_path:
                wait_for(gpio_path, renode)
            if spi_path:
                wait_for(spi_path, renode)
            for _, path in can_paths:
                wait_for(path, renode)
            for path in traces:
                wait_for(path, renode)
        except RuntimeError as error:
            raise RuntimeError(f"{error}\n{log_path.read_text(errors='replace')[-2000:]}") from error
        print_renode_capabilities(renode_path, log_path.read_text(errors="replace"))
        mcu = os.open(terminal, os.O_RDWR | os.O_NOCTTY)
        cleanup.callback(os.close, mcu)
        tty.setraw(mcu)
        yield renode, mcu


def bridge_to_vm(scratch, renode, mcu, qemu, window=None, *, can=False, trace=None, seconds=None,
                 renderer_poll=None, on_connected=None, power=None, update_power=None, on_reset=None):
    with ExitStack() as cleanup:
        connection = cleanup.enter_context(socket.socket(socket.AF_UNIX))
        connect_uart(connection, scratch / "ucom.sock", qemu)
        if power:
            cleanup.enter_context(power.attach(qemu))
            update_power = update_power or power.update
        print("UCOM connected to the original MCU", flush=True)
        gpio_path = scratch / "gpio.sock"
        if gpio_path.exists():
            print(f"IPK GPIO socket: {gpio_path}", flush=True)
        captures = {}
        if trace:
            trace.mkdir()
            captures[mcu] = cleanup.enter_context((trace / "mcu-to-soc.bin").open("xb", buffering=0))
            captures[connection.fileno()] = cleanup.enter_context((trace / "soc-to-mcu.bin").open("xb", buffering=0))
        if can:
            for bus in CAN_BUSES:
                print(f"IPK CAN{bus} socket: {scratch / f'can{bus}.sock'}", flush=True)
        if on_connected:
            on_connected()
        processes = tuple(process for process in (renode, qemu, window) if process is not None)
        relay(mcu, connection.fileno(), processes, seconds, captures, power=power,
              update_power=update_power, renderer_poll=renderer_poll, on_reset=on_reset)
        if renode.poll() is not None:
            raise RuntimeError(f"Renode exited with status {renode.returncode}")


