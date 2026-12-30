using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuTMRTests
    {
        public static void CheckYuntuTMR(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var test = new TimerFixture(machine);
            test.CheckCompareAcrossWrap();
            test.CheckPrescalerPhaseWithClockGates();
            test.CheckResetAndFractionalTicks();
            test.CheckNonIntegralBusClock();
            test.CheckCounterWriteWithMaximumPrescaler();
            test.CheckSimultaneousMatchesDuringReconfiguration();
            test.CheckReprogramAtQueuedComparison();
            Console.WriteLine("TMR register checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuTMRGuestCounterReads(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new TimerFixture(machine).CheckGuestCounterReads();
            Console.WriteLine("TMR0 guest CNT reads reflect both in-block instruction times");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuTMRGuestFirstIRQ(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new TimerFixture(machine).CheckGuestFirstIRQ();
            Console.WriteLine("TMR0 IRQ follows the guest enable and flag stores through both windows");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuTMRGuestGateFault(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new TimerFixture(machine).CheckGuestGateFault();
            Console.WriteLine("TMR0 guest access faults in both windows with IPC84 closed and recovers after reopening");
            Environment.ExitCode = 0;
        }

        private sealed class TimerFixture
        {
            public TimerFixture(IMachine machine)
            {
                this.machine = machine;
                bus = machine.SystemBus;
                cpu = (CortexM)machine["sysbus.cpu"];
                timer = (YuntuTimer)machine["sysbus.tmr0"];
            }

            public void CheckCompareAcrossWrap()
            {
                bus.WriteDoubleWord(ClockControl, 1);
                bus.WriteDoubleWord(AliasBase + Prescaler, 23);
                Expect(Read(Prescaler), 23, "prescaler from alias");
                Write(Counter, 0xfffffffd);
                ConfigureChannel(0, 0xfffffffe);
                ConfigureChannel(1, 0);
                ConfigureChannel(2, 0);
                ConfigureChannel(3, 1);
                Write(Control, uint.MaxValue);
                RunFor(900);
                Expect(Read(Control), 3, "control masks reserved bits");
                CheckCounterAndFlags(0xfffffffd, 0b0000, "before first comparison");
                RunFor(200);
                CheckCounterAndFlags(0xfffffffe, 0b0001, "first comparison");
                Expect(bus.ReadDoubleWord(NvicPending0), 0x80000000, "NVIC channel 0 pending");
                RunFor(2000);
                CheckCounterAndFlags(0, 0b0111, "simultaneous comparisons when the counter wraps");
                Expect(bus.ReadDoubleWord(NvicPending1), 3, "NVIC channels 1 and 2 pending");
                RunFor(1000);
                CheckCounterAndFlags(1, 0b1111, "comparison after wrap");
                Expect(bus.ReadDoubleWord(NvicPending1), 7, "NVIC channel 3 pending");
                bus.WriteDoubleWord(AliasBase + ChannelFlags, 1);
                bus.WriteDoubleWord(AliasBase + ChannelFlags + ChannelStride, 1);
                bus.WriteDoubleWord(AliasBase + ChannelFlags + 2 * ChannelStride, 0);
                CheckFlags(0b1100, "alias flag writes clear only bits set to one");
            }

            public void CheckPrescalerPhaseWithClockGates()
            {
                Write(Control, 0);
                Write(Prescaler, 0);
                Write(Prescaler, 23);
                Write(Counter, 10);
                ConfigureChannel(0, 12);
                for(var channel = 1; channel < ChannelCount; channel++)
                {
                    ConfigureChannel(channel, 11, enabled: false);
                }
                Write(Control, 3);
                RunFor(500);
                bus.WriteDoubleWord(AliasBase + ChannelCompare, 11);
                cpu.IsHalted = true;
                RunFor(100_000);
                CheckCounterAndFlags(10, 0b0000, "debug halt freezes the counter");
                bus.WriteDoubleWord(ClockControl, 0);
                cpu.IsHalted = false;
                RunFor(100_000);
                CheckCounterAndFlags(10, 0b0000, "IPC gate keeps the counter frozen after debug release");
                bus.WriteDoubleWord(ClockControl, 1);
                RunFor(450);
                CheckCounterAndFlags(10, 0b0000, "prescaler retains its partial interval");
                RunFor(100);
                CheckCounterAndFlags(11, 0b0001, "rescheduled comparison after the remaining prescaler interval");

                bus.WriteDoubleWord(SystemDividers, 0x00010003);
                Write(Counter, 100);
                RunFor(4100);
                Expect(Read(Counter), 102, "new system clock divider");
            }

            public void CheckResetAndFractionalTicks()
            {
                timer.Reset();
                for(ulong offset = 0; offset < 0x4c; offset += 4)
                {
                    Expect(Read(offset), 0, $"reset register 0x{offset:x}");
                }
                bus.WriteDoubleWord(SystemDividers, 0x00010001);
                Write(Prescaler, uint.MaxValue);
                Write(Control, 1);
                RunFor(10_600);
                Expect(Read(Prescaler), 255, "prescaler masks reserved bits");
                Expect(Read(Counter), 0, "before the first tick with the maximum prescaler");
                RunFor(200);
                Expect(Read(Counter), 1, "first tick with the maximum prescaler");

                timer.Reset();
                for(var channel = 0; channel < ChannelCount; channel++)
                {
                    ConfigureChannel(channel, (uint)channel + 1);
                }
                Write(Control, 1);
                RunFor(41);
                CheckCounterAndFlags(0, 0b0000, "before comparison at 42 ns");
                RunFor(1);
                CheckCounterAndFlags(1, 0b0001, "comparison at 42 ns");
                RunFor(42);
                CheckCounterAndFlags(2, 0b0011, "comparison at 84 ns");
                RunFor(40);
                CheckCounterAndFlags(2, 0b0011, "before comparison at 125 ns");
                RunFor(1);
                CheckCounterAndFlags(3, 0b0111, "comparison at 125 ns");
                RunFor(41);
                CheckCounterAndFlags(3, 0b0111, "before comparison at 167 ns");
                RunFor(1);
                CheckCounterAndFlags(4, 0b1111, "comparison at 167 ns");
            }

            public void CheckNonIntegralBusClock()
            {
                timer.Reset();
                bus.WriteDoubleWord(SystemDividers, 0x00060204); // 96 MHz / (7 * 3 * 5).
                Write(Prescaler, 1);
                ConfigureChannel(0, 1000);
                Write(Control, 1);
                RunFor(2_187_499);
                CheckCounterAndFlags(999, 0, "before comparison at the divided-clock deadline");
                RunFor(1);
                CheckCounterAndFlags(1000, 1, "at the divided-clock deadline");

                ConfigureChannel(0, 1001);
                RunFor(751);
                bus.WriteDoubleWord(ClockControl, 0);
                RunFor(5000);
                CheckCounterAndFlags(1000, 0, "IPC gate pauses the divided clock");
                bus.WriteDoubleWord(ClockControl, 1);
                RunFor(1436);
                CheckCounterAndFlags(1000, 0, "before the first comparison after reopening the gate");
                RunFor(1);
                CheckCounterAndFlags(1001, 1, "after the remaining divided-clock cycles");

                timer.Reset();
                Write(Prescaler, 2);
                ConfigureChannel(0, 1);
                Write(Control, 1);
                RunFor(1200); // One complete slow-bus cycle and part of the second.
                bus.WriteDoubleWord(SystemDividers, 0x00060203); // The new slow-bus period is 875 ns.
                RunFor(1749);
                CheckCounterAndFlags(0, 0, "before two more bus cycles at the new divider");
                RunFor(1);
                CheckCounterAndFlags(1, 1, "divider change retains the complete prescaler input cycle");

                timer.Reset();
                Write(Prescaler, 2);
                ConfigureChannel(0, 1);
                Write(Control, 1);
                RunFor(500);
                Write(Prescaler, 1);
                RunFor(1249);
                CheckCounterAndFlags(0, 0, "before comparison after a prescaler write within a bus cycle");
                RunFor(1);
                CheckCounterAndFlags(1, 1, "prescaler write retains the input clock phase");
            }

            public void CheckCounterWriteWithMaximumPrescaler()
            {
                timer.Reset();
                bus.WriteDoubleWord(SystemDividers, 0x00010001); // 24 MHz slow bus.
                Write(Prescaler, 255);
                Write(Control, 1);
                RunFor(250); // Six slow-bus cycles into the 256-cycle prescaler interval.
                Write(Counter, 42);
                Expect(Read(Counter), 42, "a counter write takes effect immediately with the maximum prescaler");
                RunFor(10_416);
                Expect(Read(Counter), 42, "the next divided tick is still pending at 10666 ns");
                RunFor(1);
                Expect(Read(Counter), 43, "the counter write preserves the original divided tick at 10667 ns");
            }

            public void CheckSimultaneousMatchesDuringReconfiguration()
            {
                timer.Reset();
                bus.WriteDoubleWord(ClockControl, 1);
                bus.WriteDoubleWord(SystemDividers, 0x00010001); // 24 MHz slow bus.
                ConfigureChannel(0, 1);
                ConfigureChannel(1, 1);
                ConfigureChannel(2, 1);
                ConfigureChannel(3, 2);
                var irq0 = (GPIO)timer.Connections[0];
                irq0.AddStateChangedHook(Reconfigure);
                try
                {
                    Write(Control, 1);
                    RunFor(41);
                    CheckCounterAndFlags(0, 0, "before the common comparison tick");
                    RunFor(1);
                    CheckCounterAndFlags(1, 0b0011, "reprogramming preserves a latched match and W1C clears its peer");
                    Expect(timer.Connections[1].IsSet ? 1u : 0u, 1, "channel 1 still asserts its latched IRQ");
                    Expect(timer.Connections[2].IsSet ? 1u : 0u, 0, "channel 2 IRQ respects the W1C acknowledgement");
                    RunFor(42);
                    CheckCounterAndFlags(2, 0b1011, "the next counter tick still matches channel 3");
                }
                finally
                {
                    irq0.RemoveStateChangedHook(Reconfigure);
                }

                void Reconfigure(bool level)
                {
                    if(!level) return;
                    CheckCounterAndFlags(1, 0b0111, "all enabled comparators latch on the same counter tick");
                    bus.WriteDoubleWord(AliasBase + ChannelCompare + ChannelStride, 7);
                    bus.WriteDoubleWord(AliasBase + ChannelFlags + 2 * ChannelStride, 1);
                }
            }

            public void CheckReprogramAtQueuedComparison()
            {
                timer.Reset();
                bus.WriteDoubleWord(ClockControl, 1);
                var originalDividers = bus.ReadDoubleWord(SystemDividers);
                // Register the writer first so the old TMR comparison is queued when CMP changes.
                var earlier = new LimitTimer(machine.ClockSource, 24_000_000, timer, "TMR compare update",
                    limit: 6, workMode: WorkMode.OneShot, eventEnabled: true);
                var testTimer = new YuntuTimer(machine, (YuntuIPC)machine["sysbus.ipc"], 84);
                try
                {
                    CheckDeadline();
                    CheckDeadline(changeDivider: true);
                    CheckDeadline(reset: true);
                    CheckGate(pauseNs: 1_000);
                    CheckGate(pauseNs: 0);
                }
                finally
                {
                    earlier.Enabled = false;
                    testTimer.Reset();
                    bus.WriteDoubleWord(ClockControl, 1);
                    bus.WriteDoubleWord(SystemDividers, originalDividers);
                }

                void CheckDeadline(bool changeDivider = false, bool reset = false)
                {
                    testTimer.Reset();
                    var observed = uint.MaxValue;
                    RunToFirstMatch(6, 250, Reprogram);
                    if(reset)
                    {
                        Expect(testTimer.ReadDoubleWord((long)Counter), 0, "reset discards the queued comparison");
                        Expect(testTimer.ReadDoubleWord((long)ChannelFlags), 0, "no stale match after reset");
                    }
                    else
                    {
                        Expect(observed, 6, "CNT seen by the earlier callback at 250 ns");
                        Expect(testTimer.ReadDoubleWord((long)Counter), 6, "changing CMP cannot advance CNT");
                        testTimer.WriteDoubleWord((long)ChannelFlags, 1);
                    }
                    CheckMatch(0, 12, 250, reset || changeDivider ? 750UL : 500UL);

                    void Reprogram()
                    {
                        if(reset)
                        {
                            testTimer.Reset();
                            testTimer.WriteDoubleWord((long)ChannelCompare, 12);
                            testTimer.WriteDoubleWord((long)ChannelControl, 1);
                            testTimer.WriteDoubleWord((long)Control, 1);
                            return;
                        }
                        observed = testTimer.ReadDoubleWord((long)Counter);
                        testTimer.WriteDoubleWord((long)ChannelCompare, 12);
                        if(changeDivider) bus.WriteDoubleWord(SystemDividers, 0x00010003); // 12 MHz.
                    }
                }

                void CheckGate(ulong pauseNs)
                {
                    testTimer.Reset();
                    testTimer.WriteDoubleWord((long)(ChannelCompare + ChannelStride), 15);
                    testTimer.WriteDoubleWord((long)(ChannelControl + ChannelStride), 1);
                    var gate = uint.MaxValue;
                    RunToFirstMatch(5, 209, () =>
                    {
                        bus.WriteDoubleWord(ClockControl, 0);
                        gate = bus.ReadDoubleWord(ClockControl);
                        if(pauseNs == 0) bus.WriteDoubleWord(ClockControl, 1);
                    });
                    Expect(gate, 0, "the fifth tick closes IPC84");
                    if(pauseNs != 0)
                    {
                        RunFor(pauseNs);
                        bus.WriteDoubleWord(ClockControl, 1);
                    }
                    Expect(testTimer.ReadDoubleWord((long)Counter), 5, "IPC84 holds CNT at the fifth tick");
                    Expect(testTimer.ReadDoubleWord((long)ChannelFlags), 1, "channel 0 latches the match before IPC84 closes");
                    testTimer.WriteDoubleWord((long)ChannelFlags, 1);
                    // The fifth tick rounded up to 209 ns. Losing its fraction delays tick 15 by 1 ns.
                    CheckMatch(1, 15, 209 + pauseNs, 625 + pauseNs);
                    Expect(testTimer.ReadDoubleWord((long)ChannelFlags), 0, "channel 0 stays acknowledged");
                }

                void RunToFirstMatch(uint compare, ulong deadline, Action reprogram)
                {
                    bus.WriteDoubleWord(SystemDividers, 0x00010001); // 24 MHz slow bus.
                    testTimer.WriteDoubleWord((long)ChannelCompare, compare);
                    testTimer.WriteDoubleWord((long)ChannelControl, 1);
                    earlier.Reset();
                    earlier.Limit = compare;
                    earlier.ResetValue();
                    earlier.LimitReached += reprogram;
                    try
                    {
                        earlier.Enabled = true;
                        testTimer.WriteDoubleWord((long)Control, 1);
                        RunFor(deadline - 1);
                        Expect(testTimer.ReadDoubleWord((long)Counter), compare - 1, "CNT before the queued comparison");
                        RunFor(1);
                    }
                    finally
                    {
                        earlier.LimitReached -= reprogram;
                    }
                }

                void CheckMatch(int channel, uint compare, ulong elapsed, ulong deadline)
                {
                    var flags = (long)(ChannelFlags + ChannelStride * (ulong)channel);
                    var irq = testTimer.Connections[channel];
                    RunFor(deadline - elapsed - 1);
                    Expect(testTimer.ReadDoubleWord((long)Counter), compare - 1, $"CNT before {deadline} ns");
                    Expect(testTimer.ReadDoubleWord(flags), 0, "no early comparison");
                    Expect(irq.IsSet ? 1u : 0u, 0, "IRQ stays low before the new match");
                    RunFor(1);
                    Expect(testTimer.ReadDoubleWord((long)Counter), compare, $"CNT at {deadline} ns");
                    Expect(testTimer.ReadDoubleWord(flags), 1, "the new comparison sets CHIF");
                    Expect(irq.IsSet ? 1u : 0u, 1, "the new comparison asserts IRQ");
                }
            }

            public void CheckGuestCounterReads()
            {
                const uint observations = 0x20000800, complete = 0x5a;
                const ulong primaryCount = TimerBase + Counter, mirroredCount = AliasBase + Counter;
                var split = RunTrial(splitBlocks: true);
                var inline = RunTrial(splitBlocks: false);

                Expect(split.First, 2, "split-block CNT load after 24 guest instructions");
                Expect(split.Second, 3, "split-block mirror CNT load after 34 guest instructions");
                Expect(inline.First, split.First, $"inline CNT load after 24 guest instructions, pair={inline}");
                Expect(inline.Second, split.Second, $"inline mirror CNT load after 34 guest instructions, pair={inline}");

                (uint First, uint Second) RunTrial(bool splitBlocks)
                {
                    var entry = splitBlocks ? 0x20000100u : 0x20000200u;
                    // A taken Thumb branch ends the block while consuming the same instruction slot as a NOP.
                    var firstBoundary = splitBlocks ? "b.n first_count" : "nop";
                    var secondBoundary = splitBlocks ? "b.n second_count" : "nop";
                    cpu.IsHalted = true;
                    timer.Reset();
                    bus.WriteDoubleWord(ClockControl, 1);
                    bus.WriteDoubleWord(SystemDividers, 0x00010001); // 24 MHz slow bus.
                    Write(Prescaler, 23); // One counter increment per microsecond.
                    for(var offset = 0u; offset <= 8; offset += 4)
                    {
                        bus.WriteDoubleWord(observations + offset, uint.MaxValue);
                    }

                    cpu.AssembleBlock(entry, $@"
movw r0, #0x{primaryCount & 0xffff:x}
movt r0, #0x{primaryCount >> 16:x}
movw r1, #0x{mirroredCount & 0xffff:x}
movt r1, #0x{mirroredCount >> 16:x}
movw r4, #0x{observations & 0xffff:x}
movt r4, #0x{observations >> 16:x}
.rept 17
nop
.endr
{firstBoundary}
first_count:
ldr.n r2, [r0]
str r2, [r4]
.rept 7
nop
.endr
{secondBoundary}
second_count:
ldr.n r2, [r1]
str r2, [r4, #4]
movs r2, #{complete}
str r2, [r4, #8]
wait_for_monitor:
nop
b.n wait_for_monitor"); // Stock TLib treats a branch to itself as WFI.

                    cpu.PerformanceInMips = 10;
                    cpu.SP = 0x20003000;
                    cpu.PC = entry | 1;
                    Write(Control, 1);
                    cpu.IsHalted = false;
                    cpu.TimeHandle.Enabled = true;
                    try
                    {
                        RunFor(10_000);
                    }
                    finally
                    {
                        cpu.IsHalted = true;
                    }

                    Expect(bus.ReadDoubleWord(observations + 8), complete, $"guest finished both CNT loads, split blocks={splitBlocks}");
                    return (bus.ReadDoubleWord(observations), bus.ReadDoubleWord(observations + 4));
                }
            }

            public void CheckGuestFirstIRQ()
            {
                const uint observations = 0x20000800;
                var irq = (GPIO)timer.Connections[0];
                foreach(var window in new[] { TimerBase, AliasBase })
                {
                    RunTrial(window, splitBlocks: true);
                    RunTrial(window, splitBlocks: false);
                }

                void RunTrial(ulong window, bool splitBlocks)
                {
                    var entry = (window == TimerBase ? 0x20000100u : 0x20000300u) + (splitBlocks ? 0u : 0x100u);
                    var flag = (window == TimerBase ? AliasBase : TimerBase) + ChannelFlags;
                    var label = $"CTRL at 0x{window:x}, split blocks={splitBlocks}";
                    string Boundary(string target) => splitBlocks ? $"b.n {target}" : "nop";

                    cpu.IsHalted = true;
                    timer.Reset();
                    bus.WriteDoubleWord(ClockControl, 1);
                    bus.WriteDoubleWord(SystemDividers, 0x00010001);
                    Write(Prescaler, 23); // 24 MHz slow bus, one counter tick per microsecond.
                    ConfigureChannel(0, 1);
                    for(var offset = 0u; offset <= 8; offset += 4)
                    {
                        bus.WriteDoubleWord(observations + offset, uint.MaxValue);
                    }

                    // At 10 MIPS, enable at 2.4 us, sample at 3.0 and 3.7 us, acknowledge at 4.0 us.
                    cpu.AssembleBlock(entry, $@"
movw r0, #0x{window & 0xffff:x}
movt r0, #0x{window >> 16:x}
movw r1, #0x{flag & 0xffff:x}
movt r1, #0x{flag >> 16:x}
movw r4, #0x{observations & 0xffff:x}
movt r4, #0x{observations >> 16:x}
movs r2, #1
.rept 16
nop
.endr
{Boundary("enable_timer")}
enable_timer:
str.n r2, [r0]
.rept 4
nop
.endr
{Boundary("before_match")}
before_match:
ldr.n r3, [r1]
str.n r3, [r4]
.rept 4
nop
.endr
{Boundary("after_match")}
after_match:
ldr.n r3, [r1]
str.n r3, [r4, #4]
{Boundary("acknowledge")}
acknowledge:
str.n r2, [r1]
ldr.n r3, [r0, #{ChannelFlags}]
str.n r3, [r4, #8]
wait_for_monitor:
nop
b.n wait_for_monitor");

                    cpu.PerformanceInMips = 10;
                    cpu.SP = 0x20003000;
                    cpu.PC = entry | 1;
                    var start = machine.ClockSource.CurrentValue.Ticks;
                    uint raisedAt = 0, clearedAt = 0;
                    void ObserveIRQ(bool high)
                    {
                        var elapsed = (uint)(machine.ClockSource.CurrentValue.Ticks - start);
                        if(high) raisedAt = elapsed;
                        else clearedAt = elapsed;
                    }
                    irq.AddStateChangedHook(ObserveIRQ);
                    try
                    {
                        cpu.IsHalted = false;
                        RunFor(10_000);
                    }
                    finally
                    {
                        cpu.IsHalted = true;
                        irq.RemoveStateChangedHook(ObserveIRQ);
                    }

                    Expect(raisedAt, 3_400, $"first IRQ one tick after enable (ns), {label}");
                    Expect(clearedAt, 4_000, $"IRQ falls at the W1C store (ns), {label}");
                    Expect(bus.ReadDoubleWord(observations), 0, $"flag before the match, {label}");
                    Expect(bus.ReadDoubleWord(observations + 4), 1, $"flag after the match, {label}");
                    Expect(bus.ReadDoubleWord(observations + 8), 0, $"opposite window sees W1C, {label}");
                }
            }

            public void CheckGuestGateFault()
            {
                const uint vectors = 0x20000000, entry = 0x20001000, handler = 0x20001100, results = 0x20002000;
                const uint stack = 0x20003000, faultStatus = 0xe000ed28;
                const uint primary = (uint)(TimerBase + Counter), alias = (uint)(AliasBase + Counter);
                const uint initial = 0x12345678, unread = 0xa5, first = 0x42, second = 0x56;
                cpu.IsHalted = true;
                bus.WriteDoubleWord(ClockControl, 1);
                Write(Counter, initial);
                bus.WriteDoubleWord(ClockControl, 0);
                Expect(bus.ReadDoubleWord(ClockControl), 0, "IPC84 is closed before guest access");
                bus.WriteDoubleWord(results, 0);
                bus.WriteDoubleWord(vectors, stack);
                bus.WriteDoubleWord(vectors + 4, entry | 1);
                bus.WriteDoubleWord(vectors + 12, handler | 1);
                cpu.AssembleBlock(entry, $@"
ldr r0, ={primary}
ldr r3, ={alias}
ldr r2, ={results}
movs r1, #{unread}
ldr.n r1, [r0]
str r1, [r2, #4]
movs r1, #{first}
str.n r1, [r0]
movs r1, #{unread}
ldr.n r1, [r3]
str r1, [r2, #8]
movs r1, #{second}
str.n r1, [r3]
ldr r4, ={ClockControl}
movs r1, #1
str r1, [r4]
ldr r1, [r0]
str r1, [r2, #12]
movs r1, #{first}
str r1, [r0]
ldr r1, [r3]
str r1, [r2, #16]
movs r1, #{second}
str r1, [r3]
ldr r1, [r0]
str r1, [r2, #20]
wfi
b .");
                // Save one record per fault and skip the offending 16-bit load or store on return.
                cpu.AssembleBlock(handler, $@"
ldr r0, ={results}
ldr r1, [r0]
adds r1, #1
str r1, [r0]
lsls r1, r1, #5
adds r0, r0, r1
mrs r1, ipsr
str r1, [r0]
ldr r2, ={faultStatus}
ldr r1, [r2, #16]
str r1, [r0, #8]
ldr r1, [r2]
str r1, [r0, #4]
str r1, [r2]
ldr r1, [sp, #24]
adds r1, #2
str r1, [sp, #24]
bx lr");
                cpu.VectorTableOffset = vectors;
                cpu.SP = stack;
                cpu.PC = entry | 1;
                cpu.PerformanceInMips = 10;
                cpu.IsHalted = false;
                try
                {
                    RunFor(100_000);
                }
                finally
                {
                    cpu.IsHalted = true;
                }

                Expect(bus.ReadDoubleWord(results), 4, "one fault per gated CNT load and store in each window");
                for(var fault = 1u; fault <= 4; fault++)
                {
                    var record = results + 32 * fault;
                    Expect(bus.ReadDoubleWord(record), 3, $"CNT access {fault} enters HardFault");
                    Expect(bus.ReadDoubleWord(record + 4) & 0xff00, 0x8200, $"CNT access {fault} sets PRECISERR and BFARVALID");
                    Expect(bus.ReadDoubleWord(record + 8), fault <= 2 ? primary : alias, $"CNT access {fault} records its own BFAR");
                }
                Expect(bus.ReadDoubleWord(results + 4), unread, "faulting primary read preserves its destination");
                Expect(bus.ReadDoubleWord(results + 8), unread, "faulting mirrored read preserves its destination");
                Expect(bus.ReadDoubleWord(ClockControl), 1, "guest reopens IPC84");
                Expect(bus.ReadDoubleWord(results + 12), initial, "both faulting stores preserve CNT");
                Expect(bus.ReadDoubleWord(results + 16), first, "mirror reads the recovered primary store");
                Expect(bus.ReadDoubleWord(results + 20), second, "primary reads the recovered mirrored store");
            }

            private uint Read(ulong offset) => bus.ReadDoubleWord(TimerBase + offset);

            private void Write(ulong offset, uint value) => bus.WriteDoubleWord(TimerBase + offset, value);

            private void ConfigureChannel(int channel, uint compare, bool enabled = true)
            {
                var offset = ChannelStride * (ulong)channel;
                Write(offset + ChannelFlags, 1);
                Write(offset + ChannelCompare, compare);
                Write(offset + ChannelControl, enabled ? 1u : 0u);
            }

            private void CheckCounterAndFlags(uint counter, uint flagMask, string description)
            {
                Expect(Read(Counter), counter, $"counter {description}");
                CheckFlags(flagMask, description);
            }

            private void CheckFlags(uint flagMask, string description)
            {
                for(var channel = 0; channel < ChannelCount; channel++)
                {
                    Expect(Read(ChannelFlags + ChannelStride * (ulong)channel), (flagMask >> channel) & 1u,
                        $"channel {channel} flags: {description}");
                }
            }

            private static void RunFor(ulong nanoseconds)
                => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(nanoseconds));

            private static void Expect(uint actual, uint expected, string description)
            {
                if(actual != expected)
                {
                    throw new RecoverableException($"TMR {description}: expected 0x{expected:x}, got 0x{actual:x}");
                }
            }

            private const ulong TimerBase = 0x40054000, AliasBase = 0x40054800;
            private const ulong Control = 0, Prescaler = 4, Counter = 8;
            private const ulong ChannelControl = 0x10, ChannelFlags = 0x14, ChannelCompare = 0x18, ChannelStride = 0x10;
            private const int ChannelCount = 4;
            private const ulong ClockControl = 0x4007d150, SystemDividers = 0x4007c004;
            private const ulong NvicPending0 = 0xe000e210, NvicPending1 = 0xe000e214;
            private readonly IMachine machine;
            private readonly IBusController bus;
            private readonly CortexM cpu;
            private readonly YuntuTimer timer;
        }
    }
}
