using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Peripherals.IRQControllers;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuTRNGTests
    {
        public static void CheckYuntuTRNG(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var trng = (YuntuTRNG)machine["sysbus.trng"];
            CheckBusClock(bus, trng);
            CheckConfiguration(bus);
            CheckSuccessfulGeneration(bus, trng);
            CheckFailureInterrupts(bus, trng);
            CheckSoftwareResetMonobitLimit(bus, trng);
            CheckLongRunRetryPhase(bus, trng);
            CheckSystemClockDeepSleep(machine, trng);
            CheckClockSources(bus, trng);
            CheckClockOutput(machine, trng);
            CheckGuestEnableDeadline(machine, trng);
            CheckGuestBusGateFault(machine, trng);
            CheckFractionalPLLDeadline(bus, trng);
            CheckLongRetimedSampleWindow();
            Console.WriteLine("IPK TRNG checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuTRNGGuestEnableTiming(this IMachine machine)
            => CheckGuestWindowTiming(machine, readLast: false);

        public static void CheckYuntuTRNGGuestReadTiming(this IMachine machine)
            => CheckGuestWindowTiming(machine, readLast: true);

        private static void CheckGuestWindowTiming(IMachine machine, bool readLast)
        {
            Environment.ExitCode = 1;
            const uint entry = 0x20000100, observations = 0x20001000;
            const uint controlValue = Unlock | Enable | FrequencyError, delayClocks = 120;
            const int instructionsBeforeAccess = 42;
            const ulong expectedIRQDelay = instructionsBeforeAccess * 100 + 1000;
            var access = readLast ? "ENT7 read" : "CTRL enable";
            var instruction = readLast ? $"ldr r3, [r0, #{EntropyLast - Control}]" : "str r2, [r0]";
            var bus = machine.SystemBus;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            var trng = (YuntuTRNG)machine["sysbus.trng"];

            cpu.IsHalted = true;
            bus.WriteDoubleWord(IPCControl, BusClockEnable);
            if(readLast)
            {
                PrepareReadyBlock(bus, trng);
                bus.WriteDoubleWord(Control, controlValue);
                CheckIRQ(trng, false, "only the next frequency error can assert the line");
            }
            else
            {
                trng.Reset();
            }
            bus.WriteDoubleWord(SeedControl, (delayClocks << 16) | 1);
            bus.WriteDoubleWord(observations, 0);
            bus.WriteDoubleWord(observations + 4, 0);
            // The 120 MHz ring clocks one sample in 1 us. Its count fails the reset FRQMIN.
            cpu.PerformanceInMips = 10;
            cpu.AssembleBlock(entry, $@"
cpsid i
movw r0, #{Control & 0xffff}
movt r0, #{Control >> 16}
movw r1, #{observations & 0xffff}
movt r1, #{observations >> 16}
movw r2, #{controlValue}
.rept {instructionsBeforeAccess - 6}
nop
.endr
{instruction}
.rept 4
nop
.endr
str r2, [r1]
.rept 10
nop
.endr
str r2, [r1, #4]
wfi
b .");
            cpu.SP = 0x20003000;
            cpu.PC = entry | 1;

            ulong? start = null, asserted = null;
            uint beforeIRQ = 0, afterIRQ = uint.MaxValue;
            cpu.AddHook(entry, RecordEntry);
            trng.IRQ.AddStateChangedHook(RecordIRQ);
            try
            {
                cpu.IsHalted = false;
                cpu.TimeHandle.Enabled = true;
                RunFor(20_000);
            }
            finally
            {
                cpu.IsHalted = true;
                trng.IRQ.RemoveStateChangedHook(RecordIRQ);
                cpu.RemoveHook(entry, RecordEntry);
            }

            var delay = asserted - start;
            if(delay != expectedIRQDelay)
            {
                throw new RecoverableException($"TRNG frequency IRQ follows the guest {access}: expected {expectedIRQDelay} ns, got {delay} ns");
            }
            Equal(controlValue, beforeIRQ, "the first SRAM store precedes the frequency IRQ");
            Equal(0, afterIRQ, "the frequency IRQ precedes the second SRAM store");
            Equal(controlValue, bus.ReadDoubleWord(observations + 4), "the second SRAM store still completes");
            Equal(FrequencyValid | FrequencyError, bus.ReadDoubleWord(Status), "the sampled count fails the frequency window");
            Equal(delayClocks, bus.ReadDoubleWord(FrequencyCount), "FRQCNT reports the one-sample frequency count");
            Console.WriteLine($"TRNG frequency IRQ follows the guest {access} deadline");
            Environment.ExitCode = 0;

            void RecordEntry(ICpuSupportingGdb _, ulong __)
            {
                cpu.SyncTime();
                start ??= machine.ClockSource.CurrentValue.Ticks;
            }

            void RecordIRQ(bool level)
            {
                if(!level || asserted.HasValue) return;
                asserted = machine.ClockSource.CurrentValue.Ticks;
                beforeIRQ = bus.ReadDoubleWord(observations);
                afterIRQ = bus.ReadDoubleWord(observations + 4);
            }
        }

        private static void CheckBusClock(IBusController bus, YuntuTRNG trng)
        {
            Equal(0, bus.ReadDoubleWord(IPCControl), "IPC TRNG clock gate starts disabled");
            Equal(0, bus.ReadDoubleWord(Control), "Closed gate blocks TRNG register reads");
            bus.WriteDoubleWord(SeedControl, TestSeedControl);
            bus.WriteDoubleWord(Control, Unlock | Enable);
            bus.WriteDoubleWord(IPCControl, BusClockEnable);
            Equal(DefaultControl, bus.ReadDoubleWord(Control), "Closed gate blocked TRNG enable");
            Equal(DefaultSeedControl, bus.ReadDoubleWord(SeedControl), "Closed gate blocked SDCTL update");
            CheckIRQ(trng, false, "Opening the bus gate starts no TRNG work");
        }

        private static void CheckConfiguration(IBusController bus)
        {
            Equal(DefaultControl, bus.ReadDoubleWord(Control), "CTRL reset");
            Equal(DefaultSeedControl, bus.ReadDoubleWord(SeedControl), "SDCTL reset");
            Equal(DefaultFrequencyMin, bus.ReadDoubleWord(FrequencyMin), "FRQMIN reset");
            Equal(DefaultFrequencyMax, bus.ReadDoubleWord(FrequencyMax), "FRQMAX reset");
            Equal(0, bus.ReadDoubleWord(Status), "STAT reset");
            Equal(0, bus.ReadDoubleWord(EntropyLast), "ENT7 before the first block");
            Equal(0, bus.ReadDoubleWord(Status), "Invalid ENT7 read leaves the generator idle");

            bus.WriteDoubleWord(Control, DefaultControl & ~Unlock);
            bus.WriteDoubleWord(SeedControl, TestSeedControl);
            bus.WriteDoubleWord(FrequencyMin, 1);
            bus.WriteDoubleWord(FrequencyMax, 2);
            bus.WriteDoubleWord(Control, SoftwareReset | ClockOutput);
            Equal(DefaultControl & ~Unlock | ClockOutput, bus.ReadDoubleWord(Control),
                "Locked CTRL shields protected fields and SWR");
            Equal(DefaultSeedControl, bus.ReadDoubleWord(SeedControl), "Locked SDCTL");
            Equal(DefaultFrequencyMin, bus.ReadDoubleWord(FrequencyMin), "Locked FRQMIN");
            Equal(DefaultFrequencyMax, bus.ReadDoubleWord(FrequencyMax), "Locked FRQMAX");

            bus.WriteDoubleWord(Control, Unlock | ClockOutput | ForceSystemClock | (3u << 2));
            bus.WriteDoubleWord(SeedControl, TestSeedControl);
            bus.WriteDoubleWord(FrequencyMin, 1601);
            bus.WriteDoubleWord(FrequencyMax, 25599);
            Equal(TestSeedControl, bus.ReadDoubleWord(SeedControl), "Unlocked SDCTL");
            bus.WriteDoubleWord(Control, SoftwareReset | Unlock | ClockOutput);
            Equal(DefaultControl, bus.ReadDoubleWord(Control), "SWR restores protected fields and clears CLK_OUT");
            Equal(TestSeedControl & 0xffff0000 | DefaultSeedControl & 0xffff,
                bus.ReadDoubleWord(SeedControl), "SWR restores SAMP_SIZE and retains ENT_DLY");
            Equal(1601, bus.ReadDoubleWord(FrequencyMin), "SWR retains FRQMIN");
            Equal(25599, bus.ReadDoubleWord(FrequencyMax), "SWR retains FRQMAX");
        }

        private static uint PrepareReadyBlock(IBusController bus, YuntuTRNG trng)
        {
            trng.Reset();
            bus.WriteDoubleWord(SeedControl, TestSeedControl);
            // With 256 samples, the widest monobit window admits every count. The run test
            // can reject only the two constant streams, and the hardware retry covers both.
            bus.WriteDoubleWord(MonobitLimit, FullMonobitWindow);
            const uint configuration = Unlock | Enable | (1u << 24) | (255u << 16);
            bus.WriteDoubleWord(Control, configuration | EntropyValid);
            Equal(Busy, bus.ReadDoubleWord(Status), "TRNG enable starts a generation");
            Equal(0, bus.ReadDoubleWord(EntropyFirst), "ENT data during generation");
            RunFor(AttemptTimeNs - 1);
            Equal(Busy, bus.ReadDoubleWord(Status), "Generator is busy just before the sample window ends");
            CheckIRQ(trng, false, "IRQ before entropy is available");
            RunFor(1);
            if(bus.ReadDoubleWord(Status) == (Busy | FrequencyValid))
            {
                RunFor(AttemptTimeNs); // A constant first stream uses the configured retry.
            }
            Equal(FrequencyValid | EntropyValid, bus.ReadDoubleWord(Status), "Completed entropy block status");
            Equal(SampleDelay, bus.ReadDoubleWord(FrequencyCount), "Completed frequency measurement");
            CheckIRQ(trng, true, "Entropy availability raises the TRNG line");
            Equal(NVICBit, bus.ReadDoubleWord(NVICPending) & NVICBit, "TRNG reaches NVIC IRQ 156");
            return configuration;
        }

        private static void CheckSuccessfulGeneration(IBusController bus, YuntuTRNG trng)
        {
            var configuration = PrepareReadyBlock(bus, trng);
            var first = bus.ReadDoubleWord(EntropyFirst);
            CheckReadOnlyResults(bus, trng, first);

            bus.WriteDoubleWord(Control, configuration);
            CheckIRQ(trng, false, "ENT_VAL_IE masks the line with a block pending");
            Equal(FrequencyValid | EntropyValid, bus.ReadDoubleWord(Status), "IRQ mask preserves the block");
            bus.WriteDoubleWord(Control, configuration | EntropyValid);
            CheckIRQ(trng, true, "Removing the IRQ mask republishes the pending line");
            Equal(first, bus.ReadDoubleWord(EntropyFirst), "ENT0 read is stable");
            for(var offset = EntropyFirst + 4; offset < EntropyLast; offset += 4)
            {
                bus.ReadDoubleWord(offset);
            }
            Equal(FrequencyValid | EntropyValid, bus.ReadDoubleWord(Status), "ENT0 through ENT6 preserve the block");
            bus.WriteDoubleWord(IPCControl, 0);
            Equal(0, bus.ReadDoubleWord(EntropyLast), "Closed gate blocks access to ENT7");
            bus.WriteDoubleWord(IPCControl, BusClockEnable);
            Equal(FrequencyValid | EntropyValid, bus.ReadDoubleWord(Status), "Closed-gate ENT7 read leaves the block pending");
            Equal(first, bus.ReadDoubleWord(EntropyFirst), "Reopening the gate retains the same entropy");
            bus.ReadDoubleWord(EntropyLast);
            Equal(Busy, bus.ReadDoubleWord(Status), "ENT7 consumes the block and starts the next one");
            Equal(0, bus.ReadDoubleWord(EntropyFirst), "Prior entropy disappears after ENT7");
            CheckIRQ(trng, false, "ENT7 lowers the entropy-valid line");

            bus.WriteDoubleWord(Control, configuration & ~Enable);
            RunFor(2 * AttemptTimeNs);
            Equal(0, bus.ReadDoubleWord(Status), "Disabling discards the generation in progress");
            CheckIRQ(trng, false, "Disabled generator does not signal stale completion");
        }

        private static void CheckReadOnlyResults(IBusController bus, YuntuTRNG trng, uint firstEntropyWord)
        {
            var monobitCount = bus.ReadDoubleWord(MonobitCount);
            bus.WriteDoubleWord(FrequencyCount, SampleDelay + 1);
            bus.WriteDoubleWord(MonobitCount, monobitCount ^ 1);
            bus.WriteDoubleWord(EntropyFirst, ~firstEntropyWord);
            bus.WriteDoubleWord(EntropyLast, uint.MaxValue);

            Equal(SampleDelay, bus.ReadDoubleWord(FrequencyCount), "FRQCNT ignores writes after generation");
            Equal(monobitCount, bus.ReadDoubleWord(MonobitCount), "SCMC ignores writes after generation");
            Equal(firstEntropyWord, bus.ReadDoubleWord(EntropyFirst), "ENT0 ignores writes to a valid block");
            Equal(FrequencyValid | EntropyValid, bus.ReadDoubleWord(Status), "Writing ENT7 leaves the entropy block pending");
            CheckIRQ(trng, true, "Writing ENT7 leaves the entropy-valid IRQ asserted");
        }

        private static void CheckFailureInterrupts(IBusController bus, YuntuTRNG trng)
        {
            trng.Reset();
            bus.WriteDoubleWord(SeedControl, TestSeedControl);
            bus.WriteDoubleWord(FrequencyMax, SampleDelay - 1);
            bus.WriteDoubleWord(Control, Unlock | Enable | FrequencyError);
            RunFor(AttemptTimeNs);
            Equal(FrequencyValid | FrequencyError, bus.ReadDoubleWord(Status), "Frequency outside the programmed window");
            Equal(0, bus.ReadDoubleWord(EntropyLast), "Entropy stays invalid on a frequency failure");
            Equal(FrequencyValid | FrequencyError, bus.ReadDoubleWord(Status), "Invalid ENT7 does not rearm");
            CheckIRQ(trng, true, "Frequency error line");

            trng.Reset();
            bus.WriteDoubleWord(SeedControl, TestSeedControl);
            bus.WriteDoubleWord(MonobitLimit, 0); // No count meets two strict bounds of zero.
            bus.WriteDoubleWord(Control, Unlock | Enable | HardwareError | (2u << 24) | (255u << 16));
            for(var attempt = 1; attempt <= 2; attempt++)
            {
                RunFor(AttemptTimeNs);
                Equal(Busy | FrequencyValid, bus.ReadDoubleWord(Status), $"Statistical retry {attempt} stays busy");
                CheckIRQ(trng, false, $"Statistical retry {attempt} defers HW_ERR");
            }
            RunFor(AttemptTimeNs - 1);
            Equal(Busy | FrequencyValid, bus.ReadDoubleWord(Status), "Last statistical attempt is still pending");
            RunFor(1);
            Equal(FrequencyValid | HardwareError, bus.ReadDoubleWord(Status), "Third statistical failure exhausts two retries");
            CheckIRQ(trng, true, "Exhausted retries assert the hardware-error line");
            bus.WriteDoubleWord(Status, 0);
            Equal(FrequencyValid | HardwareError, bus.ReadDoubleWord(Status), "STAT error fields are read-only");
            trng.Reset();
            Equal(0, bus.ReadDoubleWord(Status), "Reset clears the error");
            CheckIRQ(trng, false, "Reset lowers the error line");
        }

        private static void CheckSoftwareResetMonobitLimit(IBusController bus, YuntuTRNG trng)
        {
            const uint defaultMonobitMaximum = 0x568, samples = 256;
            trng.Reset();
            bus.WriteDoubleWord(MonobitLimit, 0);
            bus.WriteDoubleWord(Control, Unlock | SoftwareReset);
            Equal(0, bus.ReadDoubleWord(MonobitLimit), "SCML fields are write-only");
            bus.WriteDoubleWord(SeedControl, (SampleDelay << 16) | samples);
            bus.WriteDoubleWord(Control, Unlock | Enable | HardwareError);
            RunFor(AttemptTimeNs);

            Equal(FrequencyValid | HardwareError, bus.ReadDoubleWord(Status), "The default window rejects at most 256 ones");
            var count = bus.ReadDoubleWord(MonobitCount);
            Equal(1, count >= defaultMonobitMaximum - samples && count <= defaultMonobitMaximum ? 1u : 0u,
                "SCMC counts down from the monobit maximum restored by SWR");
        }

        private static void CheckLongRunRetryPhase(IBusController bus, YuntuTRNG trng)
        {
            const uint delay = 1877;
            const uint longestAllowedRun = 0;
            const ulong finalDeadline = 15_016_000; // Three windows of 480512 cycles at 96 MHz.
            trng.Reset();
            bus.WriteDoubleWord(SeedControl, (delay << 16) | 256);
            bus.WriteDoubleWord(MonobitLimit, FullMonobitWindow);
            // Every stream of 256 samples passes SCML and contains a run longer than LRUN_MAX=0.
            bus.WriteDoubleWord(Control, Unlock | Enable | ForceSystemClock | HardwareError | (2u << 24) | (longestAllowedRun << 16));
            RunFor(finalDeadline - 1);
            Equal(Busy | FrequencyValid, bus.ReadDoubleWord(Status), "Before the final fractional retry deadline");
            CheckIRQ(trng, false, "No hardware-error IRQ before the last sample window ends");
            RunFor(1);
            Equal(FrequencyValid | HardwareError, bus.ReadDoubleWord(Status), "Three long-run failures exhaust the configured retries");
            CheckIRQ(trng, true, "Hardware-error IRQ at the exact final deadline");
            Equal(0, bus.ReadDoubleWord(EntropyLast), "Long-run failures leave no entropy block");
        }

        private static void CheckSystemClockDeepSleep(IMachine machine, YuntuTRNG trng)
        {
            const ulong clockStatus = SystemClockSource + 8;
            const uint fircValid = 1 << 2, sourceMask = 3, delayClocks = 120;
            var bus = machine.SystemBus;
            var pcu = (YuntuPowerController)machine["sysbus.pcu"];
            trng.Reset();
            Equal(fircValid, bus.ReadDoubleWord(clockStatus) & (fircValid | sourceMask), "FIRC supplies SYS_CLK");
            // At 96 MHz the sample reaches the reset FRQMIN check after 1250 ns of running FIRC.
            bus.WriteDoubleWord(SeedControl, (delayClocks << 16) | 1);
            bus.WriteDoubleWord(Control, Unlock | Enable | ForceSystemClock);
            RunFor(501);
            Equal(Busy, bus.ReadDoubleWord(Status), "FOR_SCLK sample is in progress before DeepSleep");
            pcu.OnGPIO(0, true);
            Equal(0, bus.ReadDoubleWord(clockStatus) & fircValid, "FIRC stops in DeepSleep");
            RunFor(2_000);
            pcu.OnGPIO(0, false);
            Equal(fircValid, bus.ReadDoubleWord(clockStatus) & (fircValid | sourceMask), "FIRC resumes at wake");
            Equal(Busy, bus.ReadDoubleWord(Status), "FOR_SCLK sample stayed busy past its original deadline");
            RunFor(748);
            Equal(Busy, bus.ReadDoubleWord(Status), "FOR_SCLK sample is busy after 1249 active ns");
            RunFor(1);
            Equal(FrequencyValid | FrequencyError, bus.ReadDoubleWord(Status), "FOR_SCLK sample ends after 1250 active ns");
        }

        private static void CheckClockSources(IBusController bus, YuntuTRNG trng)
        {
            // A deterministic frequency failure marks the end of each sample window.
            const uint divideRingByEight = 3u << 2;
            const uint configuration = Unlock | Enable | divideRingByEight;
            const ulong fxoscControl = 0x4007c018;
            trng.Reset();
            bus.WriteDoubleWord(SeedControl, TestSeedControl);
            bus.WriteDoubleWord(FrequencyMax, SampleDelay - 1);
            bus.WriteDoubleWord(Control, configuration);
            RunFor(8 * AttemptTimeNs - 1);
            Equal(Busy, bus.ReadDoubleWord(Status), "OSC_DIV divides the ring clock");
            RunFor(1);
            Equal(FrequencyValid | FrequencyError, bus.ReadDoubleWord(Status), "Divided ring-clock window ends");

            bus.WriteDoubleWord(fxoscControl, 0x1811);
            RunFor(500_000);
            trng.Reset();
            bus.WriteDoubleWord(SeedControl, TestSeedControl);
            bus.WriteDoubleWord(FrequencyMax, SampleDelay - 1);
            bus.WriteDoubleWord(Control, configuration | ForceSystemClock | FrequencyError);
            // FIRC has supplied 192,000.48 of the 480,000 cycles in the sample window.
            RunFor(2_000_005);
            Equal(Busy, bus.ReadDoubleWord(Status), "Forced system-clock window is in progress");
            bus.WriteDoubleWord(SystemClockSource, 2); // Select 16 MHz FXOSC.
            RunFor(17_999_969);
            Equal(Busy, bus.ReadDoubleWord(Status), "The remaining 287,999.52 FXOSC cycles have not elapsed");
            CheckIRQ(trng, false, "The frequency IRQ remains low before the retimed deadline");
            RunFor(1);
            Equal(FrequencyValid | FrequencyError, bus.ReadDoubleWord(Status),
                "Forced system clock preserves the elapsed fractional cycle and bypasses OSC_DIV");
            CheckIRQ(trng, true, "The retimed window asserts the frequency IRQ at its deadline");
        }

        private static void CheckFractionalPLLDeadline(IBusController bus, YuntuTRNG trng)
        {
            const ulong clockStatus = 0x4007c008, pllControl = 0x4007c020;
            const uint pllSelected = 1, pllLocked = 1u << 5, fircFractionalPll = 0x000f0610;
            const ulong deadline = 4_375_000; // 480,000 sample clocks at 768,000,000/7 Hz.

            trng.Reset();
            bus.WriteDoubleWord(SystemClockSource, 0); // Enable FIRC after the preceding FXOSC check.
            RunFor(3_000);
            bus.WriteDoubleWord(pllControl, fircFractionalPll);
            bus.WriteDoubleWord(SystemClockSource, pllSelected);
            RunFor(373_334);
            Equal(pllLocked | pllSelected, bus.ReadDoubleWord(clockStatus) & (pllLocked | 3u),
                "the FIRC-derived fractional PLL drives the system clock");

            bus.WriteDoubleWord(SeedControl, TestSeedControl);
            bus.WriteDoubleWord(FrequencyMax, SampleDelay - 1);
            bus.WriteDoubleWord(Control, Unlock | Enable | ForceSystemClock | FrequencyError);
            RunFor(deadline - 1);
            Equal(Busy, bus.ReadDoubleWord(Status), "fractional PLL sample window is still busy one ns before its deadline");
            CheckIRQ(trng, false, "frequency IRQ stays low before the fractional PLL sample window ends");
            RunFor(1);
            Equal(FrequencyValid | FrequencyError, bus.ReadDoubleWord(Status), "fractional PLL sample window ends at 4375000 ns");
            CheckIRQ(trng, true, "fractional PLL sample window asserts its frequency IRQ at the deadline");

            trng.Reset();
            bus.WriteDoubleWord(pllControl, fircFractionalPll | 1); // Keep the PLL locked while FIRC drives SYS_CLK.
            bus.WriteDoubleWord(SystemClockSource, 0);
            bus.WriteDoubleWord(SeedControl, TestSeedControl);
            bus.WriteDoubleWord(FrequencyMax, SampleDelay - 1);
            bus.WriteDoubleWord(Control, Unlock | Enable | ForceSystemClock | FrequencyError);
            RunFor(2_000_005); // 192,000.48 FIRC cycles have elapsed.
            bus.WriteDoubleWord(SystemClockSource, pllSelected);
            Equal(pllLocked | pllSelected, bus.ReadDoubleWord(clockStatus) & (pllLocked | 3u),
                "the active sample window switches immediately to the locked fractional PLL");
            RunFor(2_624_995);
            CheckIRQ(trng, false, "the retimed sample window is still pending at 2624995 ns");
            RunFor(1);
            Equal(FrequencyValid | FrequencyError, bus.ReadDoubleWord(Status), "the remaining 287999.52 cycles take 2624996 ns");
            CheckIRQ(trng, true, "the retimed window preserves the fractional elapsed cycles");
        }

        private static void CheckLongRetimedSampleWindow()
        {
            const long clockSource = 0, clockStatus = 8, pllControl = 0x20;
            const int trngClockIndex = 102;
            const uint pllSelected = 1, pllLocked = 1u << 5;
            const ulong deadline = 39_368_804_062;

            // Drive the real clock source directly so this window needs no guest CPU or periodic ticking devices.
            using var machine = new Machine();
            var clock = (BaseClockSource)machine.ClockSource;
            var nvic = new YuntuNVIC(machine, 48_000_000);
            var scu = new YuntuSystemClock(machine, 16_000_000, nvic);
            var ipc = new YuntuIPC(machine, scu);
            var trng = new YuntuTRNG(machine, scu, ipc, trngClockIndex, 120_000_000);

            scu.WriteDoubleWord(pllControl, 0x000f0611); // FIRC × 16 / (2 × 7), explicitly enabled.
            scu.WriteDoubleWord(clockSource, pllSelected);
            clock.Advance(TimeInterval.FromNanoseconds(373_334), immediately: true);
            Equal(pllLocked | pllSelected, scu.ReadDoubleWord(clockStatus) & (pllLocked | 3u), "the first PLL ratio is active");

            ipc.WriteDoubleWord(trngClockIndex * 4, BusClockEnable);
            trng.WriteDoubleWord((long)(SeedControl - Control), uint.MaxValue);
            trng.WriteDoubleWord(0, Unlock | Enable | ForceSystemClock | FrequencyError);
            clock.Advance(TimeInterval.FromNanoseconds(1), immediately: true);

            scu.WriteDoubleWord(clockSource, 0); // FIRC at 96 MHz while the second PLL configuration locks.
            scu.WriteDoubleWord(pllControl, 0x00180a11); // FIRC × 25 / (2 × 11).
            clock.Advance(TimeInterval.FromNanoseconds(600_000), immediately: true);
            Equal(pllLocked, scu.ReadDoubleWord(clockStatus) & (pllLocked | 3u), "the second PLL ratio is ready with FIRC selected");
            scu.WriteDoubleWord(clockSource, pllSelected);
            Equal(pllLocked | pllSelected, scu.ReadDoubleWord(clockStatus) & (pllLocked | 3u), "the second PLL ratio is active");

            // Of the 65535² sample clocks, 1 ns at 768 MHz / 7 and 600000 ns at 96 MHz have elapsed.
            // The remaining clocks at 1200 MHz / 11 take 39368804061.494... ns. BaseClockSource
            // may advertise the floored tick for a long deadline before advancing to the final tick.
            var nearestLimit = clock.NearestLimitIn.Ticks;
            if(nearestLimit < deadline - 1 || nearestLimit > deadline)
            {
                throw new RecoverableException($"retimed TRNG clock limit: expected {deadline - 1} or {deadline} ns, got {nearestLimit} ns");
            }

            clock.Advance(TimeInterval.FromNanoseconds(deadline - 1), immediately: true);
            Equal(Busy, trng.ReadDoubleWord((long)(Status - Control)), "the maximum retimed sample window is still busy one ns before its deadline");
            CheckIRQ(trng, false, "frequency IRQ remains low before the maximum sample window ends");
            clock.Advance(TimeInterval.FromNanoseconds(1), immediately: true);
            Equal(FrequencyValid | FrequencyError, trng.ReadDoubleWord((long)(Status - Control)), "the maximum retimed sample window ends at its deadline");
            Equal(65535, trng.ReadDoubleWord((long)(FrequencyCount - Control)), "the maximum sample delay fails the frequency limit deterministically");
            CheckIRQ(trng, true, "the maximum retimed sample window asserts its frequency IRQ at its deadline");
        }

        private static void CheckClockOutput(IMachine machine, YuntuTRNG trng)
        {
            var bus = machine.SystemBus;
            var portB = (YuntuGPIO)machine["sysbus.gpiob"];
            var portE = (YuntuGPIO)machine["sysbus.gpioe"];

            void CheckPins(uint pb5, uint pe10, string description)
            {
                Equal(pb5, portB.IsDrivingHigh(5) ? 1u : 0u, $"{description} PB5");
                Equal(pe10, portE.IsDrivingHigh(10) ? 1u : 0u, $"{description} PE10");
            }

            trng.Reset();
            bus.WriteDoubleWord(PinControlB5, 0x500);
            bus.WriteDoubleWord(PinControlE10, 0x200);
            bus.WriteDoubleWord(SCUClockOutput, 0x606); // SCU divides the TRNG test clock by six.
            RunFor(1000);
            CheckPins(0, 0, "CLK_OUT disabled");
            bus.WriteDoubleWord(Control, Unlock | ClockOutput | ForceSystemClock | (3u << 2));
            // The test output uses ring/10/6, independent of the sampling clock selection.
            RunFor(249);
            CheckPins(0, 0, "Before the first TRNG divided clock edge");
            RunFor(1);
            CheckPins(1, 1, "First TRNG divided clock edge");
            Equal(0, bus.ReadDoubleWord(Status), "Test clock with entropy generation disabled");
            bus.WriteDoubleWord(PinControlB5, 0x100);
            CheckPins(0, 1, "Remuxing PB5 releases that pin");
            RunFor(250);
            CheckPins(0, 0, "Second TRNG divided clock edge");
            RunFor(250);
            CheckPins(0, 1, "Third TRNG divided clock edge");
            bus.WriteDoubleWord(Control, Unlock | SoftwareReset);
            CheckPins(0, 0, "SWR releases the TRNG clock output");
            RunFor(250);
            CheckPins(0, 0, "No pending output edge survives SWR");
        }

        private static void CheckGuestEnableDeadline(IMachine machine, YuntuTRNG trng)
        {
            const uint code = 0x20000100, results = 0x20001000;
            const uint controlValue = Unlock | Enable | FrequencyError;
            const ulong nvicClearPending = NVICPending + 0x80;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            trng.Reset();
            bus.WriteDoubleWord(SeedControl, (120u << 16) | 1); // One microsecond at the model's ring clock.
            bus.WriteDoubleWord(nvicClearPending, NVICBit);
            bus.WriteDoubleWord(results, uint.MaxValue);
            bus.WriteDoubleWord(results + 4, uint.MaxValue);
            cpu.PerformanceInMips = 120;
            // A self-branch becomes WFI on stock TLib and would leave the following guest test asleep.
            cpu.AssembleBlock(code, $@"
                movw r0, #{Control & 0xffff}
                movt r0, #{Control >> 16}
                movw r1, #{results & 0xffff}
                movt r1, #{results >> 16}
                movw r2, #{NVICPending & 0xffff}
                movt r2, #{NVICPending >> 16}
                movw r3, #{controlValue}
                .rept 240
                nop
                .endr
                str r3, [r0]
                ldr r3, [r2]
                str r3, [r1]
                .rept 180
                nop
                .endr
                ldr r3, [r2]
                str r3, [r1, #4]
            1:  nop
                b 1b");
            cpu.SP = 0x20003000;
            cpu.PC = code | 1;
            cpu.IsHalted = false;
            try
            {
                RunFor(10_000);
            }
            finally
            {
                cpu.IsHalted = true;
            }
            Equal(0, bus.ReadDoubleWord(results) & NVICBit, "The guest starts a fresh window at the enable write");
            Equal(NVICBit, bus.ReadDoubleWord(results + 4) & NVICBit, "The guest sees the completed frequency measurement without polling TRNG");
            Equal(FrequencyValid | FrequencyError, bus.ReadDoubleWord(Status), "The window ends with the expected frequency error");
        }

        private static void CheckGuestBusGateFault(IMachine machine, YuntuTRNG trng)
        {
            const uint vectors = 0x20002000, code = 0x20000400, handler = 0x20000500, results = 0x20001000;
            const uint preservedRegister = 0x6a91, hardFault = 3;
            const uint preciseBusFault = 0x8200, forcedHardFault = 1u << 30;
            const ulong handlerControl = 0xe000ed24, faultStatus = 0xe000ed28, hardFaultStatus = 0xe000ed2c;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];

            trng.Reset();
            bus.WriteDoubleWord(IPCControl, 0);
            bus.WriteDoubleWord(handlerControl, 0);
            bus.WriteDoubleWord(faultStatus, preciseBusFault);
            bus.WriteDoubleWord(hardFaultStatus, forcedHardFault);
            for(var offset = 0u; offset < 6 * sizeof(uint); offset += sizeof(uint))
            {
                bus.WriteDoubleWord(results + offset, 0);
            }
            bus.WriteDoubleWord(vectors + hardFault * sizeof(uint), handler | 1);
            cpu.AssembleBlock(code, $@"
                ldr r0, ={Control}
                ldr r2, ={results}
                movw r1, #{preservedRegister}
                ldr.n r1, [r0]
                str r1, [r2]
                ldr r3, ={IPCControl}
                movs r1, #{BusClockEnable}
                str r1, [r3]
                ldr r1, [r0]
                str r1, [r2, #4]
                b .");
            cpu.AssembleBlock(handler, $@"
                ldr r0, ={results + 8}
                mrs r1, ipsr
                str r1, [r0]
                ldr r2, ={faultStatus}
                ldr r1, [r2]
                str r1, [r0, #4]
                ldr r1, [r2, #4]
                str r1, [r0, #8]
                ldr r1, [r2, #16]
                str r1, [r0, #12]
                ldr r1, [sp, #24]
                adds r1, #2
                str r1, [sp, #24]
                bx lr");
            cpu.VectorTableOffset = vectors;
            cpu.SP = 0x20003000;
            cpu.PC = code | 1;
            cpu.IsHalted = false;
            try
            {
                RunFor(1_000_000);
            }
            finally
            {
                cpu.IsHalted = true;
            }

            Equal(hardFault, bus.ReadDoubleWord(results + 8), "a CPU read with the TRNG bus gate closed enters HardFault");
            Equal(preciseBusFault, bus.ReadDoubleWord(results + 12) & 0xff00, "the closed gate produces a precise bus fault");
            Equal(forcedHardFault, bus.ReadDoubleWord(results + 16) & forcedHardFault, "the bus fault escalates with BUSFAULTENA clear");
            Equal((uint)Control, bus.ReadDoubleWord(results + 20), "BFAR reports the inaccessible TRNG register");
            Equal(preservedRegister, bus.ReadDoubleWord(results), "returning from the fault preserves the denied load destination");
            Equal(DefaultControl, bus.ReadDoubleWord(results + 4), "the guest reads CTRL after opening IPC102");
        }

        private static void CheckIRQ(YuntuTRNG trng, bool expected, string description)
            => Equal(expected ? 1u : 0u, trng.IRQ.IsSet ? 1u : 0u, description);

        private static void Equal(uint expected, uint actual, string description)
        {
            if(expected != actual)
            {
                throw new RecoverableException($"{description}: expected 0x{expected:x}, got 0x{actual:x}");
            }
        }

        private static void RunFor(ulong nanoseconds)
            => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(nanoseconds));

        private const ulong Control = 0x40066000, Status = Control + 4, SeedControl = Control + 8;
        private const ulong FrequencyMin = Control + 0xc, FrequencyMax = Control + 0x10;
        private const ulong FrequencyCount = Control + 0x14, MonobitLimit = Control + 0x18, MonobitCount = Control + 0x1c;
        private const ulong EntropyFirst = Control + 0x40, EntropyLast = Control + 0x5c;
        private const ulong SystemClockSource = 0x4007c000;
        private const ulong SCUClockOutput = 0x4007c02c;
        private const ulong PinControlB5 = 0x40013014, PinControlE10 = 0x40016028;
        private const ulong IPCControl = 0x4007d198;
        private const ulong NVICPending = 0xe000e200 + 4 * (156 / 32);
        private const uint NVICBit = 1u << (156 % 32);
        private const uint BusClockEnable = 1;
        private const uint DefaultControl = 0x01220020, DefaultSeedControl = 0x0c8009c4;
        private const uint DefaultFrequencyMin = 0x640, DefaultFrequencyMax = 0x6400;
        private const uint SoftwareReset = 1, Enable = 2, ClockOutput = 1 << 4, Unlock = 1 << 5, ForceSystemClock = 1 << 7;
        private const uint FrequencyValid = 1 << 1, Busy = 1 << 5;
        private const uint HardwareError = 1 << 8, EntropyValid = 1 << 9, FrequencyError = 1 << 10;
        private const uint SampleDelay = 1875, TestSeedControl = (SampleDelay << 16) | 256;
        private const uint FullMonobitWindow = (258u << 16) | 257; // -1 < count < 257.
        private const ulong AttemptTimeNs = 4000000; // 256 samples × 1875 clocks at the platform's 120 MHz.
    }
}
