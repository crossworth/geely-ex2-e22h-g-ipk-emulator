using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuDWTHaltingTests
    {
        public static void CheckYuntuDWTCycleHaltingDebug(this IMachine machine)
            => Check(machine, fixture => fixture.CheckCycleMatch());

        public static void CheckYuntuDWTScheduledCycleHaltingDebug(this IMachine machine)
            => Check(machine, fixture => fixture.CheckScheduledCycleMatch());

        public static void CheckYuntuDWTInstructionHaltingDebug(this IMachine machine)
            => Check(machine, fixture => fixture.CheckInstructionMatch());

        public static void CheckYuntuDWTBranchHaltingDebug(this IMachine machine)
            => Check(machine, fixture => fixture.CheckBranchMatch());

        public static void CheckYuntuDWTExceptionReturnHaltingDebug(this IMachine machine)
            => Check(machine, fixture => fixture.CheckExceptionReturnMatch());

        public static void CheckYuntuDWTDataHaltingDebug(this IMachine machine, bool load)
            => Check(machine, fixture => fixture.CheckDataMatch(load));

        private static void Check(IMachine machine, Action<Fixture> test)
        {
            Environment.ExitCode = 1;
            var fixture = new Fixture(machine);
            test(fixture);
            fixture.Resume();
            Console.WriteLine("ME05 DWT architectural halt checks passed");
            Environment.ExitCode = 0;
        }

        private sealed class Fixture
        {
            public Fixture(IMachine machine)
            {
                bus = machine.SystemBus;
                cpu = (CortexM)machine["sysbus.cpu"];
                bus.WriteDoubleWord(VectorTable, InitialStack);
                bus.WriteDoubleWord(VectorTable + 4, ThreadCode | 1);
                bus.WriteDoubleWord(VectorTable + 4 * 12, MonitorHandler | 1);
                cpu.VectorTableOffset = VectorTable;
                cpu.AssembleBlock(MonitorHandler, @"
                    movs r0, #1
                    str r0, [r4, #4]
                    b.n .");
            }

            public void CheckCycleMatch()
            {
                RunTrigger(DwtCycleCount, Payload, Payload, CycleCompare, "stmia r0!, {r1, r2}", 2);
                Equal(Payload, bus.ReadDoubleWord(DwtCycleCount), "CYCCNT contains the completed first store");
                Equal(DwtCycleCount + 8, Register(0), "STMIA finishes all transfers and writes back before the halt");
            }

            public void CheckScheduledCycleMatch()
            {
                const uint deadlineCycles = 96;
                cpu.AssembleBlock(ThreadCode, $@"
                    ldr r4, =0x{Result:x}
                    ldr r1, =0x{Payload:x}
                    movs r0, #1
                    str r0, [r4, #8]
                wait_for_resume:
                    ldr r0, [r4, #12]
                    cmp r0, #0
                    beq wait_for_resume
                    str r1, [r4]
                    b.n .");
                RunFor();
                Equal(1, bus.ReadDoubleWord(Result + 8), "the guest is running before arming the timer");

                ArmComparator(deadlineCycles, CycleCompare, monitorEnabled: true);
                bus.WriteDoubleWord(DwtControl, 1);
                // At the reset core clock of 48 MHz, 96 cycles take two microseconds.
                RunFor(1);
                Equal(DebugEnable, bus.ReadDoubleWord(DHCSR) & DebugStopped, "the core runs before the scheduled match");
                Equal(0, bus.ReadDoubleWord(DFSR), "the cycle deadline has not fired early");
                RunFor(4);
                CheckArchitecturalHalt();
                var frozenCount = bus.ReadDoubleWord(DwtCycleCount);
                if(frozenCount < deadlineCycles)
                {
                    throw new RecoverableException($"the timer halted before reaching cycle {deadlineCycles}, got {frozenCount}");
                }

                bus.WriteDoubleWord(Result + 12, 1);
                RunFor(4);
                Equal(frozenCount, bus.ReadDoubleWord(DwtCycleCount), "CYCCNT stays frozen during architectural halt");
                Equal(0, bus.ReadDoubleWord(Result), "the guest remains halted after its wait flag changes");
            }

            public void CheckInstructionMatch()
            {
                RunTrigger(WatchedWord, Payload, TriggerPC, InstructionAddress, "str r1, [r0]", 2, monitorEnabled: false);
                Equal(Payload, bus.ReadDoubleWord(WatchedWord), "the matched instruction commits its store before halting");
                Equal(0, bus.ReadDoubleWord(DEMCR) & MonitorEnable, "the instruction match halts with MON_EN clear");
            }

            public void CheckBranchMatch()
            {
                const uint branchTarget = TriggerPC + 0x80;
                cpu.AssembleBlock(branchTarget, "str r1, [r4]; b.n .");
                RunTrigger(branchTarget | 1, Payload, TriggerPC, InstructionAddress, "bx r0", 2, nextPC: branchTarget);
            }

            public void CheckExceptionReturnMatch()
            {
                const uint handler = MonitorHandler + 0x80;
                bus.WriteDoubleWord(VectorTable + 4 * 11, handler | 1);
                cpu.AssembleBlock(handler, "push {lr}; pop {pc}");
                ArmComparator(InitialStack - 36, DataRead, monitorEnabled: true);
                cpu.AssembleBlock(ThreadCode, $@"
                    ldr r4, =0x{Result:x}
                    ldr r1, =0x{Payload:x}
                    ldr r3, =0x{TriggerPC | 1:x}
                    bx r3");
                cpu.AssembleBlock(TriggerPC, @"
                    svc #0
                    str r1, [r4]
                    b.n .");

                RunFor();
                CheckArchitecturalHalt();
                Equal(InitialStack, Register(13), "the watchpoint waits until the exception frame is unstacked");
                Equal(TriggerPC + 2, (uint)cpu.PC.RawValue, "POP PC stops at the restored Thread address");
            }

            public void CheckDataMatch(bool load)
            {
                if(load)
                {
                    bus.WriteDoubleWord(WatchedWord, Payload);
                    bus.WriteDoubleWord(WatchedWord + 4, SecondWord);
                    RunTrigger(WatchedWord, 0, WatchedWord, DataRead, "ldmia.w r0!, {r1, r2}", 4);
                    Equal(Payload, Register(1), "the matching word is loaded before halting");
                    Equal(SecondWord, Register(2), "the second transfer in the same instruction also completes");
                    Equal(WatchedWord + 8, Register(0), "LDMIA writes back the base register before halting");
                }
                else
                {
                    RunTrigger(WatchedWord, Payload, WatchedWord, DataWrite, "str r1, [r0], #4", 4);
                    Equal(Payload, bus.ReadDoubleWord(WatchedWord), "the matching store commits before halting");
                    Equal(WatchedWord + 4, Register(0), "the store writes back the base register before halting");
                }
            }

            public void Resume()
            {
                bus.WriteDoubleWord(DFSR, DwtTrap);
                bus.WriteDoubleWord(DHCSR, DebugKey | DebugEnable);
                RunFor();
                Equal(Payload, bus.ReadDoubleWord(Result), "normal resume executes the store after the match");
                Equal(0, bus.ReadDoubleWord(Result + 4), "DebugMonitor never takes control");
                Equal(DebugEnable, bus.ReadDoubleWord(DHCSR) & DebugStopped, "normal resume clears the halt state");
                Equal(0, bus.ReadDoubleWord(DFSR), "resuming leaves the acknowledged DWT cause clear");
            }

            private void RunTrigger(uint accessAddress, uint sourceValue, uint comparator, uint function, string instruction, uint width,
                bool monitorEnabled = true, uint? nextPC = null)
            {
                ArmComparator(comparator, function, monitorEnabled);
                cpu.AssembleBlock(ThreadCode, $@"
                    ldr r4, =0x{Result:x}
                    ldr r0, =0x{accessAddress:x}
                    ldr r1, =0x{sourceValue:x}
                    movs r2, #0
                    ldr r3, =0x{TriggerPC | 1:x}
                    bx r3");
                cpu.AssembleBlock(TriggerPC, $@"
                    {instruction}
                    str r1, [r4]
                    b.n .");

                RunFor();
                CheckArchitecturalHalt();
                Equal(nextPC ?? TriggerPC + width, (uint)cpu.PC.RawValue, "the halt preserves the PC after the matched instruction");
            }

            private void ArmComparator(uint comparator, uint function, bool monitorEnabled)
            {
                bus.WriteDoubleWord(DEMCR, TraceEnable | (monitorEnabled ? MonitorEnable : 0));
                bus.WriteDoubleWord(Comparator0, comparator);
                bus.WriteDoubleWord(Comparator0 + 8, function | DebugAction);
                bus.WriteDoubleWord(DHCSR, DebugKey | DebugEnable);
            }

            private void CheckArchitecturalHalt()
            {
                Equal(DebugStopped, bus.ReadDoubleWord(DHCSR) & DebugStopped, "DWT action enters architectural Debug state");
                Equal(DwtTrap, bus.ReadDoubleWord(DFSR), "the halt records only DFSR.DWTTRAP");
                Equal(0, bus.ReadDoubleWord(DEMCR) & MonitorPending, "halting debug takes precedence over MON_PEND");
                Equal(0, bus.ReadDoubleWord(ICSR) & 0x1ff, "the core stays in Thread mode instead of taking DebugMonitor");
                Equal(0, bus.ReadDoubleWord(Result), "the continuation has not written its marker");
                Equal(0, bus.ReadDoubleWord(Result + 4), "the DebugMonitor handler did not run");
                Equal(Matched, bus.ReadDoubleWord(Comparator0 + 8) & Matched, "the comparator records the match at the halt");
                Equal(0, bus.ReadDoubleWord(Comparator0 + 8) & Matched, "reading FUNCTION clears MATCHED");
            }

            private uint Register(int number) => (uint)cpu.GetRegister(number).RawValue;

            private readonly IBusController bus;
            private readonly CortexM cpu;
        }

        private static void RunFor(uint microseconds = 20)
            => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(microseconds));

        private static void Equal(uint expected, uint actual, string description)
        {
            if(expected != actual)
            {
                throw new RecoverableException($"{description}, expected 0x{expected:x}, got 0x{actual:x}");
            }
        }

        private const uint VectorTable = 0x20000000, ThreadCode = 0x20000100, TriggerPC = 0x20000200, MonitorHandler = 0x20000300;
        private const uint InitialStack = 0x20003000;
        private const uint Result = 0x20001000, WatchedWord = 0x20001400, Payload = 0x12345678, SecondWord = 0xaabbccdd;
        private const uint DHCSR = 0xe000edf0, DEMCR = 0xe000edfc, DFSR = 0xe000ed30, ICSR = 0xe000ed04;
        private const uint DwtControl = 0xe0001000, DwtCycleCount = 0xe0001004, Comparator0 = 0xe0001020;
        private const uint DebugKey = 0xa05f0000, DebugEnable = 1, DebugStopped = DebugEnable | (1u << 1) | (1u << 17);
        private const uint TraceEnable = 1u << 24, MonitorEnable = 1u << 16, MonitorPending = 1u << 17, DwtTrap = 1u << 2;
        private const uint DebugAction = 1u << 4, Matched = 1u << 24;
        private const uint CycleCompare = 1, InstructionAddress = 0x402, DataWrite = 0x805, DataRead = 0x806;
    }
}
