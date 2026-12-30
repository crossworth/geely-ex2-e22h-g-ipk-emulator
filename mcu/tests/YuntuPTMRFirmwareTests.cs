using System;
using System.Collections.Generic;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuPTMRFirmwareTests
    {
        public static void CheckYuntuOriginalPTMRTick(this IMachine machine, bool bankB)
        {
            var scheduler = bankB ? 0x51220u : 0x52484u;
            const uint timerBase = 0x4005a000, channel0VectorOffset = (16 + 48) * 4;
            const uint timerFlag = 0x10c;
            const uint dividers = 0x4007c004, timerGate = 0x4007d000 + 4 * 90;
            const uint slowDividerMask = 0xf, slowDividerBySix = 5, clockEnable = 1;
            const ulong bootBudgetNs = 100_000_000, tickPeriodNs = 5_000_000;
            const ulong slowerTickPeriodNs = 2 * tickPeriodNs;
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            var timer = (YuntuPeriodicTimer)machine["sysbus.periodicTimer"];
            var clock = (YuntuSystemClock)machine["sysbus.scu"];
            var reachedScheduler = false;
            cpu.AddHook(scheduler, RecordScheduler);
            try
            {
                cpu.IsHalted = false;
                RunFor(bootBudgetNs);
            }
            finally
            {
                cpu.RemoveHook(scheduler, RecordScheduler);
            }

            Expect(reachedScheduler, "Original firmware reached the FreeRTOS scheduler");
            Expect((bus.ReadDoubleWord(timerBase) & 1) != 0 && (bus.ReadDoubleWord(timerBase + 0x108) & 3) == 3,
                "Original firmware enables pTMR0 and channel 0 interrupts");
            var count = (ulong)bus.ReadDoubleWord(timerBase + 0x100) + 1;
            Expect(clock.SlowBusFrequency == 40_000_000 && count == 200_000,
                $"Original pTMR0 reload uses 200000 cycles of the 40 MHz slow bus, got {count} cycles at {clock.SlowBusFrequency} Hz");

            var vector = bus.ReadDoubleWord(channel0VectorOffset);
            Expect((vector & 1) != 0, "Original pTMR0 channel 0 vector points to a Thumb handler");
            var handler = vector & ~1u;
            var ticks = new List<(ulong AssertedAt, ulong ClearedAt, uint FlagOnRise, uint FlagOnFall, int HandlerEntries)>();
            var flagReads = new List<(ulong Time, uint Value)>();
            ulong? assertedAt = null;
            uint flagOnRise = 0;
            var handlerEntries = 0;
            var totalHandlerEntries = 0;
            cpu.AddHook(handler, RecordHandler);
            timer.Channel0.AddStateChangedHook(RecordInterrupt);
            bus.SetHookAfterPeripheralRead<uint>(timer, RecordRead);
            try
            {
                CheckCadence(tickPeriodNs);

                var originalDividers = bus.ReadDoubleWord(dividers);
                Expect((originalDividers & slowDividerMask) == 2 && clock.FastBusFrequency == 120_000_000,
                    "The original firmware divides the 120 MHz fast bus clock by three for pTMR0");
                bus.WriteDoubleWord(dividers, (originalDividers & ~slowDividerMask) | slowDividerBySix);
                Expect(clock.SlowBusFrequency == 20_000_000 && bus.ReadDoubleWord(timerBase + 0x100) + 1 == count,
                    "Changing the slow-bus divider to six preserves the firmware's reload count");
                CheckCadence(slowerTickPeriodNs);

                var firstResumedTick = ticks.Count;
                var handlerEntriesBeforeGate = totalHandlerEntries;
                var frozenAt = machine.ClockSource.CurrentValue.Ticks;
                var frozenCount = bus.ReadDoubleWord(timerBase + 0x104);
                var originalGate = bus.ReadDoubleWord(timerGate);
                Expect((originalGate & clockEnable) != 0, "The original firmware enables the pTMR0 IPC clock");
                bus.WriteDoubleWord(timerGate, originalGate & ~clockEnable);
                CheckSysTickWhileGated();
                Expect(ticks.Count == firstResumedTick && totalHandlerEntries == handlerEntriesBeforeGate && !timer.Channel0.IsSet,
                    "The closed pTMR0 gate suspends ticks and the original IRQ48 handler");
                Expect(bus.ReadDoubleWord(timerBase + 0x104) == frozenCount,
                    "The pTMR0 countdown is retained while the gate is closed");

                var resumedAt = machine.ClockSource.CurrentValue.Ticks;
                bus.WriteDoubleWord(timerGate, originalGate);
                CheckCadence(slowerTickPeriodNs);
                var expectedResumeTick = ticks[firstResumedTick - 1].AssertedAt + slowerTickPeriodNs + (resumedAt - frozenAt);
                Expect(ticks[firstResumedTick].AssertedAt == expectedResumeTick,
                    "Reopening the gate preserves the original deadline in active clock time");
            }
            finally
            {
                cpu.IsHalted = true;
                bus.SetHookAfterPeripheralRead<uint>(timer, null);
                timer.Channel0.RemoveStateChangedHook(RecordInterrupt);
                cpu.RemoveHook(handler, RecordHandler);
            }

            Console.WriteLine("Original pTMR0 tick cadence and IRQ48 acknowledgements verified");
            Environment.ExitCode = 0;

            void CheckSysTickWhileGated()
            {
                const uint tickReload = 0xe000e014, icsr = 0xe000ed04, vtor = 0xe000ed08;
                const uint sysTickException = 15, activeVectorMask = 0x1ff;
                const int periods = 20;
                const ulong periodNs = 1_000_000;
                var reload = bus.ReadDoubleWord(tickReload);
                Expect(clock.CoreClockFrequency == 120_000_000 && reload == 119_999,
                    $"Expected SysTick LOAD=119999 at 120 MHz, got {reload} at {clock.CoreClockFrequency} Hz");
                var sysTickVector = bus.ReadDoubleWord(bus.ReadDoubleWord(vtor) + sysTickException * sizeof(uint));
                Expect((sysTickVector & 1) != 0, "The active vector table points to a Thumb SysTick handler");
                var sysTickHandler = sysTickVector & ~1u;
                var entries = new List<(ulong Time, uint ActiveVector)>();
                cpu.AddHook(sysTickHandler, RecordSysTick);
                try
                {
                    RunFor(periods * periodNs);
                }
                finally
                {
                    cpu.RemoveHook(sysTickHandler, RecordSysTick);
                }

                Expect(entries.Count == periods, $"Expected {periods} SysTick entries while pTMR0 was gated, got {entries.Count}");
                for(var i = 0; i < entries.Count; i++)
                {
                    Expect(entries[i].ActiveVector == sysTickException,
                        $"SysTick entry {i} has ICSR.VECTACTIVE={entries[i].ActiveVector}");
                    if(i > 0)
                    {
                        var interval = entries[i].Time - entries[i - 1].Time;
                        Expect(interval == periodNs, $"SysTick entries {i - 1} and {i} were {interval} ns apart, expected {periodNs}");
                    }
                }

                void RecordSysTick(ICpuSupportingGdb _, ulong __)
                {
                    cpu.SyncTime();
                    entries.Add((machine.ClockSource.CurrentValue.Ticks, bus.ReadDoubleWord(icsr) & activeVectorMask));
                }
            }

            void CheckCadence(ulong period)
            {
                const int periods = 4;
                const ulong pollNs = 100_000;
                var first = ticks.Count;
                RunFor(periods * period);
                // The handler reads TIF again after its W1C store has released IRQ48.
                for(var elapsed = 0UL; elapsed < period && (timer.Channel0.IsSet || flagReads.Count < 2 * ticks.Count); elapsed += pollNs)
                {
                    RunFor(pollNs);
                }
                Expect(!assertedAt.HasValue && ticks.Count == first + periods,
                    $"Expected {periods} acknowledged pTMR0 ticks at period {period} ns, got {ticks.Count - first}");
                Expect(flagReads.Count == 2 * ticks.Count,
                    $"Expected two TIF reads per tick, got {flagReads.Count} reads for {ticks.Count} ticks");
                for(var i = first; i < ticks.Count; i++)
                {
                    var tick = ticks[i];
                    Expect(tick.FlagOnRise == 1 && tick.FlagOnFall == 0 && tick.HandlerEntries == 1,
                        $"Tick {i} sets TIF and one entry to the original IRQ48 handler acknowledges it");
                    Expect(tick.ClearedAt >= tick.AssertedAt && tick.ClearedAt - tick.AssertedAt < period,
                        $"The original IRQ48 handler acknowledges tick {i} within its period");
                    var before = flagReads[2 * i];
                    var after = flagReads[2 * i + 1];
                    Expect(before.Value == 1 && tick.AssertedAt < before.Time && before.Time < tick.ClearedAt
                        && after.Value == 0 && tick.ClearedAt < after.Time && after.Time < tick.AssertedAt + period,
                        $"Tick {i} IRQ48 rose at {tick.AssertedAt} ns and fell at {tick.ClearedAt} ns, TIF reads were {before} and {after}");
                    if(i > first)
                    {
                        var interval = tick.AssertedAt - ticks[i - 1].AssertedAt;
                        Expect(interval == period, $"Consecutive pTMR0 assertions are {period} ns apart, got {interval} ns");
                    }
                }
            }

            void RecordScheduler(ICpuSupportingGdb _, ulong __) => reachedScheduler = true;

            uint RecordRead(uint value, long offset)
            {
                if(offset == timerFlag && bus.TryGetTransactionInitiator(out var initiator) && ReferenceEquals(initiator, cpu))
                {
                    flagReads.Add((machine.ClockSource.CurrentValue.Ticks, value));
                }
                return value;
            }

            void RecordHandler(ICpuSupportingGdb _, ulong __)
            {
                totalHandlerEntries++;
                if(assertedAt.HasValue) handlerEntries++;
            }

            void RecordInterrupt(bool high)
            {
                var now = machine.ClockSource.CurrentValue.Ticks;
                if(high)
                {
                    assertedAt = now;
                    flagOnRise = timer.ReadDoubleWord(timerFlag);
                    handlerEntries = 0;
                }
                else if(assertedAt.HasValue)
                {
                    ticks.Add((assertedAt.Value, now, flagOnRise, timer.ReadDoubleWord(timerFlag), handlerEntries));
                    assertedAt = null;
                }
            }
        }

        private static void RunFor(ulong nanoseconds)
            => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(nanoseconds));

        private static void Expect(bool condition, string message)
        {
            if(!condition) throw new RecoverableException(message);
        }
    }
}
