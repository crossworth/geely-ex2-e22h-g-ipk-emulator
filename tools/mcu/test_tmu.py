import tempfile
import unittest
from pathlib import Path

from .probe import PROJECT, platform_script
from .test_support import run_renode_script


class TmuTest(unittest.TestCase):
    def test_lqfp64_trigger_pads(self):
        self.run_checks("CheckYuntuTMUPads", "Yuntu TMU pad checks passed")

    def test_guest_cim_trigger_deadline(self):
        self.run_checks("CheckYuntuCIMTriggerFromCPU", "Yuntu CIM guest trigger checks passed")

    def test_guest_cim_store_multiple_starts_one_pulse(self):
        self.run_checks("CheckYuntuCIMTriggerStoreMultiple", "CIM SWTRIG starts one pulse at the guest store")

    def test_guest_route_write_starts_adc_at_guest_time(self):
        self.run_checks("CheckYuntuTMURouteFromCPU", "Yuntu TMU guest route checks passed")

    def test_guest_stmia_routes_both_adcs_at_guest_time(self):
        self.run_checks("CheckYuntuTMUStoreMultiple", "Yuntu TMU guest STMIA route checks passed")

    def test_guest_pad_pull_starts_adc_at_guest_time(self):
        self.run_checks("CheckYuntuTMUPadPullFromCPU", "Yuntu PCTRL guest TMU trigger checks passed")

    def test_guest_stmia_raises_two_pad_inputs_once(self):
        self.run_checks("CheckYuntuPCTRLStoreMultiple", "Yuntu PCTRLB guest STMIA pad checks passed")

    def test_guest_ipc_gate_starts_adc_at_guest_time(self):
        self.run_checks("CheckYuntuTMUGateFromCPU", "Yuntu IPC guest TMU gate checks passed")

    def test_guest_mux_register_faults_when_ipc_gate_is_closed(self):
        self.run_checks("CheckYuntuTMUGuestGateFault", "TMU guest register access requires the IPC72 bus clock")

    def test_retained_routes_in_low_power(self):
        self.run_checks("CheckYuntuTMURoutesInLowPower", "Yuntu TMU low-power route checks passed")

    def run_checks(self, command, success):
        with tempfile.TemporaryDirectory(prefix="ipk-tmu-", dir="/tmp") as directory:
            scratch = Path(directory)
            checks = scratch / "YuntuTMUPadTests.cs"
            checks.symlink_to(PROJECT / "tests" / checks.name)
            script = scratch / "tmu.resc"
            script.write_text(platform_script(scratch) + f"""
include @{checks}
cpu IsHalted true
machine {command}
quit
""")
            run_renode_script(self, script, success)
