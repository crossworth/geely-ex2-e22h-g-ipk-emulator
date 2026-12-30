using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuFPBTests
    {
        public static void CheckYuntuFPBHaltingDebug(this IMachine machine, bool wide)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var comparatorOffset = 8u + (wide ? 7u * 4 : 0);
            var comparator = FlashPatchControl + comparatorOffset;
            bus.WriteDoubleWord(VectorTable, InitialStack);
            bus.WriteDoubleWord(VectorTable + 4, ThreadCode | 1);
            bus.WriteDoubleWord(DHCSR, DebugKey | DebugEnable);
            cpu.VectorTableOffset = VectorTable;

            Equal(ControlID, bus.ReadDoubleWord(FlashPatchControl), "FPB resets disabled with eight comparators");
            cpu.AssembleBlock(ThreadCode, $@"
                ldr r4, =0x{Result:x}
                ldr r0, =0x{FlashPatchControl:x}
                ldr r5, =0x{TargetPC | 1:x}
                str r5, [r0, #{comparatorOffset}]

                movs r1, #3
                str r1, [r0]
                dsb sy
                isb sy
                movs r1, #2
                str r1, [r0]
                dsb sy
                isb sy
                ldr r1, [r0]
                str r1, [r4, #4]

                movs r1, #1
                str r1, [r0]
                ldr r1, [r0]
                str r1, [r4, #8]
                movs r2, #{ProbeValue}
                blx r5

                movs r2, #{MatchValue}
                movs r1, #3
                str r1, [r0]
                dsb sy
                isb sy
                blx r5
                movs r1, #1
                str r1, [r4, #12]
                b.n .");
            var store = wide ? "str.w r2, [r4]" : "str.n r2, [r4]";
            cpu.AssembleBlock(TargetPC, store + "\nbx lr");

            RunFor();
            Equal(ControlID, bus.ReadDoubleWord(Result + 4), "a keyed disable takes effect while the guest runs");
            Equal(ControlID, bus.ReadDoubleWord(Result + 8), "an unkeyed enable leaves the FPB disabled");
            Equal(DebugStopped, bus.ReadDoubleWord(DHCSR) & DebugStopped, "the enabled comparator halts architecturally");
            Equal(BreakpointStatus, bus.ReadDoubleWord(DFSR), "the FPB match records DFSR.BKPT");
            Equal(TargetPC, (uint)cpu.PC.RawValue, "the halt preserves the first halfword address of the matched instruction");
            Equal(InitialStack, (uint)cpu.SP.RawValue, "the breakpoint did not enter an exception handler");
            Equal(MatchValue, (uint)cpu.GetRegister(2).RawValue, "the second call reached the breakpoint with its new store value");
            Equal(ProbeValue, bus.ReadDoubleWord(Result), "the disabled probe stored its value and the matched store has not executed");
            Equal(0, bus.ReadDoubleWord(Result + 12), "the guest has not returned from the breakpointed call");
            Equal(ControlID | 1, bus.ReadDoubleWord(FlashPatchControl), "FPB is globally enabled and KEY reads as zero");
            Equal(TargetPC | 1, bus.ReadDoubleWord(comparator), "the selected comparator remains enabled at the halted PC");
            if(wide)
            {
                Equal(0, bus.ReadDoubleWord(FlashPatchControl + 8) & 1, "comparator seven triggers with comparator zero disabled");
            }

            bus.WriteDoubleWord(comparator, TargetPC);
            bus.WriteDoubleWord(DFSR, BreakpointStatus);
            bus.WriteDoubleWord(DHCSR, DebugKey | DebugEnable);
            RunFor();
            Equal(MatchValue, bus.ReadDoubleWord(Result), "keyed resume executes the original store after disabling its comparator");
            Equal(1, bus.ReadDoubleWord(Result + 12), "the guest returns from the matched call after resume");
            Equal(DebugEnable, bus.ReadDoubleWord(DHCSR) & DebugStopped, "resuming clears the breakpoint halt");
            Equal(0, bus.ReadDoubleWord(DFSR), "the disabled comparator does not retrigger");
            Console.WriteLine("ME05 FPB architectural halt checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuFPBFalseIT(this IMachine machine, bool monitor)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            const uint monitorHandler = 0x20000300, monitorVector = 12, monitorEnable = 1u << 16;
            const uint comparator0 = FlashPatchControl + 8, elseValue = 0x59;
            const uint itStateMask = 0x0600fc00, firstSlot = 0x00000c00;
            bus.WriteDoubleWord(VectorTable, InitialStack);
            bus.WriteDoubleWord(VectorTable + 4, ThreadCode | 1);
            bus.WriteDoubleWord(VectorTable + 4 * monitorVector, monitorHandler | 1);
            bus.WriteDoubleWord(DHCSR, DebugKey | (monitor ? 0 : DebugEnable));
            bus.WriteDoubleWord(0xe000edfc, monitor ? monitorEnable : 0);
            cpu.VectorTableOffset = VectorTable;

            cpu.AssembleBlock(ThreadCode, $@"
                ldr r4, =0x{Result:x}
                ldr r0, =0x{FlashPatchControl:x}
                ldr r1, =0x{TargetPC | 1:x}
                str r1, [r0, #8]
                movs r1, #3
                str r1, [r0]
                dsb sy
                isb sy
                movs r2, #{MatchValue}
                movs r3, #{elseValue}
                ldr r5, =0x{(TargetPC - 2) | 1:x}
                cmp r2, #0
                bx r5");
            bus.WriteWord(TargetPC - 2, 0xbf0c); // ITE EQ, with Z clear
            bus.WriteWord(TargetPC, 0x6022);     // STREQ r2, [r4]
            bus.WriteWord(TargetPC + 2, 0x6063); // STRNE r3, [r4, #4]
            cpu.AssembleBlock(TargetPC + 4, @"
                movs r1, #1
                str r1, [r4, #8]
                b.n .");
            cpu.AssembleBlock(monitorHandler, $@"
                mrs r0, ipsr
                str r0, [r4, #12]
                ldr r0, [sp, #24]
                str r0, [r4, #16]
                ldr r0, [sp, #28]
                str r0, [r4, #20]
                ldr r0, =0x{DFSR:x}
                ldr r1, [r0]
                str r1, [r4, #24]
                ldr r0, [r4, #28]
                adds r0, #1
                str r0, [r4, #28]
                ldr r0, =0x{comparator0:x}
                ldr r1, =0x{TargetPC:x}
                str r1, [r0]
                dsb sy
                isb sy
                bx lr");

            RunFor();
            if(monitor)
            {
                Equal(0, bus.ReadDoubleWord(DHCSR) & DebugStopped, "the monitor route does not halt the core");
                Equal(monitorVector, bus.ReadDoubleWord(Result + 12), "the FPB match enters DebugMonitor");
                Equal(TargetPC, bus.ReadDoubleWord(Result + 16), "DebugMonitor stacks the matched instruction address");
                Equal(firstSlot, bus.ReadDoubleWord(Result + 20) & itStateMask, "DebugMonitor stacks the first IT slot");
                Equal(BreakpointStatus, bus.ReadDoubleWord(Result + 24), "DebugMonitor observes DFSR.BKPT");
                Equal(1, bus.ReadDoubleWord(Result + 28), "disabling the comparator lets DebugMonitor return without retriggering");
            }
            else
            {
                Equal(DebugStopped, bus.ReadDoubleWord(DHCSR) & DebugStopped, "the FPB matches even when the instruction condition is false");
                Equal(BreakpointStatus, bus.ReadDoubleWord(DFSR), "the IT-slot halt records DFSR.BKPT");
                Equal(TargetPC, (uint)cpu.PC.RawValue, "the halt stops at the matched IT-slot instruction");
                Equal(firstSlot, (uint)cpu.CPSR.RawValue & itStateMask, "the halt preserves the first IT slot");
                Equal(0, bus.ReadDoubleWord(Result + 4), "the else slot has not executed at the halt");
                bus.WriteDoubleWord(comparator0, TargetPC);
                bus.WriteDoubleWord(DFSR, BreakpointStatus);
                bus.WriteDoubleWord(DHCSR, DebugKey | DebugEnable);
                RunFor();
            }

            Equal(TargetPC, bus.ReadDoubleWord(comparator0), "the selected comparator is disabled before resuming the matched instruction");
            Equal(0, bus.ReadDoubleWord(Result), "the resumed false-condition store leaves memory unchanged");
            Equal(elseValue, bus.ReadDoubleWord(Result + 4), "the following else slot still executes");
            Equal(1, bus.ReadDoubleWord(Result + 8), "the thread continues after the IT block");
            Equal(InitialStack, (uint)cpu.SP.RawValue, "the completed thread has its original stack pointer");
            Console.WriteLine("ME05 FPB false IT checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuFPBPrecedesInvalidState(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            const uint usageFaultHandler = 0x20000300, usageFaultVector = 6;
            const uint comparator0 = FlashPatchControl + 8, cfsr = 0xe000ed28;
            const uint invalidState = 1u << 17, thumb = 1u << 24;
            bus.WriteDoubleWord(VectorTable, InitialStack);
            bus.WriteDoubleWord(VectorTable + 4, ThreadCode | 1);
            bus.WriteDoubleWord(VectorTable + 4 * usageFaultVector, usageFaultHandler | 1);
            bus.WriteDoubleWord(DHCSR, DebugKey | DebugEnable);
            bus.WriteDoubleWord(comparator0, TargetPC | 1);
            bus.WriteDoubleWord(FlashPatchControl, 3);
            cpu.VectorTableOffset = VectorTable;

            cpu.AssembleBlock(ThreadCode, $@"
                ldr r4, =0x{Result:x}
                ldr r0, =0xe000ed24
                ldr r1, =0x40000
                str r1, [r0]
                dsb sy
                isb sy
                movs r2, #{MatchValue}
                ldr r5, =0x{TargetPC:x}
                bx r5");
            cpu.AssembleBlock(TargetPC, "str.n r2, [r4]\nb.n .");
            cpu.AssembleBlock(usageFaultHandler, $@"
                mrs r0, ipsr
                str r0, [r4, #4]
                ldr r0, =0x{cfsr:x}
                ldr r1, [r0]
                str r1, [r4, #8]
                ldr r0, [sp, #24]
                str r0, [r4, #12]
                b.n .");

            RunFor();
            Equal(DebugStopped, bus.ReadDoubleWord(DHCSR) & DebugStopped, "FPB halts before checking the target's invalid instruction state");
            Equal(BreakpointStatus, bus.ReadDoubleWord(DFSR), "the FPB match records DFSR.BKPT");
            Equal(TargetPC, (uint)cpu.PC.RawValue, "the halted PC is the readable even BX target");
            Equal(0, (uint)cpu.CPSR.RawValue & thumb, "the halted core retains the cleared Thumb state from BX");
            Equal(0, bus.ReadDoubleWord(cfsr) & invalidState, "INVSTATE has not been raised at the FPB halt");
            Equal(0, bus.ReadDoubleWord(Result), "the target store has not executed");
            Equal(0, bus.ReadDoubleWord(Result + 4), "UsageFault has not executed at the FPB halt");

            bus.WriteDoubleWord(comparator0, TargetPC);
            bus.WriteDoubleWord(DFSR, BreakpointStatus);
            bus.WriteDoubleWord(DHCSR, DebugKey | DebugEnable);
            RunFor();
            Equal(DebugEnable, bus.ReadDoubleWord(DHCSR) & DebugStopped, "resuming does not retrigger the disabled comparator");
            Equal(usageFaultVector, bus.ReadDoubleWord(Result + 4), "resuming the invalid state enters UsageFault");
            Equal(invalidState, bus.ReadDoubleWord(Result + 8) & invalidState, "UsageFault records CFSR.INVSTATE");
            Equal(TargetPC, bus.ReadDoubleWord(Result + 12), "UsageFault stacks the invalid-state target address");
            Equal(0, bus.ReadDoubleWord(Result), "the target store remains untouched after the fault");
            Console.WriteLine("ME05 FPB before INVSTATE checks passed");
            Environment.ExitCode = 0;
        }

        private static void RunFor()
            => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(20u));

        private static void Equal(uint expected, uint actual, string description)
        {
            if(expected != actual)
            {
                throw new RecoverableException($"{description}, expected 0x{expected:x}, got 0x{actual:x}");
            }
        }

        private const uint VectorTable = 0x20000000, ThreadCode = 0x20000100, TargetPC = 0x20000200;
        private const uint Result = 0x20001000, InitialStack = 0x20003000, ProbeValue = 0x21, MatchValue = 0x37;
        private const uint DHCSR = 0xe000edf0, DFSR = 0xe000ed30, FlashPatchControl = 0xe0002000;
        private const uint ControlID = 0x10000080, BreakpointStatus = 1u << 1;
        private const uint DebugKey = 0xa05f0000, DebugEnable = 1, DebugStopped = DebugEnable | (1u << 1) | (1u << 17);
    }
}
