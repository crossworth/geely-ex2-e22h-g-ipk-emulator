using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Peripherals.IRQControllers;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuDebugTimerTests
    {
        public static void CheckYuntuDebugTimerHalt(this IMachine machine)
            => Check(machine, fixture => fixture.CheckDebugHalt(), "Timer debug checks passed");

        public static void CheckYuntuWDGClockPhase(this IMachine machine)
            => Check(machine, fixture => fixture.CheckWatchdogClockPhase(),
                "WDG0 retains its clock phase when CR changes without changing CLKSRC");

        public static void CheckYuntuWDGGuestTiming(this IMachine machine)
            => Check(machine, fixture => fixture.CheckWatchdogGuestTiming(),
                "WDG0 starts and services its countdown at the guest write time");

        public static void CheckYuntuWDGGuestStoreMultiple(this IMachine machine)
            => Check(machine, fixture => fixture.CheckWatchdogGuestStoreMultiple(),
                "WDG0 guest STMIA services the watchdog and writes CR exactly once");

        public static void CheckYuntuWDGConfigurationLocks(this IMachine machine)
            => Check(machine, fixture => fixture.CheckWatchdogConfigurationLocks(),
                "WDG0 soft unlock preserves the hard lock and configuration");

        public static void CheckYuntuWDGRefreshWindow(this IMachine machine)
            => Check(machine, fixture => fixture.CheckWatchdogRefreshWindow(),
                "WDG0 requires both refresh keys inside the service window");

        public static void CheckYuntuWDGInvalidAPBAccess(this IMachine machine)
            => Check(machine, fixture => fixture.CheckWatchdogInvalidAPBAccess(),
                "WDG0 honors RIA for invalid APB accesses");

        public static void CheckYuntuWDGFullWidthCounter(this IMachine machine)
            => Check(machine, fixture => fixture.CheckWatchdogFullWidthCounter(),
                "WDG0 counts and reloads across the full TOVR width");

        public static void CheckYuntuWDGQueuedTimeoutAfterService(this IMachine machine)
            => Check(machine, fixture =>
            {
                fixture.CheckWatchdogQueuedTimeout(resetAtDeadline: false);
                fixture.CheckWatchdogQueuedTimeout(resetAtDeadline: true);
            }, "WDG0 service cancels a timeout queued for the old countdown");

        public static void CheckYuntuWDGOscillator(this IMachine machine)
            => Check(machine, fixture =>
            {
                fixture.CheckWatchdogOscillator();
                fixture.CheckWatchdogTwoStagePhase();
            }, "WDG0 follows selected SCU oscillator availability");

        public static void CheckYuntuPTMRReloadPhase(this IMachine machine)
            => Check(machine, fixture => fixture.CheckPeriodicReload(), "pTMR periodic reload phase verified");

        public static void CheckYuntuPTMRGuestGateFault(this IMachine machine)
            => Check(machine, fixture => fixture.CheckPeriodicGuestGateFault(),
                "pTMR0 guest access faults with IPC90 closed and succeeds after reopening");

        public static void CheckYuntuPTMRGuestFirstIRQ(this IMachine machine)
            => Check(machine, fixture => fixture.CheckPeriodicGuestFirstIRQ(),
                "pTMR0 first interrupt follows the guest enable instruction");

        public static void CheckYuntuPTMRGuestChannelFirstIRQ(this IMachine machine)
            => Check(machine, fixture => fixture.CheckPeriodicGuestFirstIRQ(enableChannel: true),
                "pTMR0 first interrupt follows the guest channel enable instruction");

        public static void CheckYuntuPTMRGuestCurrentValue(this IMachine machine)
            => Check(machine, fixture => fixture.CheckPeriodicGuestCurrentValue(),
                "pTMR0 TCV reads reflect both in-block instruction times");

        public static void CheckYuntuPTMRGuestCurrentValueWrite(this IMachine machine)
            => Check(machine, fixture => fixture.CheckPeriodicGuestCurrentValueWrite(),
                "pTMR0 TCV writes change the deadline at the guest instruction");

        public static void CheckYuntuPTMRGuestReloadTiming(this IMachine machine)
            => Check(machine, fixture => fixture.CheckPeriodicGuestReloadTiming(),
                "pTMR0 latches TSV at expiry and exposes TIF at the guest instruction");

        public static void CheckYuntuHighRateTimerReload(this IMachine machine)
            => Check(machine, fixture => fixture.CheckHighRateTimerReload(),
                "A fast timer clock preserves complete and fractional cycles across periodic reloads");

        public static void CheckYuntuPTMRReset(this IMachine machine)
            => Check(machine, fixture => fixture.CheckPeriodicReset(), "pTMR IPC reset and trigger recovery verified");

        public static void CheckYuntuPTMRResetOnTrigger(this IMachine machine)
            => Check(machine, fixture => fixture.CheckPeriodicResetOnTrigger(),
                "pTMR IPC reset retires the expired trigger before the new timer run");

        public static void CheckYuntuPTMRQueuedTimeoutAfterReset(this IMachine machine)
            => Check(machine, fixture =>
            {
                fixture.CheckPeriodicQueuedTimeout(PeriodicRearm.IPCReset);
                fixture.CheckPeriodicQueuedTimeout(PeriodicRearm.ModuleEnable);
                fixture.CheckPeriodicQueuedTimeout(PeriodicRearm.CurrentValueWrite);
            },
                "pTMR drops an obsolete timeout queued across IPC reset");

        public static void CheckYuntuPTMRQueuedTimeoutAfterGate(this IMachine machine)
            => Check(machine, fixture =>
            {
                fixture.CheckPeriodicQueuedTimeoutAfterGate(PeriodicRearm.None);
                fixture.CheckPeriodicQueuedTimeoutAfterGate(PeriodicRearm.CurrentValueWrite);
                fixture.CheckPeriodicQueuedTimeoutAfterGate(PeriodicRearm.IPCReset);
            }, "pTMR delivers a queued timeout once when IPC90 reopens");

        public static void CheckYuntuPTMRTimeoutBeforeTrigger(this IMachine machine)
            => Check(machine, fixture => fixture.CheckPeriodicTimeoutBeforeTrigger(),
                "pTMR latches timeout and chain state before publishing the trigger");

        public static void CheckYuntuPTMRGuestAcknowledge(this IMachine machine)
            => Check(machine, fixture => fixture.CheckPeriodicGuestAcknowledge(),
                "pTMR0 TFR acknowledgement follows the guest store and preserves periodic reload");

        public static void CheckYuntuPTMRBusDividers(this IMachine machine)
            => Check(machine, fixture => fixture.CheckPeriodicBusDividers(), "pTMR exact slow bus dividers verified");

        public static void CheckYuntuPTMRFractionalPLLDeadline(this IMachine machine)
            => Check(machine, fixture => fixture.CheckPeriodicFractionalPLLDeadline(),
                "pTMR slow-bus deadline retains the PLL clock ratio");

        public static void CheckYuntuPTMRCurrentValue(this IMachine machine)
            => Check(machine, fixture => fixture.CheckPeriodicCurrentValue(),
                "pTMR accepts full-width current values and retains its reload deadline phase");

        public static void CheckYuntuWDGDeepSleep(this IMachine machine)
            => Check(machine, fixture => fixture.CheckWatchdogDeepSleep(),
                "WDG0 deep-sleep pause, first IRQ and resumed hardware reset verified");

        private static void Check(IMachine machine, Action<TimerFixture> checks, string successMessage)
        {
            Environment.ExitCode = 1;
            checks(new TimerFixture(machine));
            Console.WriteLine(successMessage);
            Environment.ExitCode = 0;
        }

        private enum PeriodicRearm { None, IPCReset, ModuleEnable, CurrentValueWrite }

        private sealed class TimerFixture
        {
            public TimerFixture(IMachine machine)
            {
                this.machine = machine;
                bus = machine.SystemBus;
                cpu = (YuntuCortexM)machine["sysbus.cpu"];
                ptmr = (YuntuPeriodicTimer)machine["sysbus.periodicTimer"];
                lp = (YuntuLowPowerTimer)machine["sysbus.lowPowerTimer"];
                rtc = (YuntuRTC)machine["sysbus.rtc"];
                wdg = (YuntuWatchdog)machine["sysbus.wdg0"];
                scu = (YuntuSystemClock)machine["sysbus.scu"];
                scu.SetSxoscBypassClockFrequency(32_768);
                gpioa = (YuntuGPIO)machine["sysbus.gpioa"];
            }

            public void CheckDebugHalt()
            {
                cpu.Clocked = false;
                Expect(!cpu.DebugHalt.IsSet, "gating the CPU clock leaves DebugHalt deasserted");
                Equal(24_000_000, scu.SlowBusFrequency, "slow bus reset frequency");
                ConfigureTriggerCounter();
                bus.WriteDoubleWord(PeriodicClock, 1);
                ConfigureChain();
                bus.WriteDoubleWord(0x4001201c, 0x400);
                rtc.WriteDoubleWord(0x14, 0x32);
                rtc.WriteDoubleWord(0x10, 1);
                ConfigureWatchdog(1200, 0x13);
                PulseRtcInput(16_384);
                RunFor(5500);
                var frozen = ReadChannels(0x104);
                CheckChannels(frozen, new uint[] { 11, 0, 0, 1 }, "initial pTMR counters");
                CheckFlags(0, 0, 0, 0);
                Equal(5, TriggerCount(), "initial low-power timer triggers");
                var remaining = wdg.ReadDoubleWord(0x14);
                Expect(remaining >= 1133 && remaining <= 1135, $"initial watchdog count, got {remaining}");

                cpu.IsHalted = true;
                RunFor(1_000_000);
                Expect(cpu.DebugHalt.IsSet, "CPU halt asserts DebugHalt");
                CheckChannels(ReadChannels(0x104), frozen, "pTMR counters while halted");
                Equal(5, TriggerCount(), "halt stops low-power timer triggers");
                PulseRtcInput(32_768);
                Equal(remaining, wdg.ReadDoubleWord(0x14), "halt freezes watchdog counter");
                Equal(0, rtc.ReadDoubleWord(0), "halt blocks RTC input pulses");

                cpu.IsHalted = false;
                RunFor(6400);
                Expect(!cpu.DebugHalt.IsSet, "CPU resume clears DebugHalt");
                CheckFlags(0, 0, 0, 0);
                Equal(11, TriggerCount(), "release resumes low-power timer triggers");
                Expect(wdg.ReadDoubleWord(0x14) < remaining, "release resumes watchdog countdown");
                PulseRtcInput(16_383);
                Equal(0, rtc.ReadDoubleWord(0), "RTC retains fractional input pulses across halt");
                PulseRtcInput(1);
                Equal(1, rtc.ReadDoubleWord(0), "RTC resumes at the preserved phase");
                RunFor(200);
                CheckFlags(0, 0, 0, 1);
                Expect(ptmr.Channel3.IsSet, "chained channel 3 asserts the interrupt");
                Equal(12, TriggerCount(), "low-power timer counts the next trigger");
                ptmr.WriteDoubleWord(0x13c, 1);
                Expect(!ptmr.Channel3.IsSet, "acknowledging channel 3 clears the interrupt");

                cpu.HaltedByDebugger = true;
                Expect(cpu.DebugHalt.IsSet, "debugger halt asserts DebugHalt");
                frozen = ReadChannels(0x104);
                remaining = wdg.ReadDoubleWord(0x14);
                RunFor(1_000_000);
                CheckChannels(ReadChannels(0x104), frozen, "debugger halt preserves pTMR counters");
                CheckWatchdog(remaining, false, "debugger halt preserves watchdog counter and IRQ");
                ptmr.WriteDoubleWord(0, 1);
                rtc.WriteDoubleWord(0x14, 0x12);
                wdg.WriteDoubleWord(4, 0x11);
                RunFor(89_000);
                PulseRtcInput(32_768);
                Equal(2, rtc.ReadDoubleWord(0), "RTC counts with debug freeze cleared");
                Expect(TriggerCount() > 12, "pTMR resumes triggering with debug freeze cleared");
                Expect(wdg.IRQ.IsSet && !wdg.ResetRequest.IsSet, "watchdog first expiration requests IRQ without reset");

                wdg.WriteDoubleWord(4, 0);
                ptmr.WriteDoubleWord(0, 0);
                rtc.WriteDoubleWord(0x14, 0x11);
                rtc.WriteDoubleWord(0x14, 0x30);
                bus.WriteDoubleWord(0x4007c01c, 9);
                rtc.WriteDoubleWord(0x10, 1);
                cpu.HaltedByDebugger = false;
                RunFor(250_000_000);
                cpu.HaltedByDebugger = true;
                RunFor(1_500_000_000);
                Equal(0, rtc.ReadDoubleWord(0), "RTC clock pauses under debugger halt");
                cpu.HaltedByDebugger = false;
                RunFor(749_900_000);
                Equal(0, rtc.ReadDoubleWord(0), "RTC waits for its remaining partial period");
                RunFor(200_000);
                Equal(1, rtc.ReadDoubleWord(0), "RTC resumes from its partial period");
            }

            public void CheckWatchdogClockPhase()
            {
                cpu.IsHalted = true;
                ConfigureWatchdog(6, 0x11);
                RunFor(217);
                CheckWatchdog(4, false, "watchdog countdown before control write");
                wdg.WriteDoubleWord(4, 0x51);
                RunFor(282);
                CheckWatchdog(1, false, "watchdog countdown after control write");
                RunFor(1);
                Equal(6, wdg.ReadDoubleWord(0x14), "watchdog reload remains on the original boundary");
                Equal(1, wdg.ReadDoubleWord(0x18), "watchdog timeout sets the interrupt flag");
                Expect(wdg.IRQ.IsSet, "watchdog timeout asserts its IRQ");
            }

            public void CheckWatchdogConfigurationLocks()
            {
                const int service = 0, control = 4, configurationLock = 8, timeout = 0xc, window = 0x10;
                const uint softLock = 1, hardLock = 2;
                cpu.IsHalted = true;
                Equal(softLock, wdg.ReadDoubleWord(configurationLock), "reset sets only the watchdog soft lock");
                ConfigureWatchdog(120, 0x11);
                wdg.WriteDoubleWord(window, 40);
                wdg.WriteDoubleWord(configurationLock, softLock | hardLock);
                Equal(softLock | hardLock, wdg.ReadDoubleWord(configurationLock), "both watchdog lock bits can be set");

                wdg.WriteDoubleWord(service, 0xc278);
                Equal(softLock | hardLock, wdg.ReadDoubleWord(configurationLock), "an incomplete unlock leaves both locks set");
                wdg.WriteDoubleWord(service, 0xb631);
                wdg.WriteDoubleWord(service, 0xc278);
                Equal(hardLock, wdg.ReadDoubleWord(configurationLock), "the service sequence clears only the soft lock");

                wdg.WriteDoubleWord(configurationLock, 0);
                wdg.WriteDoubleWord(control, 0);
                wdg.WriteDoubleWord(timeout, 240);
                wdg.WriteDoubleWord(window, 20);
                Equal(hardLock, wdg.ReadDoubleWord(configurationLock), "a zero write cannot clear the hard lock");
                Equal(0x11, wdg.ReadDoubleWord(control), "hard lock protects CR");
                Equal(120, wdg.ReadDoubleWord(timeout), "hard lock protects TOVR");
                Equal(40, wdg.ReadDoubleWord(window), "hard lock protects WVR");

                RunFor(5_000);
                CheckWatchdog(60, false, "hard-locked watchdog continues counting");
                wdg.WriteDoubleWord(service, 0xa518);
                wdg.WriteDoubleWord(service, 0xd826);
                CheckWatchdog(120, false, "hard lock permits ordinary service");

                wdg.Reset();
                Equal(softLock, wdg.ReadDoubleWord(configurationLock), "watchdog reset clears the hard lock");
            }

            public void CheckWatchdogGuestTiming()
            {
                const uint vectors = 0x20000000, code = 0x20000400, result = 0x20001000;
                const uint wdgBase = 0x4006a000;
                bus.WriteDoubleWord(wdgBase, 0xb631);
                bus.WriteDoubleWord(wdgBase, 0xc278);
                bus.WriteDoubleWord(wdgBase + 0xc, 48); // 4 us on the 12 MHz SIRC.
                bus.WriteDoubleWord(vectors, 0x20003000);
                bus.WriteDoubleWord(vectors + 4, code | 1);
                bus.WriteDoubleWord(result, uint.MaxValue);
                bus.WriteDoubleWord(result + 4, uint.MaxValue);
                bus.WriteDoubleWord(result + 8, uint.MaxValue);
                cpu.AssembleBlock(code, $@"
ldr r0, ={wdgBase}
ldr r1, ={result}
movw r2, #0xa518
movw r3, #0xd826
movs r4, #0x11
.rept 230
nop
.endr
str r4, [r0, #4]
ldr r4, [r0, #0x14]
str r4, [r1]
.rept 350
nop
.endr
ldr r4, [r0, #0x14]
str r4, [r1, #12]
str r2, [r0]
str r3, [r0]
ldr r4, [r0, #0x14]
str r4, [r1, #16]
.rept 330
nop
.endr
ldr r4, [r0, #0x18]
str r4, [r1, #4]
.rept 90
nop
.endr
ldr r4, [r0, #0x18]
str r4, [r1, #8]
movs r4, #0
str r4, [r0, #4]
b .
");
                cpu.PerformanceInMips = 100;
                cpu.VectorTableOffset = vectors;
                void HaltOnReset(IMachine _) => cpu.IsHalted = true;
                machine.MachineReset += HaltOnReset;
                cpu.IsHalted = false;
                try
                {
                    RunFor(1_000_000);
                }
                finally
                {
                    cpu.IsHalted = true;
                    machine.MachineReset -= HaltOnReset;
                }
                Equal(48, bus.ReadDoubleWord(result), "the first count read immediately after enabling sees the full reload");
                Equal(6, bus.ReadDoubleWord(result + 12), "the refresh begins near the end of the first countdown");
                Equal(48, bus.ReadDoubleWord(result + 16), "the refresh restores the full countdown");
                Equal(0, bus.ReadDoubleWord(result + 4), "the guest sees no timeout before the refreshed deadline");
                Equal(1, bus.ReadDoubleWord(result + 8), "the guest sees the first timeout after the refreshed deadline");
                Equal(0, bus.ReadDoubleWord(0x4007f000) & (1u << 18), "the guest disables WDG0 before the second timeout");
            }

            public void CheckWatchdogGuestStoreMultiple()
            {
                const uint vectors = 0x20000000, code = 0x20000400, result = 0x20001000;
                const uint watchdog = 0x4006a000, timeout = 120, window = 60;
                const uint enableWindow = 0x31, resetOnInvalidAccess = 1u << 6;
                const uint refreshStart = 0xa518, refreshEnd = 0xd826;
                const uint newControl = enableWindow | resetOnInvalidAccess;
                cpu.IsHalted = true;
                ConfigureWatchdog(timeout, enableWindow);
                wdg.WriteDoubleWord(0x10, window);
                RunFor(5_200);
                CheckWatchdog(58, false, "both guest refresh keys will land inside the window");

                bus.WriteDoubleWord(vectors, 0x20003000);
                bus.WriteDoubleWord(vectors + 4, code | 1);
                bus.WriteDoubleWord(result, uint.MaxValue);
                cpu.PerformanceInMips = 100;
                cpu.VectorTableOffset = vectors;
                cpu.AssembleBlock(code, $@"
cpsid i
movw r0, #0x{watchdog & 0xffff:x}
movt r0, #0x{watchdog >> 16:x}
movw r1, #0x{refreshEnd:x}
movs r2, #0x{newControl:x}
movw r3, #0x{refreshStart:x}
movw r4, #0x{result & 0xffff:x}
movt r4, #0x{result >> 16:x}
.rept 100
nop
.endr
str r3, [r0]
stmia.w r0!, {{r1-r2}}
str r0, [r4]
b .");

                var writes = new List<(long Offset, uint Value)>();
                var interrupts = new List<ulong>();
                ulong? start = null;
                uint RecordWrite(uint value, long offset)
                {
                    writes.Add((offset, value));
                    return value;
                }
                void RecordStart(ICpuSupportingGdb _, ulong address)
                {
                    cpu.SyncTime();
                    start = machine.ClockSource.CurrentValue.Ticks;
                }
                void RecordInterrupt(bool high)
                {
                    if(high) interrupts.Add(machine.ClockSource.CurrentValue.Ticks);
                }

                bus.SetHookBeforePeripheralWrite<uint>(wdg, RecordWrite);
                wdg.IRQ.AddStateChangedHook(RecordInterrupt);
                cpu.AddHook(code, RecordStart);
                cpu.IsHalted = false;
                cpu.TimeHandle.Enabled = true;
                bool interruptAtOriginalDeadline;
                try
                {
                    RunFor(5_000);
                    interruptAtOriginalDeadline = wdg.IRQ.IsSet;
                    RunFor(6_300);
                }
                finally
                {
                    cpu.IsHalted = true;
                    cpu.RemoveHook(code, RecordStart);
                    wdg.IRQ.RemoveStateChangedHook(RecordInterrupt);
                    bus.SetHookBeforePeripheralWrite<uint>(wdg, null);
                }

                Expect(writes.Count == 3, $"STR and STMIA dispatch three WDG0 writes exactly once each, got {writes.Count}");
                Expect(writes[0] == (0L, refreshStart) && writes[1] == (0L, refreshEnd) && writes[2] == (4L, newControl),
                    $"the two SVCR keys precede the CR write, got {writes[0]}, {writes[1]}, {writes[2]}");
                Equal(watchdog + 8, bus.ReadDoubleWord(result), "the guest records STMIA writeback");
                Equal(newControl, wdg.ReadDoubleWord(4), "the CR beat changes only RIA");
                Expect(!interruptAtOriginalDeadline, "the valid two-key refresh moves the original deadline");
                Expect(start.HasValue && interrupts.Count == 1, $"the refreshed countdown raises one IRQ, got {interrupts.Count}");
                var delay = interrupts[0] - start.Value;
                Expect(delay >= TimeInterval.FromNanoseconds(11_090).Ticks && delay <= TimeInterval.FromNanoseconds(11_100).Ticks,
                    $"the first IRQ follows the 109-instruction prefix and 120 refreshed SIRC cycles, got {delay} ticks from CPU start");
                Expect(!wdg.ResetRequest.IsSet && (bus.ReadDoubleWord(0x4007f000) & (1u << 18)) == 0,
                    "the open-window refresh and first timeout leave reset inactive");
            }

            public void CheckWatchdogRefreshWindow()
            {
                const uint resetStatus = 0x4007f000, watchdogReset = 1u << 18;
                const uint timeout = 120, window = 60;
                const uint enableInWindowMode = 0x31; // EN, IBR and WIN.
                cpu.IsHalted = true;
                bus.WriteDoubleWord(resetStatus, bus.ReadDoubleWord(resetStatus));
                ConfigureWatchdog(timeout, enableInWindowMode);
                wdg.WriteDoubleWord(0x10, window);

                RunFor(5_084);
                CheckWatchdog(window - 1, false, "the refresh window opens below WVR");
                wdg.WriteDoubleWord(0, 0xa518);
                RunFor(1);
                wdg.WriteDoubleWord(0, 0xd826);
                CheckWatchdog(timeout, false, "two legal refresh keys reload TOVR");

                RunFor(5_000);
                CheckWatchdog(window, false, "CNTCVR equal to WVR is still outside the refresh window");
                wdg.WriteDoubleWord(0, 0xa518);
                RunFor(84);
                CheckWatchdog(window - 1, false, "the window opens between the first and second keys");
                wdg.WriteDoubleWord(0, 0xd826);
                Expect(wdg.ResetRequest.IsSet || (bus.ReadDoubleWord(resetStatus) & watchdogReset) != 0,
                    "a completed refresh started outside the window requests a watchdog reset");
                RunFor(20_000);
                Equal(watchdogReset, bus.ReadDoubleWord(resetStatus), "RCU records the early watchdog service");
            }

            public void CheckWatchdogOscillator()
            {
                cpu.IsHalted = true;
                Equal(0, scu.ReadDoubleWord(0x1c), "SXOSC control reset value");
                ConfigureWatchdog(4, 0x19);
                RunFor(200_000);
                CheckWatchdog(4, false, "disabled SXOSC supplies no watchdog cycles");
                scu.WriteDoubleWord(0x1c, 1);
                RunFor(31_000);
                CheckWatchdog(3, false, "enabled SXOSC supplies watchdog cycles");
                scu.WriteDoubleWord(0x1c, 0);
                RunFor(200_000);
                CheckWatchdog(3, false, "stopped SXOSC retains watchdog count");
                scu.WriteDoubleWord(0x1c, 1);
                RunFor(91_070);
                CheckWatchdog(1, false, "resumed SXOSC preserves the original phase");
                RunFor(1);
                CheckWatchdog(4, true, "SXOSC timeout at 122071 cumulative active ns");

                wdg.WriteDoubleWord(4, 0);
                wdg.WriteDoubleWord(0x18, 1);
                wdg.WriteDoubleWord(0x0c, 6);
                wdg.WriteDoubleWord(4, 0x11);
                scu.WriteDoubleWord(0x14, 7);
                RunFor(217);
                CheckWatchdog(4, false, "watchdog counts with SIRC active");
                var pcu = (YuntuPowerController)machine["sysbus.pcu"];
                pcu.WriteDoubleWord(0xc, 1);
                pcu.OnGPIO(0, true);
                RunFor(10_000);
                CheckWatchdog(4, false, "watchdog holds its count while SIRC is unavailable");
                pcu.OnGPIO(0, false);
                RunFor(282);
                CheckWatchdog(1, false, "SIRC resumes with the previous phase");
                RunFor(1);
                CheckWatchdog(6, true, "watchdog reload on the original SIRC boundary");
            }

            public void CheckWatchdogInvalidAPBAccess()
            {
                const uint wdgBase = 0x4006a000, count = wdgBase + 0x14, resetStatus = 0x4007f000;
                const uint timeout = 120, enableWithInterrupt = 0x11, ria = 1u << 6, watchdogReset = 1u << 18;
                cpu.IsHalted = true;
                bus.WriteDoubleWord(resetStatus, bus.ReadDoubleWord(resetStatus));
                Equal(0x42, wdg.ReadDoubleWord(4), "WDG0 enables RIA at reset");
                ConfigureWatchdog(timeout, enableWithInterrupt);
                RunFor(5_000);

                bus.WriteDoubleWord(count, 0);
                Expect(!wdg.ResetRequest.IsSet, "an invalid APB write does not request reset while RIA is clear");
                CheckWatchdog(60, false, "a write to read-only CNTCVR leaves its count unchanged");
                RunFor(4_999);
                CheckWatchdog(1, false, "the invalid write preserves the original watchdog deadline");
                RunFor(1);
                CheckWatchdog(timeout, true, "the watchdog still reaches its first timeout on time");

                wdg.WriteDoubleWord(0x18, 1);
                wdg.WriteDoubleWord(4, enableWithInterrupt | ria);
                const uint vectors = 0x20000000, code = 0x20000400;
                const ulong storeOffsetNanoseconds = 1_030; // Three setup instructions and 100 NOPs at 100 MIPS.
                cpu.PerformanceInMips = 100;
                cpu.VectorTableOffset = vectors;
                bus.WriteDoubleWord(vectors, 0x20003000);
                bus.WriteDoubleWord(vectors + 4, code | 1);
                cpu.AssembleBlock(code, $@"
movw r0, #{count & 0xffff}
movt r0, #{count >> 16}
movs r1, #0
.rept 100
nop
.endr
str r1, [r0]
b .");

                ulong? start = null;
                ulong? resetRequest = null;
                void RecordStart(ICpuSupportingGdb _, ulong address)
                {
                    cpu.SyncTime();
                    start = machine.ClockSource.CurrentValue.Ticks;
                }
                void RecordResetRequest(bool asserted)
                {
                    if(asserted) resetRequest = machine.ClockSource.CurrentValue.Ticks;
                }
                void HaltOnReset(IMachine _) => cpu.IsHalted = true;

                cpu.AddHook(code, RecordStart);
                wdg.ResetRequest.AddStateChangedHook(RecordResetRequest);
                machine.MachineReset += HaltOnReset;
                cpu.IsHalted = false;
                cpu.TimeHandle.Enabled = true;
                try
                {
                    RunFor(3_000);
                }
                finally
                {
                    cpu.IsHalted = true;
                    cpu.RemoveHook(code, RecordStart);
                    wdg.ResetRequest.RemoveStateChangedHook(RecordResetRequest);
                    machine.MachineReset -= HaltOnReset;
                }
                Expect(start.HasValue && resetRequest.HasValue, "the guest CNTCVR write requests reset while RIA is set");
                var delay = resetRequest.Value - start.Value;
                Expect(delay == TimeInterval.FromNanoseconds(storeOffsetNanoseconds).Ticks,
                    $"invalid CNTCVR store requests reset at instruction time, got {delay} ticks after CPU start");
                RunFor(20_000);
                Equal(watchdogReset, bus.ReadDoubleWord(resetStatus), "RCU records the invalid watchdog APB access");
            }

            public void CheckWatchdogTwoStagePhase()
            {
                const uint resetStatus = 0x4007f000, watchdogReset = 1u << 18;
                bus.WriteDoubleWord(resetStatus, bus.ReadDoubleWord(resetStatus));
                wdg.WriteDoubleWord(4, 0);
                wdg.WriteDoubleWord(0x18, 1);
                wdg.WriteDoubleWord(0x0c, 4);
                wdg.WriteDoubleWord(4, 0x19); // Interrupt before reset using the 32,768 Hz SXOSC.
                RunFor(122_070);
                Expect(!wdg.IRQ.IsSet, "watchdog IRQ remains low before four SXOSC cycles");
                RunFor(1);
                Expect(wdg.IRQ.IsSet, "watchdog raises its first IRQ after four SXOSC cycles");
                RunFor(122_069);
                Expect(wdg.IRQ.IsSet && (bus.ReadDoubleWord(resetStatus) & watchdogReset) == 0,
                    "watchdog has not reset one nanosecond before the eighth SXOSC cycle");
                RunFor(1);
                Expect(wdg.ResetRequest.IsSet || (bus.ReadDoubleWord(resetStatus) & watchdogReset) != 0,
                    "watchdog requests reset on the eighth SXOSC cycle without accumulating rounding");
                RunFor(20_000);
                Equal(watchdogReset, bus.ReadDoubleWord(resetStatus), "RCU records the second watchdog timeout");
            }

            public void CheckWatchdogFullWidthCounter()
            {
                const uint timeout = uint.MaxValue;
                cpu.IsHalted = true;
                ConfigureWatchdog(timeout, 0x11);
                Equal(timeout, wdg.ReadDoubleWord(0xc), "TOVR stores all 32 bits");
                CheckWatchdog(timeout, false, "enabling loads the full 32-bit timeout");
                RunFor(84);
                CheckWatchdog(timeout - 1, false, "one SIRC cycle decrements the high-bit countdown");

                wdg.WriteDoubleWord(0, 0xa518);
                wdg.WriteDoubleWord(0, 0xd826);
                CheckWatchdog(timeout, false, "a valid refresh restores the full 32-bit timeout");
                RunFor(167);
                CheckWatchdog(timeout - 2, false, "the refreshed counter decrements twice without truncation");
            }

            public void CheckWatchdogQueuedTimeout(bool resetAtDeadline)
            {
                const uint timeout = 120, enableWithInterrupt = 0x11, resetOnInvalidAPBAccess = 1 << 6;
                const ulong timeoutNs = 10_000;
                cpu.IsHalted = true;
                // Register this callback first so it runs before the already-queued expiration.
                var accessTimer = new LimitTimer(machine.ClockSource, 12_000_000, wdg, "watchdog access",
                    limit: timeout, workMode: WorkMode.OneShot, eventEnabled: true);
                using var watchdog = new YuntuWatchdog(machine, scu);
                var serviced = false;
                accessTimer.LimitReached += () =>
                {
                    if(resetAtDeadline)
                    {
                        watchdog.WriteDoubleWord(0x14, 0);
                        return;
                    }
                    watchdog.WriteDoubleWord(0, 0xa518);
                    watchdog.WriteDoubleWord(0, 0xd826);
                    serviced = watchdog.ReadDoubleWord(0x14) == timeout;
                };

                watchdog.WriteDoubleWord(0, 0xb631);
                watchdog.WriteDoubleWord(0, 0xc278);
                watchdog.WriteDoubleWord(0xc, timeout);
                watchdog.WriteDoubleWord(4, enableWithInterrupt | resetOnInvalidAPBAccess);
                accessTimer.Enabled = true;
                try
                {
                    RunFor(timeoutNs - 1);
                    Equal(1, watchdog.ReadDoubleWord(0x14), "watchdog reaches its last cycle before the timed access");
                    Expect(!serviced && !watchdog.IRQ.IsSet && !watchdog.ResetRequest.IsSet,
                        "the timed access and the first expiration are both pending");
                    RunFor(1);
                    if(resetAtDeadline)
                    {
                        Expect(watchdog.ResetRequest.IsSet, "invalid CNTCVR write requests reset at the deadline");
                        Equal(0, watchdog.ReadDoubleWord(0x18), "the queued expiration does not set IF after reset was requested");
                        Expect(!watchdog.IRQ.IsSet, "the queued expiration does not raise IRQ after reset was requested");
                        return;
                    }
                    Expect(serviced, "the valid service completes and reloads the countdown");
                    Equal(0, watchdog.ReadDoubleWord(0x18), "the queued expiration does not set IF after service");
                    Expect(!watchdog.IRQ.IsSet && !watchdog.ResetRequest.IsSet, "the old countdown produces no output after service");

                    RunFor(timeoutNs - 1);
                    Expect(!watchdog.IRQ.IsSet, "no interrupt before a full interval after service");
                    RunFor(1);
                    Equal(1, watchdog.ReadDoubleWord(0x18), "the first new expiration sets IF");
                    Expect(watchdog.IRQ.IsSet && !watchdog.ResetRequest.IsSet, "the first new expiration raises the IRQ only");
                    RunFor(timeoutNs - 1);
                    Expect(!watchdog.ResetRequest.IsSet, "no reset before the end of the second interval");
                    RunFor(1);
                    Expect(watchdog.ResetRequest.IsSet, "the second new expiration requests a reset");
                }
                finally
                {
                    accessTimer.Enabled = false;
                    watchdog.Reset();
                }
            }

            public void CheckPeriodicGuestGateFault()
            {
                const uint vectors = 0x20000000, entry = 0x20001000, handler = 0x20001100, results = 0x20002000;
                const ulong startValue = PeriodicBase + 0x100, faultStatus = 0xe000ed28;
                const uint newStartValue = 119;
                cpu.IsHalted = true;
                bus.WriteDoubleWord(PeriodicClock, 0);
                Equal(0, bus.ReadDoubleWord(PeriodicClock), "IPC90 gate starts closed");
                Equal(0, bus.ReadDoubleWord(startValue), "host reads the pTMR0.CH0_TSV reset value");
                bus.WriteDoubleWord(vectors, 0x20003000);
                bus.WriteDoubleWord(vectors + 4, entry | 1);
                bus.WriteDoubleWord(vectors + 12, handler | 1);
                cpu.AssembleBlock(entry, $@"
ldr r0, ={startValue}
movs r1, #{newStartValue}
str.n r1, [r0]
ldr r2, ={results}
ldr r3, ={PeriodicClock}
movs r1, #1
str r1, [r3]
ldr r1, [r0]
str r1, [r2, #12]
movs r1, #{newStartValue}
str r1, [r0]
ldr r1, [r0]
str r1, [r2, #16]
wfi
b .");
                cpu.AssembleBlock(handler, $@"
ldr r0, ={results}
mrs r1, ipsr
str r1, [r0]
ldr r2, ={faultStatus}
ldr r1, [r2]
str r1, [r0, #4]
ldr r1, [r2, #16]
str r1, [r0, #8]
ldr r1, [sp, #24]
adds r1, #2
str r1, [sp, #24]
bx lr");
                cpu.VectorTableOffset = vectors;
                cpu.PerformanceInMips = 10;
                cpu.IsHalted = false;
                cpu.TimeHandle.Enabled = true;
                RunFor(1_000_000);

                var ipsr = bus.ReadDoubleWord(results);
                var cfsr = bus.ReadDoubleWord(results + 4);
                var bfar = bus.ReadDoubleWord(results + 8);
                var beforeReopenedWrite = bus.ReadDoubleWord(results + 12);
                var afterReopenedWrite = bus.ReadDoubleWord(results + 16);
                Expect(ipsr == 3 && (cfsr & 0xff00) == 0x8200 && bfar == startValue,
                    $"the closed-gate store raises a precise HardFault at pTMR0.CH0_TSV, observed IPSR=0x{ipsr:x}, " +
                    $"CFSR=0x{cfsr:x}, BFAR=0x{bfar:x}, TSV after reopening=0x{beforeReopenedWrite:x}, " +
                    $"TSV after second store=0x{afterReopenedWrite:x}, PC=0x{cpu.PC.RawValue:x}");
                Equal(0, beforeReopenedWrite, "the faulting store preserves pTMR0.CH0_TSV");
                Equal(1, bus.ReadDoubleWord(PeriodicClock), "the guest reopens IPC90");
                Equal(newStartValue, afterReopenedWrite, "the repeated guest store updates pTMR0.CH0_TSV");
            }

            public void CheckPeriodicGuestFirstIRQ(bool enableChannel = false)
            {
                const uint vectors = 0x20000000, entry = 0x20001000;
                const ulong startValue = PeriodicBase + 0x100, channelControl = PeriodicBase + 0x108;
                Equal(24_000_000, scu.SlowBusFrequency, "reset slow-bus frequency");
                bus.WriteDoubleWord(PeriodicClock, 1);
                bus.WriteDoubleWord(startValue, 239); // 240 slow-bus cycles, or 10 us.
                var enableAddress = enableChannel ? channelControl : PeriodicBase;
                var enableValue = enableChannel ? 3u : 1u;
                bus.WriteDoubleWord(enableChannel ? PeriodicBase : channelControl, enableChannel ? 1u : 3u);
                bus.WriteDoubleWord(vectors, 0x20003000);
                bus.WriteDoubleWord(vectors + 4, entry | 1);
                cpu.AssembleBlock(entry, $@"
movw r0, #{enableAddress & 0xffff}
movt r0, #{enableAddress >> 16}
movs r1, #{enableValue}
.rept 64
nop
.endr
str r1, [r0]
b .");

                ulong? enteredAt = null, interruptAt = null;
                cpu.AddHook(entry, RecordEntry);
                ptmr.Channel0.AddStateChangedHook(RecordInterrupt);
                try
                {
                    cpu.VectorTableOffset = vectors;
                    cpu.PerformanceInMips = 10;
                    cpu.IsHalted = false;
                    cpu.TimeHandle.Enabled = true;
                    RunFor(25_000);
                }
                finally
                {
                    cpu.IsHalted = true;
                    ptmr.Channel0.RemoveStateChangedHook(RecordInterrupt);
                    cpu.RemoveHook(entry, RecordEntry);
                }

                Equal(enableValue, bus.ReadDoubleWord(enableAddress), "the guest completes the enable store");
                Expect(enteredAt.HasValue && interruptAt.HasValue, "the guest entered and pTMR0 raised its first IRQ");
                var delay = interruptAt.Value - enteredAt.Value;
                // 67 instructions precede the store at 10 MIPS, followed by a 10 us timer interval.
                Expect(delay is >= 16_600 and <= 16_800,
                    $"the first pTMR0 IRQ follows the guest enable store by 240 slow-bus cycles, got {delay} ns from entry");

                void RecordEntry(ICpuSupportingGdb _, ulong __)
                {
                    cpu.SyncTime();
                    enteredAt = machine.ClockSource.CurrentValue.Ticks;
                }

                void RecordInterrupt(bool high)
                {
                    if(high)
                    {
                        interruptAt ??= machine.ClockSource.CurrentValue.Ticks;
                    }
                }
            }

            public void CheckPeriodicGuestCurrentValue()
            {
                const uint observations = 0x20002000, complete = 0x5a;
                const uint channel0 = PeriodicBase + 0x100, channel3 = PeriodicBase + 0x130;
                const uint current0 = channel0 + 4, current3 = channel3 + 4;
                Equal(24_000_000, scu.SlowBusFrequency, "reset slow-bus frequency");

                var split = ReadCounts(splitBlocks: true);
                // After 24/34 instructions at 10 MIPS, 57/81 complete slow-bus cycles have elapsed.
                Equal(182, split.Channel0, "CH0_TCV at 2400 ns with a block boundary");
                Equal(398, split.Channel3, "CH3_TCV at 3400 ns with a block boundary");
                var inline = ReadCounts(splitBlocks: false);
                Equal(split.Channel0, inline.Channel0, "CH0_TCV at the same instruction inside a translated block");
                Equal(split.Channel3, inline.Channel3, "CH3_TCV at the same instruction inside a translated block");

                (uint Channel0, uint Channel3) ReadCounts(bool splitBlocks)
                {
                    var entry = splitBlocks ? 0x20001000u : 0x20001100u;
                    var firstBoundary = splitBlocks ? "b.n first_count" : "nop";
                    var secondBoundary = splitBlocks ? "b.n second_count" : "nop";
                    cpu.IsHalted = true;
                    ptmr.Reset();
                    bus.WriteDoubleWord(PeriodicClock, 1);
                    bus.WriteDoubleWord(channel0, 239);
                    bus.WriteDoubleWord(channel3, 479);
                    bus.WriteDoubleWord(channel0 + 8, 1);
                    bus.WriteDoubleWord(channel3 + 8, 1);
                    for(var offset = 0u; offset <= 8; offset += 4)
                    {
                        bus.WriteDoubleWord(observations + offset, uint.MaxValue);
                    }

                    cpu.AssembleBlock(entry, $@"
movw r0, #0x{current0 & 0xffff:x}
movt r0, #0x{current0 >> 16:x}
movw r1, #0x{current3 & 0xffff:x}
movt r1, #0x{current3 >> 16:x}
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
b.n wait_for_monitor");

                    cpu.PerformanceInMips = 10;
                    cpu.SP = 0x20003000;
                    cpu.PC = entry | 1;
                    bus.WriteDoubleWord(PeriodicBase, 1);
                    cpu.IsHalted = false;
                    cpu.TimeHandle.Enabled = true;
                    try
                    {
                        RunFor(8_000);
                    }
                    finally
                    {
                        cpu.IsHalted = true;
                    }

                    Equal(complete, bus.ReadDoubleWord(observations + 8), $"guest completed both TCV reads, split blocks={splitBlocks}");
                    return (bus.ReadDoubleWord(observations), bus.ReadDoubleWord(observations + 4));
                }
            }

            public void CheckPeriodicGuestReloadTiming()
            {
                const uint entry = 0x20001000, channel = PeriodicBase + 0x100;
                const uint initial = 95, next = 71, last = 47; // 4, 3 and 2 us at 24 MHz.
                cpu.IsHalted = true;
                Equal(24_000_000, scu.SlowBusFrequency, "reset slow-bus frequency");
                bus.WriteDoubleWord(PeriodicClock, 1);
                bus.WriteDoubleWord(channel, initial);
                bus.WriteDoubleWord(channel + 8, 3);

                // At 10 MIPS the TSV stores at 2400 and 4100 ns straddle the first reload.
                cpu.AssembleBlock(entry, $@"
movw r0, #0x{channel & 0xffff:x}
movt r0, #0x{channel >> 16:x}
movs r1, #1
movs r2, #{next}
movs r7, #{last}
.rept 19
nop
.endr
str.n r2, [r0]
ldr.n r3, [r0, #4]
.rept 13
nop
.endr
ldr.n r4, [r0, #12]
nop
str.n r7, [r0]
ldr.n r5, [r0, #12]
nop
nop
ldr.n r6, [r0, #4]
nop
str.n r1, [r0, #12]
nop
ldr.n r7, [r0, #12]
wfi
b .");
                cpu.PerformanceInMips = 10;
                cpu.SP = 0x20003000;
                cpu.PC = entry | 1;
                var reads = new List<(ulong Time, uint Value)>();
                var edges = new List<(ulong Time, bool High)>();
                var start = machine.ClockSource.CurrentValue.Ticks;
                void RecordIRQ(bool high) => edges.Add((machine.ClockSource.CurrentValue.Ticks - start, high));
                uint RecordRead(uint value, long offset)
                {
                    if(offset == 0x10c) reads.Add((machine.ClockSource.CurrentValue.Ticks - start, value));
                    return value;
                }

                bus.SetHookAfterPeripheralRead<uint>(ptmr, RecordRead);
                ptmr.Channel0.AddStateChangedHook(RecordIRQ);
                try
                {
                    bus.WriteDoubleWord(PeriodicBase, 1);
                    cpu.IsHalted = false;
                    RunFor(7_500);
                }
                finally
                {
                    cpu.IsHalted = true;
                    ptmr.Channel0.RemoveStateChangedHook(RecordIRQ);
                    bus.SetHookAfterPeripheralRead<uint>(ptmr, null);
                }

                Equal(initial - 60, cpu.GetRegister(3).RawValue, "TCV at 2500 ns still follows the initial TSV");
                Equal(next - 12, cpu.GetRegister(6).RawValue, "TCV at 4500 ns follows the TSV latched at 4000 ns");
                Expect(reads.Count == 3 && reads[0] == (3_900UL, 0u) && reads[1] == (4_200UL, 1u) && reads[2] == (4_900UL, 0u),
                    $"TIF must be clear, set and clear at 3900, 4200 and 4900 ns, got {string.Join(", ", reads)}");
                Expect(edges.Count == 3 && edges[0] == (4_000UL, true) && edges[1] == (4_700UL, false) && edges[2] == (7_000UL, true),
                    $"pTMR0 IRQ must follow expiry, W1C and reload at 4000, 4700 and 7000 ns, got {string.Join(", ", edges)}");
                Equal(last - 12, bus.ReadDoubleWord(channel + 4), "TCV at 7500 ns follows the TSV latched at 7000 ns");
            }

            public void CheckPeriodicGuestCurrentValueWrite()
            {
                const uint channel0 = PeriodicBase + 0x100, current = channel0 + 4, observations = 0x20002000;
                const uint initialValue = 959, writtenValue = 239;
                Equal(24_000_000, scu.SlowBusFrequency, "reset slow-bus frequency");
                RunTrial(splitBlock: true);
                if(cpu.GetRuntimeCapabilities().Contains(" mmio_prefix_sync=1", StringComparison.Ordinal))
                {
                    RunTrial(splitBlock: false);
                }

                void RunTrial(bool splitBlock)
                {
                    var entry = splitBlock ? 0x20001000u : 0x20001200u;
                    var boundary = splitBlock ? "b.n write_tcv" : "nop";
                    cpu.IsHalted = true;
                    ptmr.Reset();
                    bus.WriteDoubleWord(PeriodicClock, 1);
                    bus.WriteDoubleWord(channel0, initialValue); // An unmodified count expires after 40 us.
                    bus.WriteDoubleWord(channel0 + 8, 3);
                    bus.WriteDoubleWord(observations, 0);
                    bus.WriteDoubleWord(observations + 4, 0);
                    cpu.AssembleBlock(entry, $@"
movw r0, #0x{current & 0xffff:x}
movt r0, #0x{current >> 16:x}
movs r1, #{writtenValue}
movw r4, #0x{observations & 0xffff:x}
movt r4, #0x{observations >> 16:x}
.rept 54
nop
.endr
{boundary}
write_tcv:
str.n r1, [r0]
.rept 91
nop
.endr
str.n r1, [r4]
.rept 12
nop
.endr
str.n r1, [r4, #4]
wait_for_monitor:
nop
b.n wait_for_monitor");

                    ulong? enteredAt = null, interruptAt = null;
                    uint beforeAtIRQ = 0, afterAtIRQ = 0;
                    void RecordEntry(ICpuSupportingGdb _, ulong __)
                    {
                        cpu.SyncTime();
                        enteredAt ??= machine.ClockSource.CurrentValue.Ticks;
                    }
                    void RecordInterrupt(bool high)
                    {
                        if(high && !interruptAt.HasValue)
                        {
                            interruptAt = machine.ClockSource.CurrentValue.Ticks;
                            beforeAtIRQ = bus.ReadDoubleWord(observations);
                            afterAtIRQ = bus.ReadDoubleWord(observations + 4);
                        }
                    }

                    cpu.PerformanceInMips = 10;
                    cpu.SP = 0x20003000;
                    cpu.PC = entry | 1;
                    cpu.AddHook(entry, RecordEntry);
                    ptmr.Channel0.AddStateChangedHook(RecordInterrupt);
                    bus.WriteDoubleWord(PeriodicBase, 1);
                    cpu.IsHalted = false;
                    cpu.TimeHandle.Enabled = true;
                    try
                    {
                        RunFor(22_000);
                    }
                    finally
                    {
                        cpu.IsHalted = true;
                        cpu.RemoveHook(entry, RecordEntry);
                        ptmr.Channel0.RemoveStateChangedHook(RecordInterrupt);
                    }

                    Expect(enteredAt.HasValue && interruptAt.HasValue, $"the TCV write advances the first IRQ, split block={splitBlock}");
                    var delay = interruptAt.Value - enteredAt.Value;
                    // A 6 us instruction prefix precedes the 240 slow-bus cycles selected by TCV.
                    Expect(delay is >= 15_900 and <= 16_100,
                        $"the first pTMR0 IRQ follows the TCV write by 240 slow-bus cycles, got {delay} ns from entry, split block={splitBlock}");
                    Equal(writtenValue, beforeAtIRQ, "the RAM store near 15.2 us commits before the IRQ");
                    Equal(0, afterAtIRQ, "the RAM store near 16.5 us waits until after the IRQ");
                    Equal(writtenValue, bus.ReadDoubleWord(observations + 4), "the guest completes the store after the IRQ");
                    Equal(initialValue, bus.ReadDoubleWord(channel0), "writing TCV preserves the periodic reload value");
                }
            }

            public void CheckPeriodicReload()
            {
                cpu.IsHalted = true;
                Equal(24_000_000, scu.SlowBusFrequency, "pTMR slow bus reset frequency");
                bus.WriteDoubleWord(PeriodicClock, 1);
                bus.WriteDoubleWord(PeriodicBase + 0x100, 4);
                bus.WriteDoubleWord(PeriodicBase + 0x108, 3);
                bus.WriteDoubleWord(PeriodicBase, 1);
                RunFor(208);
                CheckPeriodicChannel0(0, false, "before the first five-cycle period");
                RunFor(1);
                CheckPeriodicChannel0(4, true, "first five-cycle period ends at 209 ns");
                bus.WriteDoubleWord(PeriodicBase + 0x10c, 1);
                bus.WriteDoubleWord(PeriodicBase + 0x100, 6);
                RunFor(207);
                CheckPeriodicChannel0(0, false, "new TSV stays pending until the old period expires");
                RunFor(1);
                Expect(ptmr.Channel0.IsSet, "second expiration asserts channel 0");
                Equal(6, ptmr.ReadDoubleWord(0x104), "second expiration retains the fraction and reloads TSV at 417 ns");
                bus.WriteDoubleWord(PeriodicBase + 0x10c, 1);
                RunFor(76);
                bus.WriteDoubleWord(PeriodicClock, 0);
                RunFor(1000);
                CheckPeriodicChannel0(5, false, "gating holds the current pTMR count");
                bus.WriteDoubleWord(PeriodicClock, 1);
                RunFor(215);
                CheckPeriodicChannel0(0, false, "resuming retains the remaining fraction");
                RunFor(1);
                CheckPeriodicChannel0(6, true, "seven-cycle reload ends at 709 ns of active clock");

                CheckPeriodicRestart(0x108, 3, "TEN");
                CheckPeriodicRestart(0, 1, "MCR.EN");
            }

            private void CheckPeriodicRestart(ulong enableRegister, uint enabled, string name)
            {
                bus.WriteDoubleWord(PeriodicBase + 0x10c, 1);
                RunFor(12);
                bus.WriteDoubleWord(PeriodicBase + 0x100, 4);
                bus.WriteDoubleWord(PeriodicBase + enableRegister, enabled & ~1u);
                bus.WriteDoubleWord(PeriodicBase + enableRegister, enabled);
                CheckPeriodicChannel0(4, false, $"changing {name} loads the new TSV");
                RunFor(208);
                CheckPeriodicChannel0(0, false, $"restarted {name} period requires five full cycles");
                RunFor(1);
                CheckPeriodicChannel0(4, true, $"restarted {name} period ends after 209 ns");
            }

            public void CheckHighRateTimerReload()
            {
                const ulong carrierFrequency = 1_296_000_000, interval = 99;
                // ME05 FIRC * 27 / (2 * 11) and bus /3 give one bus cycle per 33 carrier cycles.
                var deadlines = new ulong[] { 77, 153, 230, 306, 382, 459 };
                cpu.IsHalted = true;
                CheckReload(Direction.Descending, explicitReload: false);
                CheckReload(Direction.Descending, explicitReload: true);
                CheckReload(Direction.Ascending, explicitReload: true);
                // At 230 ns the rearmed interval has already used 1.08 cycles, leaving 97.92 before scaling.
                CheckRetimedOneShot(carrierFrequency, divider: 66, deadline: 382);
                CheckRetimedOneShot(1_200_000_000, divider: 33, deadline: 312);

                void CheckRetimedOneShot(ulong frequency, ulong divider, ulong deadline)
                {
                    var timer = new YuntuCycleTimer(machine.ClockSource, ptmr, "retimed one-shot", interval, workMode: WorkMode.OneShot);
                    var retime = typeof(YuntuCycleTimer).GetMethod("RetimeCountdown", BindingFlags.Instance | BindingFlags.NonPublic)
                        .CreateDelegate<Action<ulong, ulong, ulong>>(timer);
                    var expirations = 0UL;
                    timer.SetFrequency(carrierFrequency);
                    timer.LimitReached += () =>
                    {
                        if(++expirations == 4) return;
                        timer.StartOneShot(interval);
                        if(expirations == 3) retime(frequency, 33, divider);
                    };
                    timer.StartOneShot(interval);
                    RunFor(230);
                    Equal(3, expirations, "the third one-shot rearms at 230 ns");
                    RunFor(deadline - 230 - 1);
                    Equal(3, expirations, $"the retimed one-shot stays pending at {deadline - 1} ns");
                    RunFor(1);
                    Equal(4, expirations, $"the retimed one-shot retains the full carry and expires at {deadline} ns");
                }

                void CheckReload(Direction direction, bool explicitReload)
                {
                    var description = $"{direction} {(explicitReload ? "explicit" : "automatic")} reload";
                    var timer = new YuntuCycleTimer(machine.ClockSource, ptmr, description, interval, direction);
                    var reload = explicitReload
                        ? typeof(YuntuCycleTimer).GetMethod("SetNextInterval", BindingFlags.Instance | BindingFlags.NonPublic)
                            .CreateDelegate<Action<ulong, ulong>>(timer)
                        : null;
                    var expirations = new List<ulong>();
                    timer.SetFrequency(carrierFrequency);
                    var start = machine.ClockSource.CurrentValue.Ticks;
                    timer.LimitReached += () =>
                    {
                        expirations.Add(machine.ClockSource.CurrentValue.Ticks - start);
                        reload?.Invoke(interval, 0);
                    };
                    timer.Enabled = true;
                    try
                    {
                        ulong elapsed = 0;
                        for(var index = 0; index < deadlines.Length; index++)
                        {
                            var deadline = deadlines[index];
                            RunFor(deadline - elapsed - 1);
                            Equal((ulong)index, (ulong)expirations.Count,
                                $"{description} leaves period {index + 1} pending until its rounded deadline");
                            RunFor(1);
                            Equal((ulong)(index + 1), (ulong)expirations.Count, $"{description} completes period {index + 1}");
                            Equal(deadline, expirations[index], $"{description} emits period {index + 1} at its deadline");
                            if(index == 2)
                            {
                                // At 230 ns, 298.08 cycles have elapsed. The third expiry uses 297 cycles.
                                var expected = direction == Direction.Ascending ? 1UL : interval - 1;
                                Equal(expected, timer.Value, $"{description} carries one whole cycle after the third expiry");
                            }
                            elapsed = deadline;
                        }
                    }
                    finally
                    {
                        timer.Enabled = false;
                    }
                }
            }

            public void CheckPeriodicBusDividers()
            {
                const ulong clockSource = 0x4007c000, clockDividers = clockSource + 4;
                cpu.IsHalted = true;
                bus.WriteDoubleWord(clockSource, 3); // 12 MHz SIRC.
                bus.WriteDoubleWord(clockDividers, 0x00060204); // Core /7, fast bus /3, slow bus /5.
                bus.WriteDoubleWord(PeriodicClock, 1);
                bus.WriteDoubleWord(PeriodicBase + 0x100, 11);
                bus.WriteDoubleWord(PeriodicBase + 0x108, 3);
                bus.WriteDoubleWord(PeriodicBase + 0x110, 1);
                bus.WriteDoubleWord(PeriodicBase + 0x118, 7);
                bus.WriteDoubleWord(PeriodicBase, 1);

                RunFor(8749);
                CheckPeriodicChannel0(11, false, "the first divided clock tick is still pending at 8749 ns");
                RunFor(1);
                CheckPeriodicChannel0(10, false, "the first divided clock tick arrives at 8750 ns");
                RunFor(333);
                bus.WriteDoubleWord(PeriodicClock, 0);
                RunFor(10_000);
                CheckPeriodicChannel0(10, false, "the gate holds the countdown between slow bus edges");
                bus.WriteDoubleWord(PeriodicClock, 1);
                RunFor(95_916);
                CheckPeriodicChannel0(0, false, "the first timeout is still pending at 104999 active ns");
                RunFor(1);
                CheckPeriodicChannel0(11, true, "twelve slow bus ticks expire at 105000 active ns");
                Equal(0, ptmr.ReadDoubleWord(0x114), "chained channel advances by one tick at the first timeout");
                Expect(!ptmr.Channel1.IsSet, "chained timeout is still pending");

                RunFor(104_999);
                Expect(!ptmr.Channel1.IsSet, "chained timeout is one ns short of the second period");
                RunFor(1);
                Expect(ptmr.Channel1.IsSet, "chained timeout follows the second exact slow bus period");

                bus.WriteDoubleWord(PeriodicBase + 0x10c, 1);
                RunFor(9000);
                bus.WriteDoubleWord(clockDividers, 0x00060203); // Slow bus divider becomes /4.
                CheckPeriodicChannel0(10, false, "changing the divider keeps the remaining counter value");
                RunFor(76_999);
                CheckPeriodicChannel0(0, false, "the new divider needs eleven ticks to finish the period");
                RunFor(1);
                CheckPeriodicChannel0(11, true, "the eleven ticks at the new divider take 77000 ns");

                bus.WriteDoubleWord(PeriodicBase + 0x10c, 1);
                RunFor(333);
                bus.WriteDoubleWord(PeriodicBase + 0x104, 0);
                RunFor(6666);
                CheckPeriodicChannel0(0, false, "writing TCV does not move the next divided clock edge");
                RunFor(1);
                CheckPeriodicChannel0(11, true, "writing TCV expires at the next divided clock edge");
            }

            public void CheckPeriodicFractionalPLLDeadline()
            {
                const ulong clockSource = 0x4007c000, clockDividers = clockSource + 4;
                const ulong clockStatus = clockSource + 8, pllControl = clockSource + 0x20;
                const ulong startValue = PeriodicBase + 0x100, channelControl = PeriodicBase + 0x108;
                const uint pllSource = 1, pllLocked = 1u << 5, sourceMask = 3;
                const uint slowBusDivideByThree = 2, periodCycles = 25_600_000;
                const ulong deadline = 700_000_000;
                cpu.IsHalted = true;
                bus.WriteDoubleWord(clockDividers, slowBusDivideByThree);
                // 96 MHz FIRC / 7 * 16 / 2 gives a legal 768,000,000/7 Hz PLL.
                bus.WriteDoubleWord(pllControl, 0x000f0611);
                bus.WriteDoubleWord(clockSource, pllSource);
                RunFor(400_000);
                Equal(pllSource | pllLocked, bus.ReadDoubleWord(clockStatus) & (sourceMask | pllLocked),
                    "the fractional PLL is locked and drives the system clock");

                bus.WriteDoubleWord(PeriodicClock, 1);
                bus.WriteDoubleWord(startValue, 0);
                bus.WriteDoubleWord(channelControl, 3);
                bus.WriteDoubleWord(PeriodicBase, 1);
                RunFor(28);
                CheckPeriodicChannel0(0, true, "the first slow-bus period completes at 28 ns");
                bus.WriteDoubleWord(channelControl + 4, 1);
                RunFor(26);
                CheckPeriodicChannel0(0, false, "the second slow-bus period is pending at 54 ns");
                RunFor(1);
                CheckPeriodicChannel0(0, true, "periodic reload retains the phase for the second timeout at 55 ns");
                bus.WriteDoubleWord(channelControl, 0);
                bus.WriteDoubleWord(channelControl + 4, 1);
                bus.WriteDoubleWord(startValue, periodCycles - 1);
                bus.WriteDoubleWord(channelControl, 3);

                // At 256,000,000/7 Hz, 25,600,000 slow-bus cycles take exactly 700 ms.
                // Rounding the PLL to 109,714,285 Hz would put this deadline 5 ns later.
                RunFor(deadline - 1);
                CheckPeriodicChannel0(0, false, "the PLL-derived timeout is pending one nanosecond before its deadline");
                RunFor(1);
                CheckPeriodicChannel0(periodCycles - 1, true, "the timer reloads and raises IRQ at the exact PLL-derived deadline");
            }

            public void CheckPeriodicGuestAcknowledge()
            {
                RunTrial(useBoundary: true);
                if(cpu.GetRuntimeCapabilities().Contains(" mmio_prefix_sync=1", StringComparison.Ordinal))
                {
                    RunTrial(useBoundary: false);
                }

                void RunTrial(bool useBoundary)
                {
                    const uint vectors = 0x20000000, entry = 0x20001000, stack = 0x20003000;
                    const uint startValue = PeriodicBase + 0x100, channelControl = PeriodicBase + 0x108;
                    const uint timerFlag = PeriodicBase + 0x10c, cpuMips = 10, instructionsBeforeWrite = 41;
                    const ulong period = 20_000;
                    var lastPrefixInstruction = useBoundary ? "b.n clear_tif" : "nop";
                    cpu.Reset();
                    cpu.IsHalted = true;
                    Equal(24_000_000, scu.SlowBusFrequency, "pTMR slow-bus reset frequency");
                    bus.WriteDoubleWord(PeriodicClock, 3);
                    bus.WriteDoubleWord(PeriodicClock, 1);
                    bus.WriteDoubleWord(startValue, 479); // 480 slow-bus cycles at 24 MHz.
                    bus.WriteDoubleWord(channelControl, 3);
                    bus.WriteDoubleWord(vectors, stack);
                    bus.WriteDoubleWord(vectors + 4, entry | 1);
                    cpu.VectorTableOffset = vectors;
                    cpu.PerformanceInMips = cpuMips;
                    cpu.AssembleBlock(entry, $@"
movw r0, #{timerFlag & 0xffff}
movt r0, #{timerFlag >> 16}
movs r1, #1
.rept {instructionsBeforeWrite - 4}
nop
.endr
{lastPrefixInstruction}
clear_tif:
str r1, [r0]
wfi
b .");

                    var armedAt = machine.ClockSource.CurrentValue.Ticks;
                    bus.WriteDoubleWord(PeriodicBase, 1);
                    RunFor(period);
                    Equal(1, bus.ReadDoubleWord(timerFlag), "The first pTMR0 timeout sets TIF before guest execution");
                    Expect(ptmr.Channel0.IsSet, "The first timeout asserts pTMR0 IRQ");

                    ulong? enteredAt = null, clearedAt = null, reassertedAt = null;
                    void RecordEntry(ICpuSupportingGdb _, ulong address)
                    {
                        cpu.SyncTime();
                        enteredAt ??= machine.ClockSource.CurrentValue.Ticks;
                    }
                    void RecordInterrupt(bool asserted)
                    {
                        var now = machine.ClockSource.CurrentValue.Ticks;
                        if(asserted)
                        {
                            reassertedAt ??= now;
                        }
                        else
                        {
                            clearedAt ??= now;
                        }
                    }

                    cpu.AddHook(entry, RecordEntry);
                    ptmr.Channel0.AddStateChangedHook(RecordInterrupt);
                    try
                    {
                        cpu.IsHalted = false;
                        cpu.TimeHandle.Enabled = true;
                        RunFor(period + 1_000);
                    }
                    finally
                    {
                        cpu.IsHalted = true;
                        ptmr.Channel0.RemoveStateChangedHook(RecordInterrupt);
                        cpu.RemoveHook(entry, RecordEntry);
                    }

                    Expect(enteredAt.HasValue && clearedAt.HasValue, "The guest reaches TFR W1C and deasserts pTMR0 IRQ");
                    var clearDelay = clearedAt - enteredAt;
                    var expectedDelay = 1000 * instructionsBeforeWrite / cpuMips;
                    Expect(clearDelay == expectedDelay,
                        $"pTMR0 TFR W1C takes effect at its instruction boundary, expected {expectedDelay} ns after entry, got {clearDelay} ns");
                    Expect(reassertedAt == armedAt + 2 * period, "TFR W1C preserves the next periodic IRQ deadline");
                    Equal(1, bus.ReadDoubleWord(timerFlag), "The second timeout sets TIF again");
                }
            }

            public void CheckPeriodicCurrentValue()
            {
                const ulong clockSource = 0x4007c000, clockDividers = clockSource + 4;
                const ulong startValue = PeriodicBase + 0x100, currentValue = PeriodicBase + 0x104;
                const ulong channelControl = PeriodicBase + 0x108;
                cpu.IsHalted = true;
                bus.WriteDoubleWord(clockSource, 3); // 12 MHz SIRC.
                bus.WriteDoubleWord(clockDividers, 0x00060204); // Core /7, fast bus /3, slow bus /5.
                bus.WriteDoubleWord(PeriodicClock, 1);
                bus.WriteDoubleWord(startValue, 1);
                bus.WriteDoubleWord(channelControl, 3);
                bus.WriteDoubleWord(PeriodicBase, 1);

                RunFor(333);
                bus.WriteDoubleWord(currentValue, uint.MaxValue);
                CheckPeriodicChannel0(uint.MaxValue, false, "the R/W TCV accepts its full range during a short period");
                Equal(1, bus.ReadDoubleWord(startValue), "writing TCV leaves the programmed TSV unchanged");
                RunFor(8_416);
                CheckPeriodicChannel0(uint.MaxValue, false, "the full-width TCV holds through the last nanosecond before the bus tick");
                RunFor(1);
                CheckPeriodicChannel0(uint.MaxValue - 1, false, "the full-width counter decrements at the original bus edge");

                RunFor(1);
                bus.WriteDoubleWord(currentValue, 4);
                RunFor(43_748);
                CheckPeriodicChannel0(0, false, "the programmed count reaches zero before the original fifth bus edge");
                RunFor(1);
                CheckPeriodicChannel0(1, true, "expiry on the original bus edge reloads the programmed TSV");
            }

            public void CheckPeriodicTimeoutBeforeTrigger()
            {
                const ulong startValue = PeriodicBase + 0x100, control0 = PeriodicBase + 0x108;
                const ulong flag0 = PeriodicBase + 0x10c, chainedStartValue = PeriodicBase + 0x110;
                const ulong chainedCurrentValue = PeriodicBase + 0x114, control1 = PeriodicBase + 0x118;
                cpu.IsHalted = true;
                bus.WriteDoubleWord(PeriodicClock, 1);
                bus.WriteDoubleWord(startValue, 5);
                bus.WriteDoubleWord(control0, 3);
                bus.WriteDoubleWord(chainedStartValue, 1);
                bus.WriteDoubleWord(control1, 6); // CHAIN and TIE set, TEN clear until the first trigger.

                uint flagOnTrigger = 0;
                ptmr.Trigger0.AddStateChangedHook(AcknowledgeAndEnableChain);
                try
                {
                    bus.WriteDoubleWord(PeriodicBase, 1);
                    RunFor(249);
                    CheckPeriodicChannel0(0, false, "the first timeout is still pending one nanosecond before the edge");
                    RunFor(1);
                    Equal(1, flagOnTrigger, "the timeout flag is already latched when its trigger is visible");
                    Equal(0, bus.ReadDoubleWord(flag0), "the trigger callback's W1C acknowledges the timeout");
                    Expect(!ptmr.Channel0.IsSet, "the acknowledged timeout leaves channel 0 IRQ low");
                    Equal(1, bus.ReadDoubleWord(chainedCurrentValue), "the newly enabled chain cannot consume the old timeout");
                }
                finally
                {
                    ptmr.Trigger0.RemoveStateChangedHook(AcknowledgeAndEnableChain);
                }

                RunFor(250);
                Equal(0, bus.ReadDoubleWord(chainedCurrentValue), "the next timeout advances the chain once");
                Expect(!ptmr.Channel1.IsSet, "one timeout remains in the new chain");
                RunFor(250);
                Equal(1, bus.ReadDoubleWord(chainedCurrentValue), "the second chained timeout reloads TSV");
                Expect(ptmr.Channel1.IsSet, "the second chained timeout raises channel 1 IRQ");

                void AcknowledgeAndEnableChain(bool high)
                {
                    if(!high) return;
                    flagOnTrigger = bus.ReadDoubleWord(flag0);
                    bus.WriteDoubleWord(flag0, 1);
                    bus.WriteDoubleWord(control1, 7);
                }
            }

            public void CheckPeriodicResetOnTrigger()
            {
                const ulong startValue = PeriodicBase + 0x100, control0 = PeriodicBase + 0x108;
                const ulong chainedStartValue = PeriodicBase + 0x110, chainedCurrentValue = PeriodicBase + 0x114;
                const ulong control1 = PeriodicBase + 0x118;
                cpu.IsHalted = true;
                bus.WriteDoubleWord(PeriodicClock, 1);
                bus.WriteDoubleWord(startValue, 5);
                bus.WriteDoubleWord(chainedStartValue, 0);
                bus.WriteDoubleWord(control0, 3);
                bus.WriteDoubleWord(control1, 7);
                uint pulses = 0, chainedPulses = 0;
                ptmr.Trigger0.AddStateChangedHook(RestartOnTrigger);
                ptmr.Trigger1.AddStateChangedHook(CountChainedTrigger);
                try
                {
                    bus.WriteDoubleWord(PeriodicBase, 1);
                    RunFor(249);
                    Equal(0, pulses, "the original trigger waits for its sixth clock edge");
                    RunFor(1);
                    Equal(1, pulses, "the first trigger has reset and restarted pTMR");
                    CheckPeriodicChannel0(11, false, "the expired run cannot set TIF on the restarted timer");
                    Equal(1, bus.ReadDoubleWord(chainedCurrentValue), "the expired run cannot advance the new chained timer");
                    Equal(0, chainedPulses, "reset suppresses the pending trigger from the expired chain");
                    CheckFlags(0, 0, 0, 0);
                    Expect(!ptmr.Channel1.IsSet, "the expired chain cannot assert an IRQ after reset");

                    RunFor(499);
                    CheckPeriodicChannel0(0, false, "the restarted timer reaches zero before its own timeout");
                    Equal(1, pulses, "the new trigger waits for its twelfth clock edge");
                    RunFor(1);
                    CheckPeriodicChannel0(11, true, "the restarted timer asserts IRQ at its own timeout");
                    Equal(2, pulses, "the restarted timer emits exactly one new trigger");
                    Equal(0, bus.ReadDoubleWord(chainedCurrentValue), "the new timeout advances the chain once");
                    Equal(0, chainedPulses, "the first trigger of the restarted run advances without expiring the chain");
                    Expect(!ptmr.Channel1.IsSet, "the chained channel still has one event left");

                    RunFor(500);
                    Equal(3, pulses, "the restarted timer emits its second trigger");
                    Equal(1, chainedPulses, "the restarted chain pulses on its own timeout");
                    Equal(1, bus.ReadDoubleWord(chainedCurrentValue), "the restarted chain reloads after its timeout");
                    CheckFlags(1, 1, 0, 0);
                    Expect(ptmr.Channel1.IsSet, "the restarted chain asserts its IRQ");
                }
                finally
                {
                    ptmr.Trigger0.RemoveStateChangedHook(RestartOnTrigger);
                    ptmr.Trigger1.RemoveStateChangedHook(CountChainedTrigger);
                }

                void RestartOnTrigger(bool level)
                {
                    if(!level || ++pulses != 1) return;
                    CheckFlags(1, 1, 0, 0);
                    bus.WriteDoubleWord(PeriodicClock, 3);
                    bus.WriteDoubleWord(PeriodicClock, 1);
                    bus.WriteDoubleWord(startValue, 11);
                    bus.WriteDoubleWord(chainedStartValue, 1);
                    bus.WriteDoubleWord(control0, 3);
                    bus.WriteDoubleWord(control1, 7);
                    bus.WriteDoubleWord(PeriodicBase, 1);
                }

                void CountChainedTrigger(bool level)
                {
                    if(level) chainedPulses++;
                }
            }

            public void CheckPeriodicQueuedTimeout(PeriodicRearm rearm)
            {
                const ulong start0 = PeriodicBase + 0x100, current0 = PeriodicBase + 0x104, control0 = PeriodicBase + 0x108;
                const ulong flag0 = PeriodicBase + 0x10c, start1 = PeriodicBase + 0x110;
                const ulong current1 = PeriodicBase + 0x114, control1 = PeriodicBase + 0x118, flag1 = PeriodicBase + 0x11c;
                cpu.IsHalted = true;
                bus.WriteDoubleWord(PeriodicClock, 3);
                bus.WriteDoubleWord(PeriodicClock, 1);
                bus.WriteDoubleWord(start0, 5);
                bus.WriteDoubleWord(start1, 5);
                bus.WriteDoubleWord(control0, 3);
                bus.WriteDoubleWord(control1, 3);

                uint pulses = 0;
                ptmr.Trigger0.AddStateChangedHook(RestartOnFirstTrigger);
                ptmr.Trigger1.AddStateChangedHook(RestartOnFirstTrigger);
                try
                {
                    bus.WriteDoubleWord(PeriodicBase, 1);
                    RunFor(249);
                    Equal(0, pulses, "both independent channels are still waiting for their sixth edge");
                    RunFor(1);
                    Equal(1, pulses, $"{rearm} discards the second queued timeout from the old run");
                    CheckFlags(0, 0, 0, 0);
                    Equal(11, bus.ReadDoubleWord(current1), "the restarted channel keeps its newly programmed count");
                    Expect(!ptmr.Channel0.IsSet && !ptmr.Channel1.IsSet, "the restart clears both IRQs");

                    RunFor(499);
                    Equal(0, bus.ReadDoubleWord(current1), "the restarted channel reaches zero before its own timeout");
                    Equal(1, pulses, "the restarted channel has emitted no early trigger");
                    RunFor(1);
                    Equal(2, pulses, "the restarted channel emits its trigger on its own twelfth edge");
                    CheckFlags(0, 1, 0, 0);
                    Expect(ptmr.Channel1.IsSet, "the restarted channel raises its own IRQ");
                    Equal(rearm == PeriodicRearm.CurrentValueWrite ? 5u : 11u, bus.ReadDoubleWord(current1),
                        "the restarted channel reloads TSV at the new deadline");
                }
                finally
                {
                    ptmr.Trigger0.RemoveStateChangedHook(RestartOnFirstTrigger);
                    ptmr.Trigger1.RemoveStateChangedHook(RestartOnFirstTrigger);
                }

                void RestartOnFirstTrigger(bool high)
                {
                    if(!high || ++pulses != 1) return;
                    if(rearm == PeriodicRearm.IPCReset)
                    {
                        bus.WriteDoubleWord(PeriodicClock, 3);
                        bus.WriteDoubleWord(PeriodicClock, 1);
                    }
                    else
                    {
                        bus.WriteDoubleWord(flag0, 1);
                        bus.WriteDoubleWord(flag1, 1);
                        if(rearm == PeriodicRearm.CurrentValueWrite)
                        {
                            bus.WriteDoubleWord(current0, 23);
                            bus.WriteDoubleWord(current1, 11);
                            return;
                        }
                        bus.WriteDoubleWord(PeriodicBase, 0);
                        bus.WriteDoubleWord(start0, 23);
                    }
                    bus.WriteDoubleWord(start1, 11);
                    bus.WriteDoubleWord(control1, 3);
                    bus.WriteDoubleWord(PeriodicBase, 1);
                }
            }

            public void CheckPeriodicQueuedTimeoutAfterGate(PeriodicRearm rearm)
            {
                const ulong start1 = PeriodicBase + 0x110, current1 = start1 + 4, flag1 = start1 + 12;
                cpu.IsHalted = true;
                bus.WriteDoubleWord(PeriodicClock, 3);
                bus.WriteDoubleWord(PeriodicClock, 1);
                bus.WriteDoubleWord(PeriodicBase + 0x100, 4);
                bus.WriteDoubleWord(start1, 4);
                bus.WriteDoubleWord(PeriodicBase + 0x108, 3);
                bus.WriteDoubleWord(start1 + 8, 3);
                uint firstPulses = 0, secondPulses = 0;
                ptmr.Trigger0.AddStateChangedHook(GateOnFirstTrigger);
                ptmr.Trigger1.AddStateChangedHook(CountSecondTrigger);
                try
                {
                    bus.WriteDoubleWord(PeriodicBase, 1);
                    // At 24 MHz the fifth edge rounds up to 209 ns. The fifteenth is exactly
                    // 625 ns, so restarting the phase on release would put it one ns late.
                    RunFor(208);
                    Equal(0, firstPulses, "neither channel has reached its fifth edge");
                    bus.WriteDoubleWord(start1, 9);
                    RunFor(1);
                    Equal(1, firstPulses, "channel 0 closes IPC90 at 209 ns");
                    RunFor(1_000);
                    Equal(0, secondPulses, "channel 1 waits for IPC90 to reopen");
                    CheckFlags(1, 0, 0, 0);
                    Expect(!ptmr.Channel1.IsSet, "channel 1 IRQ stays low while gated");

                    if(rearm == PeriodicRearm.CurrentValueWrite)
                    {
                        // Host-side TCV write while the guest bus is gated.
                        ptmr.WriteDoubleWord(0x114, 2);
                    }
                    else if(rearm == PeriodicRearm.IPCReset)
                    {
                        bus.WriteDoubleWord(PeriodicClock, 2);
                    }
                    bus.WriteDoubleWord(PeriodicClock, 1);
                    if(rearm == PeriodicRearm.IPCReset)
                    {
                        CheckFlags(0, 0, 0, 0);
                        bus.WriteDoubleWord(start1, 8);
                        bus.WriteDoubleWord(start1 + 8, 3);
                        bus.WriteDoubleWord(PeriodicBase, 1);
                    }
                    var pulsesAtRelease = rearm == PeriodicRearm.None ? 1u : 0u;
                    var firstFlag = rearm == PeriodicRearm.IPCReset ? 0u : 1u;
                    var (count, periodNs) = rearm switch
                    {
                        PeriodicRearm.CurrentValueWrite => (2u, 125UL),
                        PeriodicRearm.IPCReset => (8u, 375UL),
                        _ => (9u, 416UL),
                    };
                    Equal(pulsesAtRelease, secondPulses, $"{rearm} channel 1 trigger count at gate release");
                    CheckFlags(firstFlag, pulsesAtRelease, 0, 0);
                    Expect(ptmr.Channel1.IsSet == (rearm == PeriodicRearm.None), $"{rearm} channel 1 IRQ at gate release");
                    Equal(count, bus.ReadDoubleWord(current1), $"{rearm} channel 1 count at gate release");
                    bus.WriteDoubleWord(flag1, 1);
                    RunFor(periodNs - 1);
                    Equal(pulsesAtRelease, secondPulses, $"{rearm} no duplicate or obsolete trigger");
                    CheckFlags(firstFlag, 0, 0, 0);
                    Expect(!ptmr.Channel1.IsSet, "channel 1 IRQ remains acknowledged until the new deadline");
                    RunFor(1);
                    Equal(pulsesAtRelease + 1, secondPulses, $"{rearm} channel 1 expires after {periodNs} active ns");
                    CheckFlags(firstFlag, 1, 0, 0);
                    Expect(ptmr.Channel1.IsSet, "channel 1 IRQ asserts at its new deadline");
                    Equal(rearm == PeriodicRearm.IPCReset ? 8u : 9u, bus.ReadDoubleWord(current1),
                        $"{rearm} channel 1 reloads TSV at the new deadline");
                }
                finally
                {
                    ptmr.Trigger0.RemoveStateChangedHook(GateOnFirstTrigger);
                    ptmr.Trigger1.RemoveStateChangedHook(CountSecondTrigger);
                }

                void GateOnFirstTrigger(bool high)
                {
                    if(high && ++firstPulses == 1) bus.WriteDoubleWord(PeriodicClock, 0);
                }

                void CountSecondTrigger(bool high)
                {
                    if(high) secondPulses++;
                }
            }

            public void CheckPeriodicReset()
            {
                cpu.IsHalted = true;
                ConfigureTriggerCounter();
                bus.WriteDoubleWord(PeriodicClock, 1);
                ptmr.WriteDoubleWord(0x100, 5);
                ptmr.WriteDoubleWord(0x108, 3);
                ptmr.WriteDoubleWord(0x118, 7);
                ptmr.WriteDoubleWord(0x120, 9);
                ptmr.WriteDoubleWord(0x130, 10);
                ptmr.WriteDoubleWord(0, 1);
                RunFor(250);
                CheckFlags(1, 1, 0, 0);
                Expect(ptmr.Channel0.IsSet && ptmr.Channel1.IsSet, "both pTMR channel IRQs assert");
                Equal(1, TriggerCount(), "low-power timer counts the pTMR trigger");
                bus.WriteDoubleWord(PeriodicClock, 0);
                RunFor(1000);
                Equal(1, ptmr.ReadDoubleWord(0), "clock gating preserves pTMR control");
                Equal(5, ReadChannels(0x104)[0], "clock gating preserves pTMR channel 0 count");
                CheckFlags(1, 1, 0, 0);
                Equal(1, TriggerCount(), "clock gating stops new triggers");

                var observedReset = false;
                ptmr.Channel0.AddStateChangedHook(ObserveReset);
                try
                {
                    bus.WriteDoubleWord(PeriodicClock, 3);
                }
                finally
                {
                    ptmr.Channel0.RemoveStateChangedHook(ObserveReset);
                }
                Expect(observedReset, "the asserted channel 0 IRQ falls during module reset");
                CheckPeriodicResetRegisters("CTRL90.SWREN resets pTMR");
                Expect(!ptmr.Channel0.IsSet && !ptmr.Channel1.IsSet, "pTMR reset clears both IRQs");
                Equal(1, TriggerCount(), "pTMR reset preserves the low-power timer count");
                ptmr.WriteDoubleWord(0x100, 5);
                ptmr.WriteDoubleWord(0x104, 4);
                ptmr.WriteDoubleWord(0x108, 3);
                ptmr.WriteDoubleWord(0, 1);
                CheckPeriodicResetRegisters("pTMR ignores writes while held in reset");

                bus.WriteDoubleWord(PeriodicClock, 1);
                RunFor(1000);
                CheckFlags(0, 0, 0, 0);
                Equal(1, TriggerCount(), "reset release alone does not start pTMR");
                ptmr.WriteDoubleWord(0x100, 5);
                ptmr.WriteDoubleWord(0x108, 3);
                ptmr.WriteDoubleWord(0x118, 7);
                ptmr.WriteDoubleWord(0, 1);
                RunFor(249);
                Equal(0, ReadChannels(0x104)[0], "reprogrammed pTMR is one ns short of expiry");
                CheckFlags(0, 0, 0, 0);
                Equal(1, TriggerCount(), "low-power timer sees no trigger before expiry");
                RunFor(1);
                CheckFlags(1, 1, 0, 0);
                Expect(ptmr.Channel0.IsSet && ptmr.Channel1.IsSet, "pTMR reasserts both IRQs after reprogramming");
                Equal(2, TriggerCount(), "low-power timer sees the new pTMR trigger");

                void ObserveReset(bool high)
                {
                    if(high) return;
                    CheckPeriodicResetRegisters("all channel registers are reset when channel 0 IRQ falls");
                    observedReset = true;
                }
            }

            public void CheckWatchdogDeepSleep()
            {
                var nvic = (YuntuNVIC)machine["sysbus.nvic"];
                var rcu = (YuntuResetController)machine["sysbus.rcu"];
                var states = new List<(bool DeepSleep, uint Count, bool Irq)>();
                (bool DeepSleep, uint Count, bool Irq) Snapshot()
                    => (nvic.InDeepSleep.IsSet, wdg.ReadDoubleWord(0x14), wdg.IRQ.IsSet);

                // The SRAM reset handler enters WFI. The NMI handler branches to itself.
                bus.WriteDoubleWord(0x20000000, 0x20003000);
                bus.WriteDoubleWord(0x20000004, 0x20000101);
                bus.WriteDoubleWord(0x20000008, 0x20000121);
                bus.WriteWord(0x20000100, 0xbf30);
                bus.WriteDoubleWord(0x20000102, 0xe7fdbf00);
                bus.WriteWord(0x20000120, 0xe7fe);
                cpu.VectorTableOffset = 0x20000000;
                bus.WriteDoubleWord(0xe000ed10, 4);
                rcu.WriteDoubleWord(0, rcu.ReadDoubleWord(0));
                ConfigureWatchdog(12000, 0x15);

                At(20, () => { });
                At(100, () => states.Add(Snapshot()));
                At(200, () =>
                {
                    states.Add(Snapshot());
                    wdg.WriteDoubleWord(4, 0x11);
                });
                At(1300, () =>
                {
                    states.Add(Snapshot());
                    wdg.WriteDoubleWord(4, 0x15);
                    wdg.WriteDoubleWord(0x18, 1);
                    states.Add(Snapshot());
                });
                At(3300, () =>
                {
                    states.Add(Snapshot());
                    nvic.SetPendingIRQ(2);
                });
                At(3400, () => states.Add(Snapshot()));

                // The original firmware is unnecessary after the hardware reset under test.
                void HaltAfterReset(IMachine _) => cpu.IsHalted = true;
                machine.MachineReset += HaltAfterReset;
                try
                {
                    RunFor(4_500_000);
                }
                finally
                {
                    machine.MachineReset -= HaltAfterReset;
                }

                var diagnostic = string.Join(", ", states);
                Expect(states.Count == 6, $"expected six deep-sleep snapshots, got [{diagnostic}]");
                Expect(states[0] == states[1] && states[0].DeepSleep && !states[0].Irq,
                    $"watchdog pauses its first period in deep sleep, snapshots [{diagnostic}]");
                Expect(states[2].DeepSleep && states[2].Irq && states[3] == states[4] && states[3].DeepSleep && !states[3].Irq,
                    $"watchdog raises its first IRQ then pauses the second period, snapshots [{diagnostic}]");
                Expect(!states[5].DeepSleep && states[5].Count > 0 && states[5].Count < states[4].Count && !states[5].Irq,
                    $"NMI wakes the CPU and watchdog countdown resumes, snapshots [{diagnostic}]");
                Equal(0x40000, rcu.ReadDoubleWord(0), $"second watchdog expiry resets the MCU, snapshots [{diagnostic}]");
            }

            private void At(ulong microseconds, Action action)
                => machine.ScheduleAction(TimeInterval.FromMicroseconds(microseconds), _ => action());

            private void ConfigureChain()
            {
                var settings = new (uint Load, uint Mode)[] { (23, 1), (1, 5), (2, 5), (1, 7) };
                for(var channel = 0; channel < settings.Length; channel++)
                {
                    ptmr.WriteDoubleWord(0x100 + 16 * channel, settings[channel].Load);
                    ptmr.WriteDoubleWord(0x108 + 16 * channel, settings[channel].Mode);
                }
                ptmr.WriteDoubleWord(0, 3);
            }

            private void ConfigureTriggerCounter()
            {
                bus.WriteDoubleWord(0x4007d120, 1);
                bus.WriteDoubleWord(0x40048064, 17);
                bus.WriteDoubleWord(0x4005d004, 4);
                bus.WriteDoubleWord(0x4005d010, 0xffff);
                bus.WriteDoubleWord(0x4005d000, 2);
                bus.WriteDoubleWord(0x4005d000, 3);
            }

            private void ConfigureWatchdog(uint timeout, uint control)
            {
                wdg.WriteDoubleWord(0, 0xb631);
                wdg.WriteDoubleWord(0, 0xc278);
                wdg.WriteDoubleWord(0x0c, timeout);
                wdg.WriteDoubleWord(4, control);
            }

            private void PulseRtcInput(int count)
            {
                for(var i = 0; i < count; i++)
                {
                    gpioa.OnGPIO(7, true);
                    gpioa.OnGPIO(7, false);
                }
            }

            private uint TriggerCount()
            {
                lp.WriteDoubleWord(0x14, 0);
                return lp.ReadDoubleWord(0x18);
            }

            private uint[] ReadChannels(long firstOffset)
                => Enumerable.Range(0, 4).Select(channel => ptmr.ReadDoubleWord(firstOffset + 16 * channel)).ToArray();

            private void CheckFlags(params uint[] expected)
                => CheckChannels(ReadChannels(0x10c), expected, "pTMR flags");

            private void CheckPeriodicResetRegisters(string description)
            {
                Equal(0, ptmr.ReadDoubleWord(0), description);
                for(var offset = 0x100; offset < 0x140; offset += 4)
                {
                    Equal(0, ptmr.ReadDoubleWord(offset), $"{description}, channel register 0x{offset:x}");
                }
            }

            private void CheckPeriodicChannel0(uint count, bool irq, string description)
            {
                Equal(count, ptmr.ReadDoubleWord(0x104), description);
                Expect(ptmr.Channel0.IsSet == irq, $"{description}, expected pTMR channel 0 IRQ={irq}");
            }

            private void CheckWatchdog(uint count, bool irq, string description)
            {
                Equal(count, wdg.ReadDoubleWord(0x14), description);
                Expect(wdg.IRQ.IsSet == irq, $"{description}, expected watchdog IRQ={irq}");
            }

            private readonly IMachine machine;
            private readonly IBusController bus;
            private readonly YuntuCortexM cpu;
            private readonly YuntuPeriodicTimer ptmr;
            private readonly YuntuLowPowerTimer lp;
            private readonly YuntuRTC rtc;
            private readonly YuntuWatchdog wdg;
            private readonly YuntuSystemClock scu;
            private readonly YuntuGPIO gpioa;

            private const uint PeriodicBase = 0x4005a000;
            private const uint PeriodicClock = 0x4007d168;
        }

        private static void CheckChannels(uint[] actual, uint[] expected, string description)
            => Expect(actual.SequenceEqual(expected),
                $"{description}, expected [{string.Join(", ", expected)}], got [{string.Join(", ", actual)}]");

        private static void RunFor(ulong nanoseconds)
            => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(nanoseconds));

        private static void Equal(ulong expected, ulong actual, string description)
            => Expect(expected == actual, $"{description}, expected 0x{expected:x}, got 0x{actual:x}");

        private static void Expect(bool condition, string description)
        {
            if(!condition)
            {
                throw new RecoverableException(description);
            }
        }
    }
}
