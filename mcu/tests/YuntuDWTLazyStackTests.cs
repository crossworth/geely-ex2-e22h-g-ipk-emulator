using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuDWTLazyStackTests
    {
        public static void CheckYuntuDWTLazyStack(this IMachine machine, bool haltingDebug)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            bus.WriteDoubleWord(VectorTable, InitialSP);
            bus.WriteDoubleWord(VectorTable + 4, ThreadCode | 1);
            bus.WriteDoubleWord(VectorTable + 4 * SvcVector, SvcHandler | 1);
            bus.WriteDoubleWord(VectorTable + 4 * MonitorVector, MonitorHandler | 1);
            bus.WriteDoubleWord(S0Slot, Sentinel);
            // DebugMonitor can preempt the FP owner in Thread mode but not the live SVC handler.
            bus.WriteDoubleWord(SHPR2, 0x20000000);
            bus.WriteDoubleWord(SHPR3, 0x00000080);
            bus.WriteDoubleWord(DHCSR, DebugKey | (haltingDebug ? DebugEnable : 0));
            bus.WriteDoubleWord(DEMCR, TraceEnable | (haltingDebug ? 0 : MonitorEnable));
            bus.WriteDoubleWord(Comparator0, S0Slot);
            bus.WriteDoubleWord(Function0, WatchWordWrite);
            cpu.VectorTableOffset = VectorTable;

            cpu.AssembleBlock(ThreadCode, $@"
                .fpu fpv5-sp-d16
                ldr r4, =0x{Result:x}
                ldr r0, =0x{CPACR:x}
                ldr r1, =0x00f00000
                str r1, [r0]
                ldr r0, =0x{FPCCR:x}
                ldr r1, =0x{LazyAutomaticSave:x}
                str r1, [r0]
                dsb sy
                isb sy
                ldr r0, =0x{SavedS0:x}
                vmov s0, r0
                svc #0
                vmov r0, s0
                str r0, [r4, #8]
                b.n .");
            cpu.AssembleBlock(SvcHandler, $@"
                wait_for_host:
                ldr r2, [r4]
                cmp r2, #0
                beq wait_for_host
                ldr r0, =0x{HandlerS0:x}
                ldr r2, =0x{Preserve | 1:x}
                bx r2");
            cpu.AssembleBlock(Preserve, $@"
                .fpu fpv5-sp-d16
                vmov s0, r0
                ldr r1, =0x{DEMCR:x}
                ldr r1, [r1]
                str r1, [r4, #4]
                bx lr");
            cpu.AssembleBlock(MonitorHandler, $@"
                mrs r0, ipsr
                str r0, [r4, #12]
                ldr r1, =0x{DFSR:x}
                ldr r0, [r1]
                str r0, [r4, #16]
                movs r0, #{DwtTrap}
                str r0, [r1]
                bx lr");

            RunSlice();
            Equal(SvcVector, bus.ReadDoubleWord(ICSR) & ActiveVectorMask, "SVC waits before its first FP instruction");
            Equal(FrameBase, (uint)cpu.SP.RawValue, "exception entry reserves the extended frame");
            var ownerFlags = LazyAutomaticSave | ThreadOwner | LazyActive;
            Equal(ownerFlags, bus.ReadDoubleWord(FPCCR) & ownerFlags, "FPCCR records deferred Thread preservation");
            Equal(S0Slot, bus.ReadDoubleWord(FPCAR), "FPCAR points to the reserved S0 word");
            Equal(Sentinel, bus.ReadDoubleWord(S0Slot), "integer stacking has left the S0 word untouched");
            Equal(0, bus.ReadDoubleWord(Function0) & Matched, "reserving the FP frame does not match a write");
            Equal(0, bus.ReadDoubleWord(DFSR), "exception entry does not issue a DWT trap");
            if(!haltingDebug)
            {
                Equal(MonitorReady, bus.ReadDoubleWord(FPCCR) & MonitorReady, "FPCCR captures MONRDY from Thread mode");
            }

            bus.WriteDoubleWord(Result, 1);
            RunSlice();
            Equal(SavedS0, bus.ReadDoubleWord(S0Slot), "the lazy spill commits the interrupted S0 value");
            Equal(0, bus.ReadDoubleWord(FPCCR) & LazyActive, "successful preservation clears LSPACT");
            Equal(Matched, bus.ReadDoubleWord(Function0) & Matched, "the hardware S0 write matches the DWT comparator");
            if(haltingDebug)
            {
                Equal(DebugEnable | Halted, bus.ReadDoubleWord(DHCSR) & (DebugEnable | Halted), "the lazy store enters Debug state");
                Equal(DwtTrap, bus.ReadDoubleWord(DFSR), "the halt records a DWT trap");
                Equal(SvcVector, bus.ReadDoubleWord(ICSR) & ActiveVectorMask, "the halt is in the SVC handler");
                Equal(Preserve + 4, (uint)cpu.PC.RawValue, "the halt follows retirement of the FP instruction");
                Equal(HandlerS0, (uint)cpu.GetRegister((int)CortexMRegisters.S0).RawValue, "VMOV updates the live S0 before halting");
                Equal(LazyAutomaticSave | ThreadOwner, bus.ReadDoubleWord(FPCCR) & ownerFlags,
                    "the halt preserves FPCCR controls and the recorded Thread owner");
                Equal(0, bus.ReadDoubleWord(Result + 4), "the halt precedes the following SVC store");
                Equal(0, bus.ReadDoubleWord(Result + 8), "the interrupted Thread has not resumed");
                Equal(0, bus.ReadDoubleWord(DEMCR) & MonitorPending, "halting debug leaves DebugMonitor clear");
                bus.WriteDoubleWord(DFSR, DwtTrap);
                bus.WriteDoubleWord(DHCSR, DebugKey | DebugEnable);
                RunSlice();
                Equal(0, bus.ReadDoubleWord(DHCSR) & Halted, "resume completes without another halt");
                Equal(0, bus.ReadDoubleWord(Function0) & Matched, "resume does not repeat the lazy spill");
                Equal(0, bus.ReadDoubleWord(Result + 12), "DebugMonitor has not executed");
            }
            else
            {
                Equal(MonitorPending, bus.ReadDoubleWord(Result + 4) & MonitorPending,
                    "the lazy store pends DebugMonitor before the higher-priority SVC returns");
                Equal(MonitorVector, bus.ReadDoubleWord(Result + 12), "DebugMonitor runs after SVC");
                Equal(DwtTrap, bus.ReadDoubleWord(Result + 16), "DebugMonitor receives the lazy write trap");
            }
            Equal(SavedS0, bus.ReadDoubleWord(Result + 8), "exception return restores the interrupted FP value");
            Equal(InitialSP, (uint)cpu.SP.RawValue, "exception return restores the original stack pointer");
            Equal(0, bus.ReadDoubleWord(DFSR), "the acknowledged DWT trap stays clear");

            Console.WriteLine("ME05 DWT lazy FP stack checks passed");
            Environment.ExitCode = 0;
        }

        private static void RunSlice()
            => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(20u));

        private static void Equal(uint expected, uint actual, string description)
        {
            if(expected != actual)
            {
                throw new RecoverableException($"{description}, expected 0x{expected:x}, got 0x{actual:x}");
            }
        }

        private const uint VectorTable = 0x20000000, ThreadCode = 0x20000100, SvcHandler = 0x20000200;
        private const uint Preserve = 0x20000280, MonitorHandler = 0x20000300, Result = 0x20001000;
        private const uint InitialSP = 0x20003000, FrameBase = InitialSP - 0x68, S0Slot = FrameBase + 0x20;
        private const uint SavedS0 = 0x11223344, HandlerS0 = 0x55667788, Sentinel = 0x99aabbcc;
        private const uint SvcVector = 11, MonitorVector = 12, ActiveVectorMask = 0x1ff;
        private const uint ICSR = 0xe000ed04, SHPR2 = 0xe000ed1c, SHPR3 = 0xe000ed20, CPACR = 0xe000ed88;
        private const uint DHCSR = 0xe000edf0, DEMCR = 0xe000edfc, DFSR = 0xe000ed30;
        private const uint FPCCR = 0xe000ef34, FPCAR = 0xe000ef38, LazyAutomaticSave = 0xc0000000;
        private const uint LazyActive = 1, ThreadOwner = 1u << 3, MonitorReady = 1u << 8;
        private const uint Comparator0 = 0xe0001020, Function0 = Comparator0 + 8, WatchWordWrite = 0x815;
        private const uint DebugKey = 0xa05f0000, DebugEnable = 1, Halted = 1u << 17, DwtTrap = 1u << 2;
        private const uint TraceEnable = 1u << 24, Matched = 1u << 24, MonitorEnable = 1u << 16, MonitorPending = 1u << 17;
    }
}
