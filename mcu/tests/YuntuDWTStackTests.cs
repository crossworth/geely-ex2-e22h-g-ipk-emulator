using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuDWTStackTests
    {
        public static void CheckYuntuDWTExceptionStackHaltingDebug(this IMachine machine)
            => Check(machine, unstack: false);

        public static void CheckYuntuDWTExceptionUnstackHaltingDebug(this IMachine machine)
            => Check(machine, unstack: true);

        public static void CheckYuntuDWTExceptionStackMonitorPriority(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            const uint monitorHandler = 0x20000380, monitorVector = 12, monitorEnable = 1u << 16;
            const uint shpr2 = 0xe000ed1c, shpr3 = 0xe000ed20;
            bus.WriteDoubleWord(VectorTable, InitialSP);
            bus.WriteDoubleWord(VectorTable + 4, ThreadCode | 1);
            bus.WriteDoubleWord(VectorTable + 4 * SvcVector, Handler | 1);
            bus.WriteDoubleWord(VectorTable + 4 * monitorVector, monitorHandler | 1);
            bus.WriteDoubleWord(shpr2, 0x20000000);
            bus.WriteDoubleWord(shpr3, 0x80);
            Equal(0x20, bus.ReadDoubleWord(shpr2) >> 24, "SVCall priority is 0x20");
            Equal(0x80, bus.ReadDoubleWord(shpr3) & 0xff, "DebugMonitor priority is 0x80");
            bus.WriteDoubleWord(DHCSR, DebugKey);
            bus.WriteDoubleWord(DEMCR, TraceEnable | monitorEnable);
            bus.WriteDoubleWord(Comparator0, FrameBase);
            bus.WriteDoubleWord(Function0, WatchWordWrite);
            cpu.VectorTableOffset = VectorTable;

            cpu.AssembleBlock(ThreadCode, $@"
                ldr r4, =0x{Result:x}
                svc #0x31
                movs r0, #0x77
                str r0, [r4, #12]
                b.n .");
            cpu.AssembleBlock(Handler, $@"
                mrs r0, ipsr
                str r0, [r4]
                ldr r0, =0x{DEMCR:x}
                ldr r1, [r0]
                str r1, [r4, #4]
                ldr r1, [r4, #8]
                str r1, [r4, #16]
                ldr r0, =0x{Function0:x}
                ldr r1, [r0]
                str r1, [r4, #20]
                movs r1, #0
                str r1, [r0]
                bx lr");
            cpu.AssembleBlock(monitorHandler, $@"
                mrs r0, ipsr
                str r0, [r4, #8]
                ldr r0, =0x{DFSR:x}
                ldr r1, [r0]
                str r1, [r4, #24]
                bx lr");

            RunFor();
            Equal(0, bus.ReadDoubleWord(DHCSR) & DebugStopped, "halting debug stays disabled");
            Equal(SvcVector, bus.ReadDoubleWord(Result), "the higher-priority SVCall handler runs first");
            Equal(TraceEnable | monitorEnable | MonitorPending, bus.ReadDoubleWord(Result + 4),
                "SVCall sees MON_PEND from the hardware stack write in Thread context");
            Equal(0, bus.ReadDoubleWord(Result + 16), "DebugMonitor cannot preempt the higher-priority SVCall handler");
            Equal(Matched, bus.ReadDoubleWord(Result + 20) & Matched, "the SVCall stack write sets FUNCTION0.MATCHED");
            Equal(monitorVector, bus.ReadDoubleWord(Result + 8), "DebugMonitor runs after SVCall returns");
            Equal(DwtTrap, bus.ReadDoubleWord(Result + 24), "DebugMonitor records the DWT cause");
            Equal(0, bus.ReadDoubleWord(DEMCR) & MonitorPending, "DebugMonitor entry consumes the pending event");
            Equal(0x77, bus.ReadDoubleWord(Result + 12), "the guest returns to Thread after both handlers");
            Console.WriteLine("ME05 DWT stack DebugMonitor priority checks passed");
            Environment.ExitCode = 0;
        }

        private static void Check(IMachine machine, bool unstack)
        {
            Environment.ExitCode = 1;
            var fixture = new Fixture(machine, unstack);
            fixture.PrepareThread();
            if(unstack)
            {
                fixture.CheckUnstack();
            }
            else
            {
                fixture.CheckStack();
            }
            fixture.ResumeThread();
            Console.WriteLine("ME05 DWT exception stack halting checks passed");
            Environment.ExitCode = 0;
        }

        private sealed class Fixture
        {
            public Fixture(IMachine machine, bool unstack)
            {
                this.unstack = unstack;
                bus = machine.SystemBus;
                cpu = (CortexM)machine["sysbus.cpu"];
                bus.WriteDoubleWord(VectorTable, InitialSP);
                bus.WriteDoubleWord(VectorTable + 4, ThreadCode | 1);
                bus.WriteDoubleWord(VectorTable + 4 * (unstack ? NmiVector : SvcVector), Handler | 1);
                bus.WriteDoubleWord(FrameBase, unstack ? 0 : ProbeWord);
                bus.WriteDoubleWord(DHCSR, DebugKey | DebugEnable);
                bus.WriteDoubleWord(DEMCR, TraceEnable);
                bus.WriteDoubleWord(Comparator0, FrameBase);
                bus.WriteDoubleWord(Function0, unstack ? WatchWordRead : WatchWordWrite);
                cpu.VectorTableOffset = VectorTable;

                cpu.AssembleBlock(Handler, @"
                    movs r0, #1
                    str r0, [r4, #4]
                    movs r0, #0
                    movs r1, #0
                    movs r2, #0
                    movs r3, #0
                    mov r12, r0
                    bx lr");
                cpu.AssembleBlock(ThreadReturn, @"
                    str r0, [r4, #8]
                    b.n .");
            }

            public void PrepareThread()
            {
                var probe = unstack ? $"ldr r6, =0x{ProbeWord:x}\nstr r6, [r5]" : "ldr r6, [r5]";
                cpu.AssembleBlock(ThreadCode, $@"
                    ldr r4, =0x{Result:x}
                    ldr r5, =0x{FrameBase:x}
                    {probe}
                    str r6, [r4, #12]
                    ldr r0, =0x{ThreadFlags:x}
                    msr apsr_nzcvq, r0
                    ldr r0, =0x{SavedR0:x}
                    ldr r1, =0x{SavedR1:x}
                    ldr r2, =0x{SavedR2:x}
                    ldr r3, =0x{SavedR3:x}
                    ldr r12, =0x{SavedR12:x}
                    ldr lr, =0x{SavedLR:x}
                    ldr r5, =0x{WaitPC | 1:x}
                    bx r5");
                cpu.AssembleBlock(WaitPC, "b.n .");
                RunFor();

                Equal(WaitPC, (uint)cpu.PC.RawValue, "the guest reaches its wait loop after the opposite-direction access");
                Equal(ProbeWord, bus.ReadDoubleWord(Result + 12), "the guest completed its nonmatching stack access");
                Equal(ProbeWord, bus.ReadDoubleWord(FrameBase), "the debugger reads the probe word without triggering a watchpoint");
                Equal(DebugEnable, bus.ReadDoubleWord(DHCSR) & DebugStopped, "nonmatching accesses leave architectural debug running");
                Equal(0, bus.ReadDoubleWord(DFSR) & DwtTrap, "nonmatching accesses leave DFSR.DWTTRAP clear");
                Equal(0, bus.ReadDoubleWord(Function0) & Matched, "nonmatching accesses leave FUNCTION0.MATCHED clear");
            }

            public void CheckStack()
            {
                cpu.AssembleBlock(ThreadReturn - 2, "svc #0x31");
                StartException(ThreadReturn - 2);
                CheckHalted(Handler, FrameBase, SvcVector);
                CheckFrame(ThreadReturn);
                Equal(0, bus.ReadDoubleWord(Result + 4), "stacking watchpoint halts before the first handler instruction");
                Equal(0, bus.ReadDoubleWord(Result + 8), "the thread continuation has not executed");
            }

            public void CheckUnstack()
            {
                StartException(ThreadReturn);
                CheckHalted(ThreadReturn, InitialSP, 0);
                CheckFrame(ThreadReturn);
                Equal(1, bus.ReadDoubleWord(Result + 4), "NMI entry writes did not match the unstack read comparator");
                Equal(0, bus.ReadDoubleWord(Result + 8), "unstacking watchpoint halts before the first Thread instruction");
                Equal(SavedR0, ReadRegister(0), "hardware unstack restores R0");
                Equal(SavedR1, ReadRegister(1), "hardware unstack restores R1");
                Equal(SavedR2, ReadRegister(2), "hardware unstack restores R2");
                Equal(SavedR3, ReadRegister(3), "hardware unstack restores R3");
                Equal(SavedR12, ReadRegister(12), "hardware unstack restores R12");
                Equal(SavedLR, ReadRegister(14), "hardware unstack restores LR");
                Equal(ThreadFlags | Thumb, (uint)cpu.CPSR.RawValue & XpsrMask, "hardware unstack restores xPSR");
            }

            public void ResumeThread()
            {
                bus.WriteDoubleWord(DFSR, DwtTrap);
                bus.WriteDoubleWord(DHCSR, DebugKey | DebugEnable);
                RunFor();
                Equal(1, bus.ReadDoubleWord(Result + 4), "the exception handler has executed");
                Equal(SavedR0, bus.ReadDoubleWord(Result + 8), "the normal resume executes the Thread store");
                Equal(InitialSP, (uint)cpu.SP.RawValue, "the resumed thread has its original SP");
                Equal(DebugEnable, bus.ReadDoubleWord(DHCSR) & DebugStopped, "resuming clears the debug halt");
                Equal(0, bus.ReadDoubleWord(DFSR), "resuming does not report another debug event");
                Equal(0, bus.ReadDoubleWord(Function0) & Matched, "resuming does not retrigger the stack watchpoint");
            }

            private void StartException(uint address)
            {
                bus.WriteDoubleWord(DHCSR, DebugKey | DebugEnable | HaltRequest);
                Equal(DebugStopped, bus.ReadDoubleWord(DHCSR) & DebugStopped, "the setup halt stops before redirecting the Thread PC");
                cpu.PC = address | 1;
                bus.WriteDoubleWord(DFSR, HaltedEvent);
                if(unstack)
                {
                    bus.WriteDoubleWord(ICSR, 1u << 31);
                }
                bus.WriteDoubleWord(DHCSR, DebugKey | DebugEnable);
                RunFor();
            }

            private void CheckHalted(uint address, uint sp, uint vector)
            {
                Equal(DebugStopped, bus.ReadDoubleWord(DHCSR) & DebugStopped, "the hardware stack watchpoint enters Debug state");
                Equal(DwtTrap, bus.ReadDoubleWord(DFSR), "the hardware stack watchpoint records only DFSR.DWTTRAP");
                Equal(Matched, bus.ReadDoubleWord(Function0) & Matched, "the hardware stack access sets FUNCTION0.MATCHED");
                Equal(0, bus.ReadDoubleWord(Function0) & Matched, "reading FUNCTION0 clears MATCHED");
                Equal(0, bus.ReadDoubleWord(DEMCR) & MonitorPending, "halting debug does not pend DebugMonitor");
                Equal(vector, bus.ReadDoubleWord(ICSR) & 0x1ff, "the active vector reflects the completed exception transition");
                Equal(address, (uint)cpu.PC.RawValue, "the halted PC is the committed exception destination");
                Equal(sp, (uint)cpu.SP.RawValue, "the halted SP reflects the completed stack transition");
            }

            private void CheckFrame(uint returnPC)
            {
                var words = new[] { SavedR0, SavedR1, SavedR2, SavedR3, SavedR12, SavedLR, returnPC };
                for(var index = 0; index < words.Length; index++)
                {
                    Equal(words[index], bus.ReadDoubleWord(FrameBase + (uint)index * 4), $"basic exception frame word {index}");
                }
                Equal(ThreadFlags | Thumb, bus.ReadDoubleWord(FrameBase + 28) & XpsrMask, "the basic exception frame saves xPSR");
            }

            private uint ReadRegister(int number) => (uint)cpu.GetRegister(number).RawValue;

            private readonly IBusController bus;
            private readonly CortexM cpu;
            private readonly bool unstack;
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

        private const uint VectorTable = 0x20000000, ThreadCode = 0x20000100, WaitPC = 0x20000200, ThreadReturn = 0x20000240;
        private const uint Handler = 0x20000300, Result = 0x20001000, InitialSP = 0x20003000, FrameBase = InitialSP - 32;
        private const uint ProbeWord = 0x5aa55aa5, SavedR0 = 0x10101010, SavedR1 = 0x21212121, SavedR2 = 0x32323232;
        private const uint SavedR3 = 0x43434343, SavedR12 = 0xc5c5c5c5, SavedLR = 0x20000401;
        private const uint ThreadFlags = 1u << 29, Thumb = 1u << 24, XpsrMask = 0xf90001ff;
        private const uint NmiVector = 2, SvcVector = 11;
        private const uint DHCSR = 0xe000edf0, DEMCR = 0xe000edfc, DFSR = 0xe000ed30, ICSR = 0xe000ed04;
        private const uint Comparator0 = 0xe0001020, Function0 = Comparator0 + 8, WatchWordWrite = 0x815, WatchWordRead = 0x816;
        private const uint DebugKey = 0xa05f0000, DebugEnable = 1, HaltRequest = 1u << 1, HaltedEvent = 1, DwtTrap = 1u << 2;
        private const uint DebugStopped = DebugEnable | HaltRequest | (1u << 17);
        private const uint TraceEnable = 1u << 24, MonitorPending = 1u << 17, Matched = 1u << 24;
    }
}
