using System;
using System.IO;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuDWTTests
    {
        public static void CheckYuntuDWTCycleCount(this IMachine machine)
            => Check(machine, fixture => fixture.CheckDWTCycleCount(), "ME05 DWT cycle count checks passed");

        public static void CheckYuntuDWTGuestCycleCount(this IMachine machine)
            => Check(machine, fixture => fixture.CheckDWTGuestCycleCount(), "ME05 guest DWT cycle count checks passed");

        public static void CheckYuntuDWTCycleMatch(this IMachine machine)
            => Check(machine, fixture => fixture.CheckDWTCycleMatch(), "ME05 DWT cycle match checks passed");

        public static void CheckYuntuDWTDebugEvent(this IMachine machine)
            => Check(machine, fixture => fixture.CheckDWTDebugEvent(), "ME05 DWT DebugMonitor checks passed");

        public static void CheckYuntuDWTSnapshot(this IMachine machine)
            => Check(machine, fixture => fixture.CheckDWTSnapshot(), "ME05 DWT snapshot checks passed");

        public static void CheckYuntuDWTInstructionWatchpoints(this IMachine machine)
            => Check(machine, fixture => fixture.CheckDWTInstructionWatchpoints(), "ME05 DWT instruction watchpoint checks passed");

        public static void CheckYuntuDWTInstructionDebugEvent(this IMachine machine, bool waitsForInterrupt)
            => Check(machine, fixture => fixture.CheckDWTInstructionDebugEvent(waitsForInterrupt), "ME05 DWT instruction debug event checks passed");

        public static void CheckYuntuDWTInstructionWithDebugger(this IMachine machine)
            => Check(machine, fixture => fixture.CheckDWTInstructionWithDebugger(), "ME05 DWT debugger coexistence checks passed");

        public static void CheckYuntuDWTResetDomains(this IMachine machine)
            => Check(machine, fixture => fixture.CheckDWTResetDomains(), "ME05 DWT reset domain checks passed");

        public static void CheckYuntuDWTPrivilegedAccess(this IMachine machine, bool write)
            => Check(machine, fixture => fixture.CheckDWTPrivilegedAccess(write), "ME05 DWT privilege checks passed");

        public static void CheckYuntuDWTDataWatchpoints(this IMachine machine)
            => Check(machine, fixture => fixture.CheckDWTDataWatchpoints(), "ME05 DWT data watchpoint checks passed");

        public static void CheckYuntuDWTDataDebugEvent(this IMachine machine, bool load)
            => Check(machine, fixture => fixture.CheckDWTDataDebugEvent(load), "ME05 DWT data debug event checks passed");

        private static void Check(IMachine machine, Action<Fixture> checks, string successMessage)
        {
            Environment.ExitCode = 1;
            checks(new Fixture(machine));
            Console.WriteLine(successMessage);
            Environment.ExitCode = 0;
        }

        private sealed class Fixture
        {
            public Fixture(IMachine machine)
            {
                this.machine = machine;
                bus = machine.SystemBus;
                cpu = (CortexM)machine["sysbus.cpu"];
            }

            public void CheckDWTCycleCount()
            {
                const uint control = 0xe0001000, count = control + 4, architecture = control + 0xfbc;
                const uint demcr = 0xe000edfc, traceEnable = 1u << 24, coreDividers = 0x4007c004;

                cpu.IsHalted = true;
                Equal(0x40000000, bus.ReadDoubleWord(control), "Full DWT reset control");
                Equal(0x47701a02, bus.ReadDoubleWord(architecture), "Arm DWT CoreSight architecture ID");
                Equal(0, bus.ReadDoubleWord(count), "CYCCNT starts at zero");
                bus.WriteDoubleWord(control, 1);
                RunFor(1);
                Equal(0, bus.ReadDoubleWord(count), "DEMCR.TRCENA gates the counter");
                bus.WriteDoubleWord(demcr, traceEnable);
                RunFor(1);
                Equal(48, bus.ReadDoubleWord(count), "CYCCNT follows the reset core divider");
                bus.WriteDoubleWord(coreDividers, 1);
                RunFor(1);
                Equal(144, bus.ReadDoubleWord(count), "CYCCNT follows new core clock without resetting");
                cpu.Clocked = false;
                RunFor(1);
                Equal(144, bus.ReadDoubleWord(count), "a stopped core clock stops CYCCNT");
                cpu.Clocked = true;
                bus.WriteDoubleWord(demcr, 0);
                RunFor(1);
                Equal(144, bus.ReadDoubleWord(count), "clearing TRCENA suspends the count");
                bus.WriteDoubleWord(demcr, traceEnable);
                bus.WriteDoubleWord(count, uint.MaxValue - 95);
                RunFor(1);
                Equal(0, bus.ReadDoubleWord(count), "CYCCNT wraps as a 32-bit register");
                bus.WriteDoubleWord(control, 0);
                RunFor(1);
                Equal(0, bus.ReadDoubleWord(count), "DWT_CTRL.CYCCNTENA also gates the counter");
            }

            public void CheckDWTGuestCycleCount()
            {
                const uint control = 0xe0001000, demcr = 0xe000edfc;
                const uint traceEnable = 1u << 24, coreDividers = 0x4007c004;

                bus.WriteDoubleWord(coreDividers, 1);
                WriteResetVector(0x20003000);
                bus.WriteDoubleWord(Result, uint.MaxValue);
                cpu.VectorTableOffset = VectorTable;
                cpu.PerformanceInMips = 96;
                // At 96 MIPS Renode reports CPU progress in groups of 12 cycles (125 ns).
                // Each pair of counter reads spans one load and an integral number of those groups.
                cpu.AssembleBlock(ThumbCode, $@"
ldr r0, ={demcr}
ldr r1, ={traceEnable}
str r1, [r0]
ldr r0, ={control}
movs r1, #1
str r1, [r0]
ldr r2, [r0, #4]
.rept 35
nop
.endr
ldr r3, [r0, #4]
.rept 71
nop
.endr
ldr r4, [r0, #4]
subs r4, r4, r3
subs r3, r3, r2
ldr r0, ={Result}
str r3, [r0]
str r4, [r0, #4]
ldr r1, ={control}
movs r2, #96
str r2, [r1, #0x20]
movs r2, #1
str r2, [r1, #0x28]
movs r2, #0
str r2, [r1, #4]
.rept 120
nop
.endr
ldr r2, [r1, #0x28]
str r2, [r0, #8]
ldr r2, [r1, #0x28]
str r2, [r0, #12]
b .
");
                RunFor(30);
                Equal(36, bus.ReadDoubleWord(Result), "guest CYCCNT reads see elapsed cycles");
                Equal(72, bus.ReadDoubleWord(Result + 4), "a longer instruction sequence accumulates more cycles");
                Equal(0x59000001, bus.ReadDoubleWord(Result + 8), "guest CYCCNT reaches the programmed comparator");
                Equal(0x58000001, bus.ReadDoubleWord(Result + 12), "guest FUNCTION0 read clears MATCHED");
            }

            public void CheckDWTCycleMatch()
            {
                const uint dwtBase = 0xe0001000, count = dwtBase + 4, comp = dwtBase + 0x20, function = comp + 8;
                const uint demcr = 0xe000edfc, traceEnable = 1u << 24, coreDividers = 0x4007c004;
                const uint cycleMatch = 1, matched = 1u << 24, comp0ID = 0x58000000;
                var dwt = (YuntuDWT)machine["sysbus.dwt"];
                cpu.IsHalted = true;

                foreach(var (offset, expected) in new (uint, uint)[]
                {
                    (0xfbc, 0x47701a02), (0xfcc, 0), (0xfd0, 4), (0xfd4, 0), (0xfd8, 0), (0xfdc, 0),
                    (0xfe0, 0x21), (0xfe4, 0xbd), (0xfe8, 0x0b), (0xfec, 0),
                    (0xff0, 0x0d), (0xff4, 0x90), (0xff8, 0x05), (0xffc, 0xb1),
                })
                {
                    bus.WriteDoubleWord(dwtBase + offset, uint.MaxValue);
                    Equal(expected, bus.ReadDoubleWord(dwtBase + offset), $"read-only CoreSight identification at 0x{offset:x}");
                }

                CheckWords(function, comp0ID);
                CheckWords(function + 0x10, 0xd0000000);
                CheckWords(function + 0x20, 0x50000000);
                CheckWords(function + 0x30, 0xf0000000);
                bus.WriteDoubleWord(function + 0x30, uint.MaxValue);
                bus.WriteDoubleWord(comp + 0x30, 0x12345678);
                CheckWords(comp + 0x30, 0x12345678, 0, 0xf0000c3f, 0);

                uint hits = 0;
                ulong lastHit = 0;
                dwt.CycleMatch.AddStateChangedHook(level =>
                {
                    if(level)
                    {
                        lastHit = machine.ClockSource.CurrentValue.Ticks;
                        hits++;
                    }
                });
                bus.WriteDoubleWord(comp, 24);
                bus.WriteDoubleWord(function, cycleMatch | matched);
                bus.WriteDoubleWord(count, 24);
                Equal(0, hits, "TRCENA gates direct writes to CYCCNT");
                bus.WriteDoubleWord(demcr, traceEnable);
                Equal(0, hits, "enabling tracing without writing CYCCNT does not match");
                Equal(comp0ID | cycleMatch, bus.ReadDoubleWord(function), "a write to FUNCTION cannot set MATCHED");
                bus.WriteDoubleWord(count, 24);
                Equal(1, hits, "a direct CYCCNT write matches with CYCCNTENA clear");
                Equal(comp0ID | matched | cycleMatch, bus.ReadDoubleWord(function), "read of a latched match");
                Equal(comp0ID | cycleMatch, bus.ReadDoubleWord(function), "MATCHED clears on read");

                bus.WriteDoubleWord(count, 0);
                bus.WriteDoubleWord(dwtBase, 1);
                var start = machine.ClockSource.CurrentValue.Ticks;
                RunFor(1);
                Equal(2, hits, "the virtual deadline fires without polling any DWT register");
                Equal(500, (uint)(lastHit - start), "match deadline occurs at the 24th 48 MHz cycle");
                Equal(comp0ID | matched | cycleMatch, bus.ReadDoubleWord(function), "automatic match latches across further cycles");
                Equal(48, bus.ReadDoubleWord(count), "counter keeps advancing after the hit");

                bus.WriteDoubleWord(count, uint.MaxValue - 47);
                bus.WriteDoubleWord(comp, 0);
                start = machine.ClockSource.CurrentValue.Ticks;
                RunFor(1);
                Equal(3, hits, "cycle comparator matches zero after counter wrap");
                Equal(1000, (uint)(lastHit - start), "wrap deadline uses the unsigned distance");

                bus.WriteDoubleWord(comp, 96);
                bus.WriteDoubleWord(count, 0);
                RunFor(1);
                cpu.Clocked = false;
                RunFor(1);
                Equal(3, hits, "core clock stop cancels the pending deadline");
                bus.WriteDoubleWord(coreDividers, 1);
                start = machine.ClockSource.CurrentValue.Ticks;
                cpu.Clocked = true;
                RunFor(1);
                Equal(4, hits, "resuming the clock schedules the remaining cycles");
                Equal(500, (uint)(lastHit - start), "remaining cycles use the new 96 MHz clock");

                const uint scu = 0x4007c000;
                bus.WriteDoubleWord(dwtBase, 0);
                Equal(comp0ID | matched | cycleMatch, bus.ReadDoubleWord(function), "the resumed match clears on read");
                bus.WriteDoubleWord(coreDividers, 2);
                bus.WriteDoubleWord(scu + 0x20, 0x00180a11); // FIRC × 25 / 22 = 1.2 GHz / 11.
                bus.WriteDoubleWord(scu, 1);
                RunFor(620);
                Equal(0x21, bus.ReadDoubleWord(scu + 8) & 0x23, "the fractional PLL drives the core");

                bus.WriteDoubleWord(comp, 6);
                bus.WriteDoubleWord(count, 0);
                bus.WriteDoubleWord(dwtBase, 1);
                start = machine.ClockSource.CurrentValue.Ticks;
                RunForNanoseconds(54);
                Equal(5, bus.ReadDoubleWord(count), "five PLL cycles have elapsed at 54 ns");
                Equal(4, hits, "the sixth PLL cycle is still pending");
                RunForNanoseconds(1);
                Equal(5, hits, "the sixth PLL cycle emits exactly one match");
                Equal(55, (uint)(lastHit - start), "the match fires at the exact fractional PLL deadline");
                Equal(6, bus.ReadDoubleWord(count), "CYCCNT reaches six at 55 ns");
                Equal(comp0ID | matched | cycleMatch, bus.ReadDoubleWord(function), "the PLL deadline latches MATCHED");

                bus.WriteDoubleWord(comp, 12);
                start = machine.ClockSource.CurrentValue.Ticks;
                RunForNanoseconds(5); // Keep 6/11 of a cycle when halving the core clock.
                bus.WriteDoubleWord(coreDividers, 0x00010002);
                RunForNanoseconds(99);
                Equal(11, bus.ReadDoubleWord(count), "the divided clock is one nanosecond short of the match");
                Equal(5, hits, "changing the divider does not trigger an early match");
                RunForNanoseconds(1);
                Equal(6, hits, "the divided clock emits one match");
                Equal(105, (uint)(lastHit - start), "the deadline retains the partial cycle across the divider change");
                Equal(12, bus.ReadDoubleWord(count), "CYCCNT reaches twelve at the new deadline");
                Equal(comp0ID | matched | cycleMatch, bus.ReadDoubleWord(function), "the divided clock latches MATCHED");

                void RunForNanoseconds(ulong nanoseconds)
                    => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(nanoseconds));
            }

            public void CheckDWTDebugEvent()
            {
                const uint dwt = 0xe0001000, demcr = 0xe000edfc, dfsr = 0xe000ed30;
                const uint traceEnable = 1u << 24, monitorEnable = 1u << 16;
                const uint vector = 12, handler = 0x20000300;
                WriteResetVector(0x20003000);
                bus.WriteDoubleWord(VectorTable + vector * 4, handler | 1);
                cpu.VectorTableOffset = VectorTable;
                cpu.AssembleBlock(ThumbCode, $@"
cpsid i
ldr r0, ={dwt}
ldr r1, ={demcr}
ldr r2, ={Result}
ldr r3, ={traceEnable}
str r3, [r1]
movs r3, #96
str r3, [r0, #0x20]
movs r3, #0x11
str r3, [r0, #0x28]
movs r3, #96
str r3, [r0, #4]
dsb
ldr r3, [r0, #0x28]
str r3, [r2]
ldr r3, ={traceEnable | monitorEnable}
str r3, [r1]
movs r3, #96
str r3, [r0, #4]
dsb
ldr r3, [r0, #0x28]
str r3, [r2, #4]
ldr r3, ={dfsr}
ldr r3, [r3]
str r3, [r2, #8]
movs r3, #0
str r3, [r0, #4]
cpsie i
movs r3, #1
str r3, [r0]
b .
");
                cpu.AssembleBlock(handler, $@"
ldr r0, ={Result}
mrs r1, ipsr
str r1, [r0, #12]
ldr r2, ={dfsr}
ldr r1, [r2]
str r1, [r0, #16]
str r1, [r2]
ldr r2, ={dwt}
ldr r1, [r2, #0x28]
str r1, [r0, #20]
movs r1, #0
str r1, [r2]
ldr r1, [r0, #24]
adds r1, #1
str r1, [r0, #24]
bx lr
");
                RunFor(100);
                CheckWords(Result, 0x58000011, 0x59000011, 0, vector, 1 << 2, 0x59000011, 1);
                Equal(0, bus.ReadDoubleWord(dfsr), "DebugMonitor acknowledged DFSR.DWTTRAP");
            }

            public void CheckDWTSnapshot()
            {
                const ulong dwt = 0xe0001000, count = dwt + 4, comp = dwt + 0x20, function = comp + 8;
                const ulong demcr = 0xe000edfc;
                cpu.IsHalted = true;
                bus.WriteDoubleWord(demcr, 1u << 24);
                bus.WriteDoubleWord(comp, 96);
                bus.WriteDoubleWord(function, 1);
                bus.WriteDoubleWord(dwt, 1);
                RunFor(1);
                Equal(48, bus.ReadDoubleWord(count), "snapshot starts midway to the match deadline");

                var manager = EmulationManager.Instance;
                if(!manager.CurrentEmulation.TryGetMachineName(machine, out var machineName))
                {
                    throw new RecoverableException("DWT snapshot test machine has no name");
                }
                var snapshot = Path.Combine(Path.GetTempPath(), $"ipk-dwt-{Guid.NewGuid():N}.save");
                try
                {
                    manager.Save(snapshot);
                    manager.Load(snapshot);
                    if(!manager.CurrentEmulation.TryGetMachineByName(machineName, out var restored))
                    {
                        throw new RecoverableException("DWT is absent from the restored machine");
                    }
                    var restoredBus = restored.SystemBus;
                    Equal(0x58000001, restoredBus.ReadDoubleWord(function), "restored deadline remains pending");
                    RunFor(1);
                    Equal(96, restoredBus.ReadDoubleWord(count), "restored cycle count advances at 48 MHz");
                    Equal(0x59000001, restoredBus.ReadDoubleWord(function), "restored comparator reaches original deadline");
                    restoredBus.WriteDoubleWord(demcr, 0);
                    RunFor(1);
                    Equal(96, restoredBus.ReadDoubleWord(count), "restored DEMCR hook gates the cycle count");
                }
                finally
                {
                    File.Delete(snapshot);
                }
            }

            public void CheckDWTInstructionWatchpoints()
            {
                const uint dwt = 0xe0001000, demcr = 0xe000edfc, traceEnable = 1u << 24, matched = 1u << 24;
                const uint instruction = 0x402, upperLimit = 0x403;
                var watched = new[] { ThumbCode + 6, ThumbCode + 8, ThumbCode + 10, ThumbCode + 12 };
                for(var index = 0; index < watched.Length; index++)
                {
                    ConfigureComparator(index, watched[index], instruction);
                }
                bus.WriteDoubleWord(demcr, traceEnable);
                WriteResetVector(0x20003000);
                cpu.VectorTableOffset = VectorTable;
                cpu.AssembleBlock(ThumbCode, @"
movs r0, #0
cmp r0, #0
it ne
movne.n r0, #7
b.n taken
adds r0, #8
taken:
add.w r0, r0, #1
b.n .
");
                RunFor(2);
                Equal(1, (uint)cpu.GetRegister(0).RawValue, "failed IT condition and taken branch suppress side effects");
                Equal(matched, ReadMatch(0), "an instruction reached under a false IT condition matches");
                Equal(matched, ReadMatch(1), "the taken branch instruction matches");
                Equal(0, ReadMatch(2), "the skipped fall-through instruction does not match");
                Equal(matched, ReadMatch(3), "the first halfword of a 32-bit instruction matches");
                Equal(0, ReadMatch(3), "reading FUNCTION clears the instruction match");

                const uint lower0 = ThumbCode + 0x40, upper0 = lower0 + 4;
                const uint lower2 = ThumbCode + 0x60, upper2 = lower2 + 4;
                ConfigureComparator(0, lower0, instruction);
                ConfigureComparator(1, upper0, upperLimit);
                ConfigureComparator(2, lower2, instruction);
                ConfigureComparator(3, upper2, upperLimit);
                foreach(var (pc, index) in new[] { (lower0 - 2, -1), (lower0, 0), (upper0, 0),
                                                  (lower2, 2), (lower2 + 2, 2), (upper2, 2), (upper2 + 2, -1) })
                {
                    cpu.AssembleBlock(pc, "b.n .");
                    cpu.PC = pc;
                    RunFor(1);
                    Equal(index == 0 ? matched : 0, ReadMatch(0), $"range 0–1 at 0x{pc:x}");
                    Equal(index == 2 ? matched : 0, ReadMatch(2), $"range 2–3 at 0x{pc:x}");
                }
                bus.WriteDoubleWord(demcr, 0);
                cpu.PC = lower2;
                RunFor(1);
                Equal(0, ReadMatch(2), "clearing TRCENA removes the instruction range");

                void ConfigureComparator(int index, uint address, uint function)
                {
                    var comparator = dwt + 0x20 + (uint)index * 0x10;
                    bus.WriteDoubleWord(comparator, address);
                    bus.WriteDoubleWord(comparator + 8, function);
                }

                uint ReadMatch(int index) => bus.ReadDoubleWord(dwt + 0x28 + (uint)index * 0x10) & matched;
            }

            public void CheckDWTInstructionDebugEvent(bool waitsForInterrupt)
            {
                const uint dwt = 0xe0001000, demcr = 0xe000edfc, dfsr = 0xe000ed30;
                const uint traceEnable = 1u << 24, monitorEnable = 1u << 16, handler = 0x20000300;
                WriteResetVector(0x20003000);
                bus.WriteDoubleWord(VectorTable + 12 * 4, handler | 1);
                cpu.VectorTableOffset = VectorTable;
                var instruction = waitsForInterrupt ? "wfi\nmovs r3, #9\nstr r3, [r2]" : "str r3, [r2]";
                cpu.AssembleBlock(ThumbCode, $@"
ldr r0, ={demcr}
ldr r1, ={traceEnable | monitorEnable}
str r1, [r0]
ldr r0, ={dwt}
adr r1, watched
str r1, [r0, #0x20]
ldr r1, =0x412
ldr r2, ={Result}
movs r3, #7
{(waitsForInterrupt ? "str r3, [r2]" : "")}
str r1, [r0, #0x28]
watched:
{instruction}
b .
");
                cpu.AssembleBlock(handler, $@"
ldr r0, ={Result}
ldr r1, [r0]
str r1, [r0, #4]
mrs r1, ipsr
str r1, [r0, #8]
ldr r2, ={dfsr}
ldr r1, [r2]
str r1, [r0, #12]
ldr r2, ={dwt}
ldr r1, [r2, #0x28]
str r1, [r0, #16]
bx lr
");
                RunFor(10);
                CheckWords(Result, waitsForInterrupt ? 9u : 7u, 7, 12, 1 << 2, 0x59000412);
            }

            public void CheckDWTInstructionWithDebugger()
            {
                const uint comp = 0xe0001020, function = comp + 8, demcr = 0xe000edfc;
                const uint traceEnable = 1u << 24, instruction = 0x402, matched = 1u << 24;
                WriteResetVector(0x20003000);
                cpu.VectorTableOffset = VectorTable;
                cpu.AssembleBlock(ThumbCode, "movs r0, #37\nmovs r0, #38\nb.n .");
                bus.WriteDoubleWord(comp, ThumbCode);
                bus.WriteDoubleWord(function, instruction);
                bus.WriteDoubleWord(demcr, traceEnable);

                var emulation = EmulationManager.Instance.CurrentEmulation;
                var previousStepBlocking = emulation.SingleStepBlocking;
                CpuAddressHook debugger = (core, _) => core.EnterSingleStepModeSafely(new HaltArguments(HaltReason.Breakpoint, core));
                try
                {
                    emulation.SingleStepBlocking = false;
                    cpu.AddHook(ThumbCode, debugger);
                    RunFor(2);
                    Equal(ThumbCode, (uint)cpu.PC.RawValue, "the debugger stops at the watched instruction");
                    Equal(0, (uint)cpu.GetRegister(0).RawValue, "the instruction has yet to modify R0");
                    Equal(0, bus.ReadDoubleWord(function) & matched, "the debugger stop does not signal DWT");

                    cpu.RemoveHook(ThumbCode, debugger);
                    cpu.IsHalted = true;
                    RunFor(2);
                    cpu.IsHalted = false;
                    if(cpu.TimeHandle.Enabled)
                    {
                        throw new RecoverableException("Releasing the host halt must leave non-blocking single-step waiting for a command");
                    }
                    RunFor(2);
                    Equal(ThumbCode, (uint)cpu.PC.RawValue, "the core stays at the breakpoint until the debugger steps");

                    // Step starts the emulation before issuing its command. Hold virtual time until that command.
                    emulation.SingleStepBlocking = true;
                    Equal(ThumbCode + 2, (uint)cpu.Step(), "the debugger steps over exactly one Thumb instruction");
                }
                finally
                {
                    emulation.PauseAll();
                    cpu.IsHalted = true;
                    cpu.ExecutionMode = ExecutionMode.Continuous;
                    emulation.SingleStepBlocking = previousStepBlocking;
                }
                Equal(37, (uint)cpu.GetRegister(0).RawValue, $"resuming executes the instruction (PC {cpu.PC})");
                Equal(matched, bus.ReadDoubleWord(function) & matched, "the resumed instruction signals DWT");
                Equal(0, bus.ReadDoubleWord(function) & matched, "the earlier match clears on read");
            }

            public void CheckDWTResetDomains()
            {
                const uint dwt = 0xe0001000, count = dwt + 4, comp = dwt + 0x20, function = comp + 8;
                const uint aircr = 0xe000ed0c, demcr = 0xe000edfc, dfsr = 0xe000ed30, rssr = 0x4007f000;
                const uint traceAndResetCatch = (1 << 24) | 1, monitorEnable = 1u << 16, monitorRequest = 1u << 19;
                const uint requestSoftwareReset = 0x05fa0004, softwareResetReason = 1u << 8;

                WriteResetVector(0x20003000);
                cpu.VectorTableOffset = VectorTable;
                cpu.AssembleBlock(ThumbCode, "b.n .");
                RunFor(2);
                cpu.Clocked = false;
                bus.WriteDoubleWord(demcr, traceAndResetCatch | monitorEnable | monitorRequest);
                bus.WriteDoubleWord(comp, 24);
                bus.WriteDoubleWord(function, 0x11);
                bus.WriteDoubleWord(dwt, 1);
                bus.WriteDoubleWord(count, 24);
                Equal(1 << 2, bus.ReadDoubleWord(dfsr), "a cycle match sets DWTTRAP before software reset");
                bus.WriteDoubleWord(rssr, bus.ReadDoubleWord(rssr));
                bus.WriteDoubleWord(aircr, requestSoftwareReset);
                RunFor(5);
                Equal(softwareResetReason, bus.ReadDoubleWord(rssr), "AIRCR caused an RCU software reset");
                Equal(traceAndResetCatch, bus.ReadDoubleWord(demcr), "software reset retains the cold-only DEMCR bits");
                Equal(1 << 2, bus.ReadDoubleWord(dfsr), "software reset retains the sticky debug cause");
                Equal(0x40000001, bus.ReadDoubleWord(dwt), "software reset retains CYCCNTENA");
                Equal(24, bus.ReadDoubleWord(count), "software reset retains CYCCNT with the core clock stopped");
                Equal(24, bus.ReadDoubleWord(comp), "software reset retains COMP0");
                Equal(0x59000011, bus.ReadDoubleWord(function), "software reset retains FUNCTION0 and its match");

                machine.Reset();
                Equal(0, bus.ReadDoubleWord(demcr), "power-on reset clears the debug control");
                Equal(0, bus.ReadDoubleWord(dfsr), "power-on reset clears the debug cause");
                Equal(0x40000000, bus.ReadDoubleWord(dwt), "power-on reset clears CYCCNTENA");
                Equal(0, bus.ReadDoubleWord(count), "power-on reset clears CYCCNT");
                Equal(0, bus.ReadDoubleWord(comp), "power-on reset clears the comparator");
                Equal(0x58000000, bus.ReadDoubleWord(function), "power-on reset keeps only the comparator capabilities");
            }

            public void CheckDWTDataWatchpoints()
            {
                const uint dwt = 0xe0001000, demcr = 0xe000edfc, rssr = 0x4007f000, watched = 0x20001400;
                const uint traceEnable = 1u << 24, matched = 1u << 24;
                const uint writeAddress = 5, readAddress = 6, addressLimit = 7, writeValue = 9, linkedValue = 11;
                WriteResetVector(0x20003000);
                cpu.VectorTableOffset = VectorTable;
                bus.WriteDoubleWord(demcr, traceEnable);

                SetComparator(0, watched + 3, writeAddress);
                SetComparator(1, watched + 1, readAddress);
                SetComparator(2, watched + 0xa, readAddress);
                SetComparator(3, watched + 0xd, addressLimit);
                bus.WriteDoubleWord(watched, 0x11223344);
                bus.ReadDoubleWord(watched);
                Equal(0, Match(0), "a host write does not match the guest watchpoint");
                Equal(0, Match(1), "a host read does not match the guest watchpoint");
                RunGuest($"ldr r0, ={watched}\nstr r0, [r0]\nldr r1, [r0, #8]");
                Equal(matched, Match(0), "a word store overlaps the watched byte");
                Equal(0, Match(1), "the same store does not match a read-only comparator");
                Equal(matched, Match(2), "a word read covers the inclusive lower limit");
                RunGuest($"ldr r0, ={watched}\nldrb r1, [r0, #0xe]");
                Equal(0, Match(2), "a byte just outside the interval does not match");
                RunGuest($"ldr r0, ={watched}\nldrb r1, [r0, #0xd]");
                Equal(matched, Match(2), "a byte at the upper limit matches the lower comparator");

                SetComparator(1, rssr, 0x800 | readAddress);
                RunGuest($"ldr r0, ={rssr}\nldr r1, [r0]");
                Equal(matched, Match(1), "a successful guest MMIO read matches");
                bus.WriteDoubleWord(demcr, 0);
                RunGuest($"ldr r0, ={rssr}\nldr r1, [r0]");
                Equal(0, Match(1), "clearing TRCENA disables data watchpoints");

                bus.WriteDoubleWord(demcr, traceEnable);
                SetComparator(3, 0xa5a5a5a5, writeValue);
                Store(watched, 0x12a53456);
                Equal(matched, Match(3), "an unlinked byte value matches any lane of the store");
                RunGuest($"ldr r0, ={watched}\nldr r1, [r0]");
                Equal(0, Match(3), "the same value does not match a write-only comparator on a read");
                SetComparator(3, 0xbcd1bcd1, 0x400 | writeValue);
                Store(watched, 0xd1, "strb");
                Equal(0, Match(3), "a byte store is too narrow for a halfword value");
                Store(watched, 0xbcd1ddac);
                Equal(matched, Match(3), "an unlinked halfword compares the upper aligned lane");

                SetComparator(2, watched + 1, writeAddress);
                SetComparator(3, 0xa5a5a5a5, linkedValue);
                Store(watched, 0x00a50000);
                Equal(matched, Match(2), "the lower comparator latches the address independently");
                Equal(0, Match(3), "the linked comparator ignores a match in a different byte lane");
                Store(watched, 0x0000a500);
                Equal(matched, Match(2), "the store reaches the watched address");
                Equal(matched, Match(3), "the linked value matches the selected byte lane");
                Equal(0, Match(3), "reading FUNCTION clears the data match");

                SetComparator(2, watched + 3, writeAddress);
                Store(watched + 1, 0x00a50000);
                Equal(matched, Match(2), "an unaligned store covers the watched byte");
                Equal(matched, Match(3), "the unaligned store reports the correct linked byte");

                void SetComparator(int index, uint target, uint function)
                {
                    var offset = dwt + 0x20 + (uint)index * 0x10;
                    bus.WriteDoubleWord(offset, target);
                    bus.WriteDoubleWord(offset + 8, function);
                    bus.ReadDoubleWord(offset + 8);
                }

                uint Match(int index) => bus.ReadDoubleWord(dwt + 0x28 + (uint)index * 0x10) & matched;
                void Store(uint target, uint value, string mnemonic = "str")
                    => RunGuest($"ldr r0, ={target}\nldr r1, ={value}\n{mnemonic} r1, [r0]");
            }

            public void CheckDWTPrivilegedAccess(bool write)
            {
                const uint dwtControl = 0xe0001000, cycleCount = dwtControl + 4, demcr = 0xe000edfc;
                const uint shcsr = 0xe000ed24, cfsr = 0xe000ed28, bfar = 0xe000ed38;
                const uint faultPC = 0x20000200, handler = 0x20000300;
                const uint busFaultVector = 5, busFaultEnable = 1u << 17, preciseBusFaultWithAddress = 0x8200;
                const uint controlReset = 0x40000000, initialCount = 0x12345678, attemptedCount = 0x89abcdef;
                var target = write ? cycleCount : dwtControl;
                var expectedValue = write ? initialCount : controlReset;
                var registerName = write ? "DWT_CYCCNT" : "DWT_CTRL";

                WriteResetVector(0x20003000);
                bus.WriteDoubleWord(VectorTable + 4 * busFaultVector, handler | 1);
                bus.WriteDoubleWord(shcsr, busFaultEnable);
                bus.WriteDoubleWord(demcr, 1u << 24);
                bus.WriteDoubleWord(cycleCount, initialCount);
                cpu.VectorTableOffset = VectorTable;

                cpu.AssembleBlock(ThumbCode, $@"
                    ldr r4, =0x{Result:x}
                    ldr r0, =0x{target:x}
                    ldr r2, =0x{faultPC | 1:x}
                    ldr r3, =0x{attemptedCount:x}
                    movs r1, #1
                    msr control, r1
                    isb sy
                    bx r2");
                var access = write ? "str r3, [r0]" : "ldr r3, [r0]";
                cpu.AssembleBlock(faultPC, $@"
                    {access}
                    movs r1, #1
                    str r1, [r4, #12]
                    b .");
                cpu.AssembleBlock(handler, @"
                    mrs r1, ipsr
                    str r1, [r4]
                    ldr r1, [sp, #24]
                    str r1, [r4, #4]
                    ldr r1, [r0]
                    str r1, [r4, #8]
                    b .");

                RunFor(20);
                Equal(busFaultVector, bus.ReadDoubleWord(Result), $"unprivileged {registerName} access takes BusFault");
                Equal(preciseBusFaultWithAddress, bus.ReadDoubleWord(cfsr), "the fault is precise with a valid address");
                Equal(target, bus.ReadDoubleWord(bfar), "BFAR records the DWT register address");
                Equal(faultPC, bus.ReadDoubleWord(Result + 4), "the exception frame records the faulting instruction");
                Equal(expectedValue, bus.ReadDoubleWord(Result + 8), $"the privileged handler reads unchanged {registerName}");
                Equal(0, bus.ReadDoubleWord(Result + 12), "the Thread continuation has not executed");
                Equal(expectedValue, bus.ReadDoubleWord(target), $"the debugger reads unchanged {registerName}");
            }

            public void CheckDWTDataDebugEvent(bool load)
            {
                const uint demcr = 0xe000edfc, dfsr = 0xe000ed30, comp = 0xe0001020, handler = 0x20000300;
                const uint traceAndMonitor = (1u << 24) | (1u << 16);
                const uint watched = 0x20001400, data = 0x12345678, secondWord = 0xaabbccdd;
                var function = load ? 0x816u : 0x815u;
                WriteResetVector(0x20003000);
                bus.WriteDoubleWord(VectorTable + 12 * 4, handler | 1);
                cpu.VectorTableOffset = VectorTable;
                if(load)
                {
                    bus.WriteDoubleWord(watched, data);
                    bus.WriteDoubleWord(watched + 4, secondWord);
                }
                bus.WriteDoubleWord(demcr, traceAndMonitor);
                bus.WriteDoubleWord(comp, watched);
                bus.WriteDoubleWord(comp + 8, function);
                var inspectStore = load ? "" : $"ldr r2, ={watched}\nldr r2, [r2]";
                cpu.AssembleBlock(handler, $@"
ldr r3, ={Result}
str r0, [r3]
str r1, [r3, #4]
{inspectStore}
str r2, [r3, #8]
mrs r2, ipsr
str r2, [r3, #12]
ldr r2, ={dfsr}
ldr r2, [r2]
str r2, [r3, #16]
bx lr
");
                var access = load ? "ldmia r0!, {r1, r2}" : $"ldr r1, ={data}\nstr r1, [r0], #4";
                RunGuest($"ldr r0, ={watched}\n{access}\nmovs r0, #0");
                CheckWords(Result, watched + (load ? 8u : 4u), data, load ? secondWord : data, 12, 1 << 2);
                Equal(0x59000000 | function, bus.ReadDoubleWord(comp + 8), "the watchpoint sets MATCHED");
            }

            private void RunGuest(string instructions)
            {
                cpu.AssembleBlock(ThumbCode, instructions + "\nb .");
                cpu.PC = ThumbCode;
                RunFor(10);
            }

            private void WriteResetVector(uint initialStack)
            {
                bus.WriteDoubleWord(VectorTable, initialStack);
                bus.WriteDoubleWord(VectorTable + 4, ThumbCode | 1);
            }

            private void CheckWords(uint address, params uint[] expected)
            {
                foreach(var word in expected)
                {
                    Equal(word, bus.ReadDoubleWord(address), $"SRAM at 0x{address:x8}");
                    address += 4;
                }
            }

            private static void Equal(uint expected, uint actual, string description)
            {
                if(expected != actual)
                {
                    throw new RecoverableException($"{description}, expected 0x{expected:x}, got 0x{actual:x}");
                }
            }

            private static void RunFor(ulong microseconds)
                => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(microseconds));

            private readonly IMachine machine;
            private readonly IBusController bus;
            private readonly CortexM cpu;

            private const uint VectorTable = 0x20000000, ThumbCode = 0x20000100, Result = 0x20001000;
        }
    }
}
