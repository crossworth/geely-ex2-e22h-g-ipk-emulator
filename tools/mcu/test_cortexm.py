import tempfile
import unittest
from pathlib import Path

from .firmware import FirmwareImages
from .probe import BANK_BYTES, PROJECT, platform_script, reset_script
from .test_support import run_renode_script


PLATFORM = """
cpu: CPU.{cpu} @ sysbus
    cpuType: "cortex-m33"
    nvic: nvic

nvic: IRQControllers.{nvic} @ sysbus 0xE000E000
    systickFrequency: 48000000
    IRQ -> cpu@0

ram: Memory.MappedMemory @ sysbus 0x20000000
    size: 0x00010000
"""


class CortexMTest(unittest.TestCase):
    def test_wfe_requires_a_new_pending_transition(self):
        self.run_check("CheckYuntuCortexMWfe", "WFE pending-transition checks passed")

    def test_exception_entry_supplies_a_wfe_event(self):
        for tail_chain in (False, True):
            with self.subTest(tail_chain=tail_chain):
                check = f"CheckYuntuExceptionEntryEvent {str(tail_chain).lower()}"
                self.run_check(check, "Cortex-M33 exception entry event checks passed",
                               source="YuntuExceptionEventTests.cs")

    def test_ipk_identification_and_priority_bits(self):
        self.run_check("CheckYuntuCortexMIdentification", "Cortex-M33 identification and priority checks passed",
                       nvic="YuntuNVIC")

    def test_ipk_nvic_limits_external_interrupts_to_implemented_groups(self):
        self.run_check("CheckYuntuNVICInterruptRange", "ME05 NVIC interrupt range checks passed", nvic="YuntuNVIC")

    def test_ipk_nvic_icsr_reports_external_pending_interrupts(self):
        self.run_check("CheckYuntuNVICExternalPending", "ME05 NVIC external pending checks passed", nvic="YuntuNVIC")

    def test_ipk_nvic_icsr_clear_recomputes_irq(self):
        self.run_check("CheckYuntuNVICSystemPendingClear", "ME05 NVIC system pending clear checks passed",
                       nvic="YuntuNVIC")

    def test_ipk_nvic_external_irq_level_resampled_on_return(self):
        self.run_check("CheckYuntuNVICExternalInterruptReturn", "ME05 NVIC external interrupt return checks passed",
                       nvic="YuntuNVIC")

    def test_ipk_nmi_pin_routing_and_deep_sleep_wake(self):
        self.run_check("CheckYuntuExternalNMI", "ME05 PD3 external NMI checks passed", full_platform=True)

    def test_ipk_fpu_exception_outputs_and_irq(self):
        self.run_check("CheckYuntuFPUInterrupt", "ME05 FPU IRQ17 checks passed", full_platform=True)

    def test_ipk_chip_identity_is_read_only_and_survives_reset(self):
        with tempfile.TemporaryDirectory(prefix="ipk-chip-id-", dir="/tmp") as directory:
            source = Path(directory)
            pflash, dflash, uid = (source / name for name in ("program.bin", "data.bin", "CIM identity.bin"))
            pflash.write_bytes(b"\xff" * (2 * BANK_BYTES))
            dflash.write_bytes(b"\xff" * (256 * 1024))
            uid.write_bytes(bytes(range(16)))
            for supplied in (True, False):
                with self.subTest(supplied=supplied):
                    firmware = FirmwareImages(pflash, dflash, uid=uid if supplied else None)
                    self.run_check(f"CheckYuntuCIMIdentity {str(supplied).lower()}",
                                   "ME05 read-only CIM identity checks passed", firmware=firmware)

    def test_basepri_max_ignores_unimplemented_priority_bits(self):
        self.run_check("CheckYuntuCortexMBasepri", "Cortex-M33 BASEPRI priority checks passed",
                       cpu="YuntuCortexM", nvic="YuntuNVIC")

    def test_ipk_cfsr_subword_clears_only_written_bits(self):
        self.run_check("CheckYuntuCFSRSubwordWrite", "ME05 CFSR subword write checks passed", nvic="YuntuNVIC")

    def test_thumb16_stack_limit_fault(self):
        for scenario in ("sub-usagefault", "push-usagefault", "sub-hardfault"):
            with self.subTest(scenario=scenario):
                self.run_check(f'CheckYuntuCortexMStackLimit "{scenario}"', "Cortex-M33 stack limit checks passed")

    def test_stack_arithmetic_respects_limit(self):
        for form in ("plain-immediate", "modified-immediate", "flag-setting",
                     "shifted-register", "negative-addend", "short-negative-addend"):
            with self.subTest(form=form):
                self.run_check(f'CheckYuntuCortexMStackArithmetic "{form}"',
                               "Cortex-M33 stack arithmetic checks passed")

    def test_thumb2_stack_transfers_respect_limit(self):
        for form in ("push-multiple", "pop-multiple", "push-single", "pop-single"):
            with self.subTest(form=form):
                self.run_check(f'CheckYuntuCortexMWideStackTransfers "{form}"',
                               "Cortex-M33 wide stack transfer checks passed")

    def test_stack_move_respects_limit(self):
        for form in ("narrow-psp", "wide-psp", "wide-msp"):
            with self.subTest(form=form):
                self.run_check(f'CheckYuntuCortexMStackMove "{form}"', "Cortex-M33 stack move checks passed")

    def test_indexed_stack_transfers_respect_limit(self):
        for form in ("store-byte", "load-signed-halfword", "store-doubleword", "load-doubleword"):
            with self.subTest(form=form):
                self.run_check(f'CheckYuntuCortexMIndexedStackTransfers "{form}"',
                               "Cortex-M33 indexed stack transfer checks passed")

    def test_floating_stack_transfers_respect_limit(self):
        for form in ("vpush", "vpop"):
            with self.subTest(form=form):
                self.run_check(f'CheckYuntuCortexMFloatingStackTransfers "{form}"',
                               "Cortex-M33 floating-point stack transfer checks passed")

    def test_basic_exception_stacking_respects_limit(self):
        for scenario in ("PSP", "MSP", "HardFault", "deferred", "exact", "aligned"):
            with self.subTest(scenario=scenario):
                self.run_check(f'CheckYuntuCortexMExceptionStacking "{scenario}"',
                               "Cortex-M33 exception stacking limit checks passed")

    def test_floating_exception_stacking_respects_limit(self):
        for scenario in ("eager-exact", "eager-overflow", "lazy-exact", "lazy-integer-overflow", "lazy-floating-overflow"):
            with self.subTest(scenario=scenario):
                self.run_check(f'CheckYuntuCortexMFloatingExceptionStacking "{scenario}"',
                               "Cortex-M33 floating-point exception stacking checks passed")

    def test_floating_exception_return_checks_target_privilege(self):
        for scenario in ("eager-privileged", "eager-unprivileged", "lazy-saved-unprivileged", "lazy-live-unprivileged"):
            with self.subTest(scenario=scenario):
                self.run_check(f'CheckYuntuCortexMFloatingExceptionReturn "{scenario}"',
                               "Cortex-M33 floating-point exception return checks passed")

    def test_lazy_floating_preservation_checks_owner_privilege(self):
        for scenario in ("privileged-restricted", "unprivileged-full", "unprivileged-restricted"):
            with self.subTest(scenario=scenario):
                self.run_check(f'CheckYuntuCortexMLazyFloatingPermission "{scenario}"',
                               "Cortex-M33 lazy floating-point permission checks passed")

    def test_eager_floating_stacking_checks_interrupted_privilege(self):
        for scenario in ("privileged-restricted", "unprivileged-restricted", "disabled-escalated"):
            with self.subTest(scenario=scenario):
                self.run_check(f'CheckYuntuCortexMEagerFloatingPermission "{scenario}"',
                               "Cortex-M33 eager floating-point permission checks passed")

    def test_exception_stacking_uses_interrupted_mpu_privilege(self):
        for scenario in ("privileged-basic", "unprivileged-basic", "unprivileged-eager"):
            with self.subTest(scenario=scenario):
                self.run_check(f'CheckYuntuCortexMExceptionStackPrivilege "{scenario}"',
                               "Cortex-M33 exception stack privilege checks passed")

    def test_exception_transitions_clear_local_exclusive_monitor(self):
        self.run_check("CheckYuntuCortexMExceptionExclusiveMonitor", "Cortex-M33 exception exclusive monitor checks passed")

    def test_unaligned_exclusive_transfers_raise_precise_usagefault(self):
        self.run_check("CheckYuntuCortexMExclusiveAlignment", "Cortex-M33 exclusive alignment checks passed")

    def test_cpu_reset_clears_local_exclusive_monitor(self):
        self.run_check("CheckYuntuCortexMResetExclusiveMonitor", "Cortex-M33 reset exclusive monitor checks passed")

    def test_reset_sets_main_extension_link_register(self):
        self.run_check("CheckYuntuCortexMResetLinkRegister", "Cortex-M33 reset link register checks passed")

    def test_stack_special_registers_require_privilege(self):
        self.run_check("CheckYuntuCortexMStackRegisterPrivilege", "Cortex-M33 stack register privilege checks passed")

    def test_faultmask_cannot_be_set_at_negative_execution_priority(self):
        self.run_check("CheckYuntuCortexMFaultmaskPriority", "Cortex-M33 FAULTMASK priority checks passed")

    def test_xpsr_instructions_hide_execution_state_and_preserve_frame(self):
        self.run_check("CheckYuntuCortexMXpsrInstructions", "Cortex-M33 xPSR instruction checks passed")

    def test_dsp_ge_flag_writes_and_exception_round_trip(self):
        self.run_check("CheckYuntuCortexMDspGe", "Cortex-M33 DSP GE checks passed")

    def test_ipk_mpu_exposes_sixteen_functional_regions(self):
        self.run_check("CheckYuntuCortexMMPURegions", "ME05 MPU region count and protection checks passed", full_platform=True)

    def test_ipk_itm_emits_guest_stimulus_packets(self):
        self.run_check("CheckYuntuITMStimulus", "ME05 ITM stimulus checks passed",
                       full_platform=True, source="YuntuITMTests.cs")

    def test_ipk_itm_applies_guest_privilege_mask(self):
        self.run_check("CheckYuntuITMUnprivilegedStimulus", "ME05 ITM privilege checks passed",
                       full_platform=True, source="YuntuITMTests.cs")

    def test_ipk_itm_emits_synchronization_packets(self):
        self.run_check("CheckYuntuITMSynchronization", "ME05 ITM synchronization checks passed",
                       full_platform=True, source="YuntuITMSynchronizationTests.cs")

    def test_ipk_itm_emits_local_timestamps(self):
        self.run_check("CheckYuntuITMTimestamps", "ME05 ITM local timestamp checks passed",
                       full_platform=True, source="YuntuITMTimestampTests.cs")

    def test_ipk_dwt_emits_exception_trace_packets(self):
        self.run_check("CheckYuntuDWTExceptionTrace", "ME05 DWT exception trace checks passed",
                       full_platform=True, source="YuntuITMTests.cs")

    def test_ipk_dwt_emits_data_trace_packets(self):
        self.run_check("CheckYuntuDWTDataTrace", "ME05 DWT data trace checks passed",
                       full_platform=True, source="YuntuITMTests.cs")

    def test_ipk_dwt_emits_cycle_trace_packets(self):
        self.run_check("CheckYuntuDWTCycleTrace", "ME05 DWT cycle trace checks passed",
                       full_platform=True, source="YuntuITMTests.cs")

    def test_ipk_dwt_emits_linked_data_trace_packets(self):
        self.run_check("CheckYuntuDWTLinkedDataTrace", "ME05 DWT linked data trace checks passed",
                       full_platform=True, source="YuntuDWTLinkedTraceTests.cs")

    def test_ipk_dwt_emits_instruction_range_trace_packets(self):
        self.run_check("CheckYuntuDWTInstructionRangeTrace", "ME05 DWT instruction range trace checks passed",
                       full_platform=True, source="YuntuDWTLinkedTraceTests.cs")

    def test_ipk_dwt_unstack_fault_trace_omits_return(self):
        self.run_check("CheckYuntuDWTUnstackFaultTrace", "ME05 DWT unstack fault trace checks passed",
                       full_platform=True, source="YuntuITMTests.cs")

    def test_ipk_dwt_counts_core_clock_cycles(self):
        self.run_check("CheckYuntuDWTCycleCount", "ME05 DWT cycle count checks passed",
                       full_platform=True, source="YuntuDWTTests.cs")

    def test_ipk_dwt_counts_regular_processor_sleep(self):
        self.run_check("CheckYuntuDWTSleepCount", "ME05 DWT sleep count checks passed",
                       full_platform=True, source="YuntuDWTSleepTests.cs")

    def test_ipk_dwt_emits_itm_sleep_overflow_packets(self):
        self.run_check("CheckYuntuDWTSleepTrace", "ME05 DWT sleep trace checks passed",
                       full_platform=True, source="YuntuDWTSleepTraceTests.cs")

    def test_ipk_dwt_post_counter_emits_cycle_events(self):
        self.run_check("CheckYuntuDWTPostCounter", "ME05 DWT POSTCNT checks passed",
                       full_platform=True, source="YuntuDWTPostCounterTests.cs")

    def test_ipk_dwt_emits_periodic_pc_samples(self):
        self.run_check("CheckYuntuDWTPeriodicPC", "ME05 DWT periodic PC sample checks passed",
                       full_platform=True, source="YuntuDWTPeriodicPCTests.cs")

    def test_ipk_dwt_reports_elapsed_cycles_to_guest(self):
        self.run_check("CheckYuntuDWTGuestCycleCount", "ME05 guest DWT cycle count checks passed",
                       full_platform=True, source="YuntuDWTTests.cs")

    def test_ipk_dwt_cycle_comparator(self):
        self.run_check("CheckYuntuDWTCycleMatch", "ME05 DWT cycle match checks passed",
                       full_platform=True, source="YuntuDWTTests.cs")

    def test_ipk_dwt_cycle_match_pends_debug_monitor(self):
        self.run_check("CheckYuntuDWTDebugEvent", "ME05 DWT DebugMonitor checks passed",
                       full_platform=True, source="YuntuDWTTests.cs")

    def test_ipk_dwt_restores_cycle_deadline(self):
        self.run_check("CheckYuntuDWTSnapshot", "ME05 DWT snapshot checks passed",
                       full_platform=True, source="YuntuDWTTests.cs")

    def test_ipk_dwt_instruction_watchpoints(self):
        self.run_check("CheckYuntuDWTInstructionWatchpoints", "ME05 DWT instruction watchpoint checks passed",
                       full_platform=True, source="YuntuDWTTests.cs")

    def test_ipk_dwt_instruction_watchpoint_pends_debug_monitor(self):
        self.run_check("CheckYuntuDWTInstructionDebugEvent false", "ME05 DWT instruction debug event checks passed",
                       full_platform=True, source="YuntuDWTTests.cs")

    def test_ipk_dwt_instruction_watchpoint_wakes_wfi(self):
        self.run_check("CheckYuntuDWTInstructionDebugEvent true", "ME05 DWT instruction debug event checks passed",
                       full_platform=True, source="YuntuDWTTests.cs")

    def test_ipk_dwt_instruction_watchpoint_coexists_with_debugger(self):
        self.run_check("CheckYuntuDWTInstructionWithDebugger", "ME05 DWT debugger coexistence checks passed",
                       full_platform=True, source="YuntuDWTTests.cs")

    def test_ipk_dwt_retains_state_across_software_reset(self):
        self.run_check("CheckYuntuDWTResetDomains", "ME05 DWT reset domain checks passed",
                       full_platform=True, source="YuntuDWTTests.cs")

    def test_ipk_dwt_rejects_unprivileged_guest_access(self):
        for write in (False, True):
            with self.subTest(write=write):
                check = f"CheckYuntuDWTPrivilegedAccess {str(write).lower()}"
                self.run_check(check, "ME05 DWT privilege checks passed",
                               full_platform=True, source="YuntuDWTTests.cs")

    def test_ipk_dwt_data_watchpoints(self):
        self.run_check("CheckYuntuDWTDataWatchpoints", "ME05 DWT data watchpoint checks passed",
                       full_platform=True, source="YuntuDWTTests.cs")

    def test_ipk_dwt_data_watchpoint_pends_debug_monitor(self):
        self.run_check("CheckYuntuDWTDataDebugEvent false", "ME05 DWT data debug event checks passed",
                       full_platform=True, source="YuntuDWTTests.cs")

    def test_ipk_dwt_data_watchpoint_finishes_multiple_load(self):
        self.run_check("CheckYuntuDWTDataDebugEvent true", "ME05 DWT data debug event checks passed",
                       full_platform=True, source="YuntuDWTTests.cs")

    def test_ipk_dwt_cycle_match_halts(self):
        self.run_check("CheckYuntuDWTCycleHaltingDebug", "ME05 DWT architectural halt checks passed",
                       full_platform=True, source="YuntuDWTHaltingTests.cs")

    def test_ipk_dwt_scheduled_cycle_match_halts(self):
        self.run_check("CheckYuntuDWTScheduledCycleHaltingDebug", "ME05 DWT architectural halt checks passed",
                       full_platform=True, source="YuntuDWTHaltingTests.cs")

    def test_ipk_dwt_instruction_match_halts(self):
        self.run_check("CheckYuntuDWTInstructionHaltingDebug", "ME05 DWT architectural halt checks passed",
                       full_platform=True, source="YuntuDWTHaltingTests.cs")

    def test_ipk_dwt_branch_match_halts_at_destination(self):
        self.run_check("CheckYuntuDWTBranchHaltingDebug", "ME05 DWT architectural halt checks passed",
                       full_platform=True, source="YuntuDWTHaltingTests.cs")

    def test_ipk_dwt_halts_after_exception_return(self):
        self.run_check("CheckYuntuDWTExceptionReturnHaltingDebug", "ME05 DWT architectural halt checks passed",
                       full_platform=True, source="YuntuDWTHaltingTests.cs")

    def test_ipk_dwt_data_match_halts_after_full_access(self):
        for load in (False, True):
            with self.subTest(load=load):
                check = f"CheckYuntuDWTDataHaltingDebug {str(load).lower()}"
                self.run_check(check, "ME05 DWT architectural halt checks passed",
                               full_platform=True, source="YuntuDWTHaltingTests.cs")

    def test_ipk_dwt_rejects_faulted_data_access(self):
        self.run_check("CheckYuntuDWTFaultedDataAccess", "ME05 DWT faults and host access checks passed",
                       full_platform=True, source="YuntuDWTFaultTests.cs")

    def test_ipk_dwt_traces_nested_exception_return(self):
        self.run_check("CheckYuntuDWTNestedExceptionTrace", "ME05 DWT nested exception trace checks passed",
                       full_platform=True, source="YuntuDWTNestedExceptionTraceTests.cs")

    def test_ipk_dwt_keeps_successful_access_before_fault(self):
        for fault, bus_fault in (("MemManage", False), ("BusFault", True)):
            with self.subTest(fault=fault):
                check = f"CheckYuntuDWTPartialDataAccess {str(bus_fault).lower()}"
                self.run_check(check, "ME05 DWT partial data access checks passed",
                               full_platform=True, source="YuntuDWTFaultTests.cs")

    def test_ipk_dwt_traces_completed_load_before_bus_fault(self):
        self.run_check("CheckYuntuDWTPartialLoadTrace", "ME05 DWT partial load trace checks passed",
                       full_platform=True, source="YuntuDWTDataTransferTraceTests.cs")

    def test_ipk_dwt_traces_stacked_pc_for_exception_entry(self):
        self.run_check("CheckYuntuDWTStackingTrace", "ME05 DWT exception stacking trace checks passed",
                       full_platform=True, source="YuntuDWTDataTransferTraceTests.cs")

    def test_ipk_dwt_traces_bx_lr_pc_for_exception_return(self):
        self.run_check("CheckYuntuDWTUnstackingTrace", "ME05 DWT exception unstacking trace checks passed",
                       full_platform=True, source="YuntuDWTDataTransferTraceTests.cs")

    def test_ipk_dwt_traces_fp_pc_for_lazy_preservation(self):
        self.run_check("CheckYuntuDWTLazyPreservationTrace", "ME05 DWT lazy FP preservation trace checks passed",
                       full_platform=True, source="YuntuDWTDataTransferTraceTests.cs")

    def test_ipk_dwt_halts_at_fault_handler_after_successful_access(self):
        self.run_check("CheckYuntuDWTPartialDataHalt", "ME05 DWT partial data halt checks passed",
                       full_platform=True, source="YuntuDWTFaultTests.cs")

    def test_ipk_dwt_exception_stack_write_halts_after_entry(self):
        self.run_check("CheckYuntuDWTExceptionStackHaltingDebug", "ME05 DWT exception stack halting checks passed",
                       full_platform=True, source="YuntuDWTStackTests.cs")

    def test_ipk_dwt_exception_unstack_read_halts_after_return(self):
        self.run_check("CheckYuntuDWTExceptionUnstackHaltingDebug", "ME05 DWT exception stack halting checks passed",
                       full_platform=True, source="YuntuDWTStackTests.cs")

    def test_ipk_dwt_exception_stack_uses_interrupted_priority(self):
        self.run_check("CheckYuntuDWTExceptionStackMonitorPriority", "ME05 DWT stack DebugMonitor priority checks passed",
                       full_platform=True, source="YuntuDWTStackTests.cs")

    def test_ipk_debug_monitor_late_arrival_reuses_pendsv_frame(self):
        self.run_check("CheckYuntuDebugMonitorLateArrival", "ME05 DebugMonitor late arrival checks passed",
                       full_platform=True, source="YuntuLateArrivalTests.cs")

    def test_ipk_external_irq_late_arrival_respects_group_priority(self):
        for same_group in (False, True):
            with self.subTest(same_group=same_group):
                check = f"CheckYuntuExternalIRQLateArrival {str(same_group).lower()}"
                self.run_check(check, "ME05 external IRQ late arrival checks passed",
                               full_platform=True, source="YuntuLateArrivalTests.cs")

    def test_ipk_dwt_lazy_floating_stack_write(self):
        for halting_debug in (True, False):
            with self.subTest(halting_debug=halting_debug):
                check = f"CheckYuntuDWTLazyStack {str(halting_debug).lower()}"
                self.run_check(check, "ME05 DWT lazy FP stack checks passed",
                               full_platform=True, source="YuntuDWTLazyStackTests.cs")

    def test_ipk_fpb_registers_and_reset(self):
        self.run_check("CheckYuntuFPBRegisters", "ME05 FPB registers and reset checks passed",
                       full_platform=True, source="YuntuFPBRegistersTests.cs")

    def test_ipk_fpb_rejects_unprivileged_guest_access(self):
        self.run_check("CheckYuntuFPBPrivilegedAccess", "ME05 FPB privilege checks passed",
                       full_platform=True, source="YuntuFPBRegistersTests.cs")

    def test_ipk_breakpoint_routes_to_debug_monitor(self):
        self.run_check("CheckYuntuBreakpoint true false", "ME05 BKPT dispatch checks passed",
                       full_platform=True, source="YuntuBreakpointTests.cs")

    def test_ipk_breakpoint_escalates_to_hard_fault(self):
        for monitor_enabled in (False, True):
            with self.subTest(monitor_enabled=monitor_enabled):
                enabled = str(monitor_enabled).lower()
                self.run_check(f"CheckYuntuBreakpoint {enabled} {enabled}", "ME05 BKPT dispatch checks passed",
                               full_platform=True, source="YuntuBreakpointTests.cs")

    def test_ipk_breakpoint_executes_with_false_it_condition(self):
        self.run_check("CheckYuntuBreakpointInFalseIT", "ME05 BKPT dispatch checks passed",
                       full_platform=True, source="YuntuBreakpointTests.cs")

    def test_ipk_breakpoint_locks_up_inside_nmi(self):
        self.run_check("CheckYuntuBreakpointLockupInNMI", "ME05 BKPT NMI lockup checks passed",
                       full_platform=True, source="YuntuBreakpointTests.cs")

    def test_ipk_breakpoint_routes_after_restoring_snapshot(self):
        self.run_check("CheckYuntuBreakpointAfterSnapshot", "ME05 BKPT dispatch checks passed",
                       full_platform=True, source="YuntuBreakpointTests.cs")

    def test_ipk_breakpoint_halts_with_architectural_debug_enabled(self):
        self.run_check("CheckYuntuBreakpointHaltingDebug", "ME05 BKPT halting debug checks passed",
                       full_platform=True, source="YuntuBreakpointTests.cs")

    def test_ipk_fpb_halts_before_matched_instruction(self):
        for wide in (False, True):
            with self.subTest(wide=wide):
                check = f"CheckYuntuFPBHaltingDebug {str(wide).lower()}"
                self.run_check(check, "ME05 FPB architectural halt checks passed",
                               full_platform=True, source="YuntuFPBTests.cs")

    def test_ipk_fpb_preserves_false_it_state(self):
        for monitor in (False, True):
            with self.subTest(monitor=monitor):
                check = f"CheckYuntuFPBFalseIT {str(monitor).lower()}"
                self.run_check(check, "ME05 FPB false IT checks passed",
                               full_platform=True, source="YuntuFPBTests.cs")

    def test_ipk_fpb_precedes_invalid_state(self):
        self.run_check("CheckYuntuFPBPrecedesInvalidState", "ME05 FPB before INVSTATE checks passed",
                       full_platform=True, source="YuntuFPBTests.cs")

    def test_ipk_debug_register_transfers(self):
        self.run_check("CheckYuntuDebugRegisterTransfers", "ME05 debug register transfer checks passed",
                       full_platform=True, source="YuntuDebugRegisterTests.cs")

    def test_ipk_debug_steps_through_exceptions(self):
        for pending_nmi, name in ((True, "NMI"), (False, "SVC")):
            with self.subTest(exception=name):
                check = f"CheckYuntuDebugExceptionStep {str(pending_nmi).lower()}"
                self.run_check(check, f"ME05 {name} halting step checks passed",
                               full_platform=True, source="YuntuDebugExceptionStepTests.cs")

    def test_ipk_debug_masks_configurable_interrupts(self):
        self.run_check("CheckYuntuDebugInterruptMask", "ME05 C_MASKINTS checks passed",
                       full_platform=True, source="YuntuDebugInterruptMaskTests.cs")

    def test_ipk_debug_single_step(self):
        self.run_check("CheckYuntuDebugSingleStep", "ME05 single-step debug checks passed",
                       full_platform=True, source="YuntuDebugStepTests.cs")

    def test_ipk_vector_catch_stops_before_fault_handler(self):
        self.run_check("CheckYuntuFaultVectorCatch true true", "ME05 fault vector catch checks passed",
                       full_platform=True, source="YuntuVectorCatchTests.cs")

    def test_ipk_vector_catch_requires_debug_enable_and_matching_fault(self):
        for debug_enabled, matching_flag in ((False, True), (True, False)):
            with self.subTest(debug_enabled=debug_enabled, matching_flag=matching_flag):
                enabled, matching = str(debug_enabled).lower(), str(matching_flag).lower()
                self.run_check(f"CheckYuntuFaultVectorCatch {enabled} {matching}", "ME05 fault vector catch checks passed",
                               full_platform=True, source="YuntuVectorCatchTests.cs")

    def test_ipk_vector_catch_stops_before_hard_fault_handler(self):
        self.run_check("CheckYuntuHardFaultVectorCatch", "ME05 HardFault vector catch checks passed",
                       full_platform=True, source="YuntuVectorCatchTests.cs")

    def test_ipk_hard_fault_vector_catch_respects_retained_fault_status(self):
        for clear_forced, catch_vector_error in ((False, False), (True, False), (True, True)):
            with self.subTest(clear_forced=clear_forced, catch_vector_error=catch_vector_error):
                clear, catch = str(clear_forced).lower(), str(catch_vector_error).lower()
                check = f"CheckYuntuHardFaultVectorCatchStickySyndromes {clear} {catch}"
                self.run_check(check, "ME05 HardFault sticky vector catch checks passed",
                               full_platform=True, source="YuntuHardFaultVectorCatchTests.cs")

    def test_ipk_vector_catch_respects_retained_fault_status(self):
        for clear_previous in (False, True):
            with self.subTest(clear_previous=clear_previous):
                check = f"CheckYuntuVectorCatchFaultStatus {str(clear_previous).lower()}"
                self.run_check(check, "ME05 vector catch fault status checks passed",
                               full_platform=True, source="YuntuVectorCatchTests.cs")

    def test_ipk_vector_catch_stops_before_software_reset_handler(self):
        self.run_check("CheckYuntuResetVectorCatch", "ME05 reset vector catch checks passed",
                       full_platform=True, source="YuntuVectorCatchTests.cs")

    def run_check(self, check, success, *, cpu="CortexM", nvic="NVIC", full_platform=False, firmware=None,
                  source="YuntuCortexMTests.cs"):
        with tempfile.TemporaryDirectory(prefix="ipk-cortex-m-", dir="/tmp") as directory:
            scratch = Path(directory)
            checks = scratch / source
            checks.symlink_to(PROJECT / "tests" / checks.name)
            if firmware is not None:
                setup = reset_script(scratch, firmware, "A")
            elif full_platform:
                setup = platform_script(scratch)
            else:
                platform = scratch / "cortex-m.repl"
                platform.write_text(PLATFORM.format(cpu=cpu, nvic=nvic))
                sources = [source for source in (cpu, nvic) if source.startswith("Yuntu")]
                for peripheral in sources:
                    (scratch / f"{peripheral}.cs").symlink_to(PROJECT / f"{peripheral}.cs")
                include = "include " + " ".join(f"@{scratch / peripheral}.cs" for peripheral in sources) + "\n" if sources else ""
                setup = include + f'mach create "Cortex-M"\nmachine LoadPlatformDescription @{platform}\n'
            script = scratch / "cortex-m.resc"
            script.write_text(setup + f"include @{checks}\nmachine {check}\nquit\n")
            run_renode_script(self, script, success, timeout=15)
