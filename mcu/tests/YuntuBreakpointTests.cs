using System;
using System.IO;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.IRQControllers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuBreakpointTests
    {
        public static void CheckYuntuBreakpoint(this IMachine machine, bool monitorEnabled, bool priorityMasked)
            => Check(machine, monitorEnabled, priorityMasked, inFalseIT: false);

        public static void CheckYuntuBreakpointInFalseIT(this IMachine machine)
            => Check(machine, monitorEnabled: true, priorityMasked: false, inFalseIT: true);

        public static void CheckYuntuBreakpointAfterSnapshot(this IMachine machine)
            => Check(machine, monitorEnabled: true, priorityMasked: false, inFalseIT: false, restoreSnapshot: true);

        public static void CheckYuntuBreakpointHaltingDebug(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            const uint stack = 0x20003000, dhcsr = 0xe000edf0, enableDebug = 0xa05f0001;
            const uint debugHalted = (1u << 17) | (1u << 1) | 1u;
            bus.WriteDoubleWord(VectorTable, stack);
            bus.WriteDoubleWord(VectorTable + 4, BreakpointPC | 1);
            bus.WriteDoubleWord(VectorTable + 4 * DebugMonitorVector, BreakpointHandler | 1);
            bus.WriteDoubleWord(DebugMonitorControl, MonitorEnable);
            bus.WriteDoubleWord(dhcsr, enableDebug);
            cpu.AssembleBlock(BreakpointPC, $@"
                bkpt #0x12
                ldr r0, =0x{Result:x}
                movs r1, #1
                str r1, [r0]
                b .");
            cpu.AssembleBlock(BreakpointHandler, $@"
                ldr r0, =0x{Result:x}
                movs r1, #2
                str r1, [r0]
                b .");
            cpu.VectorTableOffset = VectorTable;
            var emulation = EmulationManager.Instance.CurrentEmulation;
            var duration = TimeInterval.FromMicroseconds(100u);
            emulation.RunFor(duration);
            Equal(debugHalted, bus.ReadDoubleWord(dhcsr) & debugHalted, "BKPT enters architectural Debug state");
            Equal(BreakpointPC, (uint)cpu.PC.RawValue, "halting debug preserves the BKPT address");
            Equal(stack, (uint)cpu.SP.RawValue, "halting debug leaves the Thread stack intact");
            Equal(0, bus.ReadDoubleWord(Result), "both the thread continuation and monitor handler are stopped");
            Equal(BreakpointStatus, bus.ReadDoubleWord(DebugFaultStatus), "BKPT records its own debug cause");

            cpu.PC = (BreakpointPC + 2) | 1;
            bus.WriteDoubleWord(dhcsr, enableDebug);
            emulation.RunFor(duration);
            Equal(1, bus.ReadDoubleWord(Result), "the debugger can resume after BKPT");
            Equal(1, bus.ReadDoubleWord(dhcsr) & debugHalted, "resuming clears C_HALT and S_HALT");

            Console.WriteLine("ME05 BKPT halting debug checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuBreakpointLockupInNMI(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var nvic = (NVIC)machine["sysbus.nvic"];
            const uint nmiVector = 2, unexpectedHandler = 0x20000400, cimControl = 0x4007b000;
            bus.WriteDoubleWord(cimControl, bus.ReadDoubleWord(cimControl) & ~(1u << 2));
            bus.WriteDoubleWord(VectorTable, 0x20003000);
            bus.WriteDoubleWord(VectorTable + 4, ThumbCode | 1);
            bus.WriteDoubleWord(VectorTable + 4 * nmiVector, BreakpointHandler | 1);
            bus.WriteDoubleWord(VectorTable + 4 * HardFaultVector, unexpectedHandler | 1);
            bus.WriteDoubleWord(VectorTable + 4 * DebugMonitorVector, unexpectedHandler | 1);
            bus.WriteDoubleWord(DebugMonitorControl, MonitorEnable);

            cpu.AssembleBlock(ThumbCode, $@"
                ldr r4, =0x{Result:x}
                ldr r0, =0xe000ed04
                ldr r1, =0x80000000
                str r1, [r0]
            done:
                b done");
            cpu.AssembleBlock(BreakpointHandler, @"
                mrs r0, ipsr
                str r0, [r4]
                bkpt #0x12
                movs r0, #1
                str r0, [r4, #4]
            done:
                b done");
            cpu.AssembleBlock(unexpectedHandler, @"
                mrs r0, ipsr
                str r0, [r4, #8]
            done:
                b done");

            cpu.VectorTableOffset = VectorTable;
            EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(100u));
            Equal(nmiVector, bus.ReadDoubleWord(Result), "NMI is active at BKPT");
            Equal(1, nvic.Lockup.IsSet ? 1u : 0, "BKPT in NMI enters Lockup");
            Equal(BreakpointStatus, bus.ReadDoubleWord(DebugFaultStatus), "Lockup records DFSR.BKPT");
            Equal(0, bus.ReadDoubleWord(HardFaultStatus), "Lockup does not set HardFault status bits");
            Equal(0, bus.ReadDoubleWord(Result + 4), "the instruction after BKPT does not execute");
            Equal(0, bus.ReadDoubleWord(Result + 8), "neither DebugMonitor nor HardFault becomes active");

            Console.WriteLine("ME05 BKPT NMI lockup checks passed");
            Environment.ExitCode = 0;
        }

        private static void Check(IMachine machine, bool monitorEnabled, bool priorityMasked, bool inFalseIT, bool restoreSnapshot = false)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            bus.WriteDoubleWord(VectorTable, 0x20003000);
            bus.WriteDoubleWord(VectorTable + 4, ThumbCode | 1);
            bus.WriteDoubleWord(VectorTable + 4 * HardFaultVector, BreakpointHandler | 1);
            bus.WriteDoubleWord(VectorTable + 4 * DebugMonitorVector, BreakpointHandler | 1);
            bus.WriteDoubleWord(VectorTable + 4 * SupervisorCallVector, SupervisorCallHandler | 1);
            bus.WriteDoubleWord(DebugMonitorControl, monitorEnabled ? MonitorEnable : 0);
            bus.WriteDoubleWord(SystemHandlerPriority3, DebugMonitorPriority);

            var entry = inFalseIT ? BreakpointPC - 6 : BreakpointPC;
            var basePriority = priorityMasked ? DebugMonitorPriority : 0;
            cpu.AssembleBlock(ThumbCode, $@"
                ldr r4, =0x{Result:x}
                movs r2, #0
                movs r0, #{basePriority}
                msr basepri, r0
                isb sy
                ldr r0, =0x{entry | 1:x}
                bx r0");

            if(inFalseIT)
            {
                // Use the raw encodings to place an unconditional BKPT in the first IT slot.
                bus.WriteWord(BreakpointPC - 6, 0x2000); // MOVS r0, #0
                bus.WriteWord(BreakpointPC - 4, 0x2801); // CMP r0, #1, so EQ is false
                bus.WriteWord(BreakpointPC - 2, 0xbf0c); // ITE EQ
                bus.WriteWord(BreakpointPC, 0xbe12);     // BKPT #0x12
                bus.WriteWord(BreakpointPC + 2, 0x222b); // MOVNE r2, #43
            }
            else
            {
                cpu.AssembleBlock(BreakpointPC, "bkpt #0x12\nmovs r2, #43");
            }

            cpu.AssembleBlock(BreakpointPC + 4, $@"
                str r2, [r4, #24]
                movs r0, #0
                msr basepri, r0
                isb sy
                ldr r0, =0x{SupervisorCallPC | 1:x}
                bx r0");

            var advanceIT = inFalseIT ? $@"
                ldr r0, =0x{ITStateMask:x}
                bics r2, r0
                movw r0, #0x1800
                orrs r2, r0
                str r2, [sp, #28]" : string.Empty;
            cpu.AssembleBlock(BreakpointHandler, $@"
                mrs r0, ipsr
                str r0, [r4]
                ldr r1, [sp, #24]
                str r1, [r4, #4]
                ldr r2, [sp, #28]
                str r2, [r4, #8]
                ldr r0, =0x{HardFaultStatus:x}
                ldr r3, [r0, #4]
                str r3, [r4, #12]
                ldr r3, [r0]
                str r3, [r4, #16]
                ldr r3, =0x{DebugEvent:x}
                str r3, [r0]
                movs r3, #{BreakpointStatus}
                str r3, [r0, #4]
                ldr r3, [r4, #20]
                adds r3, #1
                str r3, [r4, #20]
                adds r1, #2
                str r1, [sp, #24]
                {advanceIT}
                bx lr");

            cpu.AssembleBlock(SupervisorCallPC, @"
                svc #0x31
                movs r0, #0x45
                str r0, [r4, #36]
            done:
                b done");
            cpu.AssembleBlock(SupervisorCallHandler, @"
                mrs r0, ipsr
                str r0, [r4, #28]
                ldr r0, [sp, #24]
                str r0, [r4, #32]
                bx lr");

            cpu.VectorTableOffset = VectorTable;
            var manager = EmulationManager.Instance;
            if(restoreSnapshot)
            {
                if(!manager.CurrentEmulation.TryGetMachineName(machine, out var name))
                {
                    throw new RecoverableException("Breakpoint test machine has no name");
                }
                var snapshot = Path.Combine(Path.GetTempPath(), $"ipk-bkpt-{Guid.NewGuid():N}.save");
                try
                {
                    manager.Save(snapshot);
                    manager.Load(snapshot);
                    if(!manager.CurrentEmulation.TryGetMachineByName(name, out var restored))
                    {
                        throw new RecoverableException("Breakpoint test machine was not restored");
                    }
                    bus = restored.SystemBus;
                }
                finally
                {
                    File.Delete(snapshot);
                }
            }
            manager.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(100u));

            var entersDebugMonitor = monitorEnabled && !priorityMasked;
            Equal(entersDebugMonitor ? DebugMonitorVector : HardFaultVector, bus.ReadDoubleWord(Result), "BKPT exception vector");
            Equal(BreakpointPC, bus.ReadDoubleWord(Result + 4), "BKPT stacks the address of the trapping instruction");
            Equal(inFalseIT ? 0x00000c00u : 0, bus.ReadDoubleWord(Result + 8) & ITStateMask, "stacked ITSTATE at BKPT");
            Equal(BreakpointStatus, bus.ReadDoubleWord(Result + 12) & BreakpointStatus, "BKPT records DFSR.BKPT");
            Equal(entersDebugMonitor ? 0 : DebugEvent, bus.ReadDoubleWord(Result + 16) & (DebugEvent | Forced),
                "BKPT escalation records HFSR.DEBUGEVT without setting FORCED");
            Equal(0, bus.ReadDoubleWord(DebugFaultStatus) & BreakpointStatus, "DFSR.BKPT clears on write one");
            Equal(0, bus.ReadDoubleWord(HardFaultStatus) & DebugEvent, "HFSR.DEBUGEVT clears on write one");
            Equal(1, bus.ReadDoubleWord(Result + 20), "BKPT handler runs once");
            Equal(43, bus.ReadDoubleWord(Result + 24), "execution resumes at the following instruction");
            Equal(SupervisorCallVector, bus.ReadDoubleWord(Result + 28), "SVC still enters its own vector after BKPT");
            Equal(SupervisorCallPC + 2, bus.ReadDoubleWord(Result + 32), "SVC still stacks the following instruction address");
            Equal(0x45, bus.ReadDoubleWord(Result + 36), "SVC returns without modifying its stacked PC");

            Console.WriteLine("ME05 BKPT dispatch checks passed");
            Environment.ExitCode = 0;
        }

        private static void Equal(uint expected, uint actual, string description)
        {
            if(expected != actual)
            {
                throw new RecoverableException($"{description}, expected 0x{expected:x}, got 0x{actual:x}");
            }
        }

        private const uint VectorTable = 0x20000000, ThumbCode = 0x20000100, BreakpointPC = 0x20000200;
        private const uint SupervisorCallPC = 0x20000280, BreakpointHandler = 0x20000300, SupervisorCallHandler = 0x20000400;
        private const uint Result = 0x20001000;
        private const uint HardFaultVector = 3, SupervisorCallVector = 11, DebugMonitorVector = 12;
        private const uint DebugMonitorControl = 0xe000edfc, SystemHandlerPriority3 = 0xe000ed20;
        private const uint HardFaultStatus = 0xe000ed2c, DebugFaultStatus = 0xe000ed30;
        private const uint MonitorEnable = 1u << 16, DebugMonitorPriority = 0x80, ITStateMask = 0x0600fc00;
        private const uint BreakpointStatus = 1u << 1, DebugEvent = 1u << 31, Forced = 1u << 30;
    }
}
