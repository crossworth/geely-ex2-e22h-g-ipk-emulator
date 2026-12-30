from binascii import crc_hqx
from io import BytesIO, StringIO
import unittest
from unittest.mock import call, patch

from .session import relay


class RelayTest(unittest.TestCase):
    def test_report_verified_app_versions_across_partial_uart_writes(self):
        def frame(version):
            message = b"\x91\x01\x0094243010211" + version + b" "
            return b"\x9f\x02\x14\x7d" + message + crc_hqx(message, 0).to_bytes(2, "big") + b"\x9f\x03"

        first, second = frame(b"1601"), frame(b"2101")
        data = [first.replace(b"1601", b"9999"), first[:8], first[8:], first, second, b""]
        with (patch("tools.mcu.session.os.set_blocking"),
              patch("tools.mcu.session.os.read", side_effect=data),
              patch("tools.mcu.session.os.write", side_effect=lambda fd, chunk: len(chunk)),
              patch("tools.mcu.session.select.select", return_value=([20], [], [])),
              patch("sys.stdout", new_callable=StringIO) as output):
            relay(10, 20, (), None, {})
        versions = [line.split()[-1] for line in output.getvalue().splitlines() if "version over UCOM" in line]
        self.assertEqual(versions, ["1601", "2101"])

    @patch("tools.mcu.session.os.set_blocking")
    @patch("tools.mcu.session.os.read", side_effect=[b"abcd", b"reply", b""])
    @patch("tools.mcu.session.os.write", side_effect=[2, BlockingIOError(), 2, 5])
    @patch("tools.mcu.session.select.select", side_effect=[
        ([10], [], []),
        ([], [20], []),
        ([20], [20], []),
        ([10], [], []),
    ])
    def test_immediate_copy_retains_partial_writes(self, select, write, read, _):
        captures = {10: BytesIO(), 20: BytesIO()}

        with patch("sys.stdout", new_callable=StringIO):
            relay(10, 20, (), None, captures)

        self.assertEqual(select.call_args_list, [
            call([10, 20], [], [], 0.1),
            call([20], [20], [], 0.1),
            call([20], [20], [], 0.1),
            call([10, 20], [], [], 0.1),
        ])
        self.assertEqual(write.call_args_list, [
            call(20, b"abcd"), call(20, b"cd"), call(20, b"cd"), call(10, b"reply"),
        ])
        self.assertEqual(read.call_args_list, [call(10, 4096), call(20, 4096), call(10, 4096)])
        self.assertEqual(captures[10].getvalue(), b"abcd")
        self.assertEqual(captures[20].getvalue(), b"reply")
