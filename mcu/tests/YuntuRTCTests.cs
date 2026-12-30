using System;
using System.Collections.Generic;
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
    public static class YuntuRTCTests
    {
        public static void CheckYuntuRTC(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var fixture = new RTCFixture(machine);
            fixture.CheckDirectClockPads();
            fixture.CheckDividersAndExternalTrim();
            fixture.CheckExternalNegativeTrimWithoutClockOutput();
            fixture.CheckAlarmUsesPreIncrementSeconds();
            fixture.CheckInternalClockPhase();
            fixture.CheckInternalClockFrequencyChange();
            fixture.CheckResetDuringClockEvents();
            fixture.CheckSoftwareReset();
            fixture.CheckWatchdogResetRetention();
            fixture.CheckCounterWriteProtection();
            fixture.CheckOscillatorDisabledAtDirectEdge();
            fixture.CheckResetAtClockLoss();
            fixture.CheckDividerChangeAtSecondBoundary(changeRate: false);
            fixture.CheckDividerChangeAtSecondBoundary(changeRate: true);
            fixture.CheckOutputMuxChangeAtDividerEdge();
            Console.WriteLine("RTC clock output and compensation phase checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuRTCPowerDown(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new RTCFixture(machine).CheckPowerDownClockPhase(wakeOnAlarm: false);
            Console.WriteLine("RTC WKU routing and oscillator phase verified through PowerDown reset");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuRTCAlarmPowerDown(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new RTCFixture(machine).CheckPowerDownClockPhase(wakeOnAlarm: true);
            Console.WriteLine("RTC alarm wakes PowerDown through its independent WKU route");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuRTCOverflowPowerDown(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new RTCFixture(machine).CheckOverflowPowerDown();
            Console.WriteLine("RTC overflow autonomously wakes PowerDown through WKU.MER0");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuRTCAlarmDeepSleep(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new RTCFixture(machine).CheckAlarmDeepSleep();
            Console.WriteLine("RTC alarm resumes the guest after DeepSleep WFI through NVIC IRQ46");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuRTCGuestTiming(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new RTCFixture(machine).CheckGuestTiming();
            Console.WriteLine("RTC seconds interrupt follows the Cortex-M enable store");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuRTCAlarmAndEnableWrites(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new RTCFixture(machine).CheckAlarmAndEnableWrites();
            Console.WriteLine("RTC ALM and EN writes commit once and arm the first alarm");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuRTCGuestGateFault(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new RTCFixture(machine).CheckGuestGateFault();
            Console.WriteLine("RTC guest access faults with IPC96 closed while the RTC keeps running");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuRTCOverflow(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var fixture = new RTCFixture(machine);
            fixture.CheckOverflowRecovery();
            fixture.CheckAlarmAcknowledgedDuringSecondIRQ();
            fixture.CheckSoftwareResetDuringIRQDeassertion();
            Console.WriteLine("RTC rollover, alarm and overflow recovery checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuRTCClockInputPad(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new RTCFixture(machine).CheckClockInputPad();
            Console.WriteLine("RTC_CLKIN pad level and counting checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuRTCDebugHalt(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new RTCFixture(machine).CheckDebugHalt();
            Console.WriteLine("RTC DBGDIS controls external clock counting during debug halt");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuRTCCompensationRewrite(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var fixture = new RTCFixture(machine);
            fixture.CheckCompensationRewrite();
            fixture.CheckZeroCompensationInterval();
            Console.WriteLine("RTC compensation rewrite waits for the active interval");
            Environment.ExitCode = 0;
        }

        private sealed class RTCFixture
        {
            public RTCFixture(IMachine machine)
            {
                this.machine = machine;
                bus = machine.SystemBus;
                rtc = (YuntuRTC)machine["sysbus.rtc"];
                scu = (YuntuSystemClock)machine["sysbus.scu"];
                gpioa = (YuntuGPIO)machine["sysbus.gpioa"];
                gpioc = (YuntuGPIO)machine["sysbus.gpioc"];
                lowPowerTimer = (YuntuLowPowerTimer)machine["sysbus.lowPowerTimer"];
                scu.SetSxoscBypassClockFrequency(32_768);
            }

            public void CheckGuestTiming()
            {
                var cpu = (CortexM)machine["sysbus.cpu"];
                const uint vectors = 0x20000000, code = 0x20000400, observations = 0x20000800;
                bus.WriteDoubleWord(RTCClock, 1);
                bus.WriteDoubleWord(OscillatorControl, 1);
                bus.WriteDoubleWord(RtcAddress + Control, 0x10);
                bus.WriteDoubleWord(RtcAddress + InterruptEnable, 0x700 | SecondsFlag);
                bus.WriteDoubleWord(vectors, 0x20003000);
                bus.WriteDoubleWord(vectors + 4, code | 1);
                bus.WriteDoubleWord(observations, uint.MaxValue);
                bus.WriteDoubleWord(observations + 4, uint.MaxValue);

                cpu.PerformanceInMips = 1;
                cpu.AssembleBlock(code, $@"
ldr r0, ={RtcAddress}
ldr r4, ={observations}
movs r1, #1
movw r2, #2590
.rept 230
nop
.endr
str r1, [r0, #{Enable}]
wait:
nop
subs r2, r2, #1
bne wait
ldr r2, [r0, #{Flags}]
str r2, [r4]
.rept 65
nop
.endr
ldr r2, [r0, #{Flags}]
str r2, [r4, #4]
b .
");
                cpu.VectorTableOffset = vectors;

                ulong? start = null, firstIRQ = null;
                void RecordStart(ICpuSupportingGdb _, ulong address)
                {
                    cpu.SyncTime();
                    start = machine.ClockSource.CurrentValue.Ticks;
                }
                void RecordIRQ(bool asserted)
                {
                    if(asserted)
                    {
                        firstIRQ ??= machine.ClockSource.CurrentValue.Ticks;
                    }
                }

                cpu.AddHook(code, RecordStart);
                rtc.SecondIRQ.AddStateChangedHook(RecordIRQ);
                cpu.IsHalted = false;
                try
                {
                    RunFor(10_000_000);
                }
                finally
                {
                    cpu.IsHalted = true;
                    rtc.SecondIRQ.RemoveStateChangedHook(RecordIRQ);
                    cpu.RemoveHook(code, RecordStart);
                }

                Expect(start.HasValue && firstIRQ.HasValue, "guest must start and RTC must raise the first seconds IRQ");
                var irqDelay = firstIRQ.Value - start.Value;
                // 234 instructions precede the enable store and 256 SXOSC cycles precede SECIF.
                Expect(irqDelay >= 8_046_500 && irqDelay <= 8_047_500,
                    $"the first seconds interrupt follows the enable store by 256 SXOSC cycles, got {irqDelay} ns from entry");
                Expect(bus.ReadDoubleWord(observations) == 0, "the guest reads INTF before the first seconds event");
                Expect(bus.ReadDoubleWord(observations + 4) == SecondsFlag, "the guest reads the latched INTF after the event");
            }

            public void CheckAlarmAndEnableWrites()
            {
                const uint entry = 0x20000400, observations = 0x20000800;
                const uint initialSeconds = 100, alarmFlag = 2, unlock = 1 << 4;
                const ulong oneSecond = 1_000_000_000;
                const ulong instructionsBeforeEnable = 60;
                const int timingTolerance = 100;
                var cpu = (YuntuCortexM)machine["sysbus.cpu"];
                var writes = new List<(long Offset, uint Value)>();

                bus.WriteDoubleWord(RTCClock, 1);
                bus.WriteDoubleWord(OscillatorControl, 1);
                rtc.WriteDoubleWord(Control, 1);
                rtc.WriteDoubleWord(Control, unlock);
                rtc.WriteDoubleWord(Seconds, initialSeconds);
                rtc.WriteDoubleWord(Alarm, initialSeconds - 1);
                rtc.WriteDoubleWord(InterruptEnable, alarmFlag);
                bus.WriteDoubleWord(observations, uint.MaxValue);
                cpu.AssembleBlock(entry, $@"
movw r0, #0x{(RtcAddress + Alarm) & 0xffff:x}
movt r0, #0x{RtcAddress >> 16:x}
movs r1, #{initialSeconds}
movs r2, #1
movw r4, #0x{observations & 0xffff:x}
movt r4, #0x{observations >> 16:x}
.rept {instructionsBeforeEnable - 6}
nop
.endr
stmia.w r0!, {{r1-r2}}
str.n r0, [r4]
wait_for_monitor:
nop
b.n wait_for_monitor");

                ulong? enteredAt = null, alarmAt = null;
                void RecordEntry(ICpuSupportingGdb _, ulong address)
                {
                    cpu.SyncTime();
                    enteredAt ??= machine.ClockSource.CurrentValue.Ticks;
                }
                uint RecordWrite(uint value, long offset)
                {
                    writes.Add((offset, value));
                    return value;
                }
                void RecordAlarm(bool high)
                {
                    if(high)
                    {
                        alarmAt ??= machine.ClockSource.CurrentValue.Ticks;
                    }
                }

                cpu.PerformanceInMips = 10;
                cpu.SP = 0x20003000;
                cpu.PC = entry | 1;
                cpu.AddHook(entry, RecordEntry);
                bus.SetHookBeforePeripheralWrite<uint>(rtc, RecordWrite);
                rtc.IRQ.AddStateChangedHook(RecordAlarm);
                try
                {
                    cpu.IsHalted = false;
                    RunFor(12_000);
                    cpu.IsHalted = true;

                    Expect(enteredAt.HasValue, "guest reaches the RTC alarm setup");
                    Expect(writes.Count == 2, $"ALM and EN commit once each, got {string.Join(", ", writes)}");
                    Expect(writes[0] == (Alarm, initialSeconds) && writes[1] == (Enable, 1u), "ALM is programmed before EN starts the RTC");
                    Expect(bus.ReadDoubleWord(observations) == RtcAddress + Alarm + 8, "guest writes back the address after both stores");
                    Expect(rtc.ReadDoubleWord(Alarm) == initialSeconds && rtc.ReadDoubleWord(Enable) == 1,
                        "guest programs the expected alarm and starts the RTC");

                    // The calendar increments after 32,768 SXOSC cycles from the enable store.
                    var deadline = enteredAt.Value + 100 * instructionsBeforeEnable + oneSecond;
                    RunFor(deadline - 2 * timingTolerance - machine.ClockSource.CurrentValue.Ticks);
                    Expect(!alarmAt.HasValue && rtc.ReadDoubleWord(Seconds) == initialSeconds && rtc.ReadDoubleWord(Flags) == 0,
                        "alarm and seconds remain pending before the first full RTC second");
                    RunFor(4 * timingTolerance);
                    Expect(alarmAt.HasValue && alarmAt.Value >= deadline - timingTolerance && alarmAt.Value <= deadline + timingTolerance,
                        $"first alarm follows EN by one second, expected near {deadline} ns, got {alarmAt} ns");
                    Expect(rtc.IRQ.IsSet && rtc.ReadDoubleWord(Flags) == (alarmFlag | SecondsFlag)
                        && rtc.ReadDoubleWord(Seconds) == initialSeconds + 1, "the first increment asserts the programmed alarm");
                }
                finally
                {
                    cpu.IsHalted = true;
                    cpu.RemoveHook(entry, RecordEntry);
                    bus.SetHookBeforePeripheralWrite<uint>(rtc, null);
                    rtc.IRQ.RemoveStateChangedHook(RecordAlarm);
                }
            }

            public void CheckGuestGateFault()
            {
                const uint vectors = 0x20000000, entry = 0x20001000, handler = 0x20001100, results = 0x20002000;
                const ulong alarm = RtcAddress + Alarm, faultStatus = 0xe000ed28;
                const uint newAlarm = 119;
                var cpu = (CortexM)machine["sysbus.cpu"];
                bus.WriteDoubleWord(RTCClock, 1);
                bus.WriteDoubleWord(OscillatorControl, 1);
                bus.WriteDoubleWord(RtcAddress + Control, 0x10);
                bus.WriteDoubleWord(RtcAddress + InterruptEnable, 0x700 | SecondsFlag);
                bus.WriteDoubleWord(RtcAddress + Enable, 1);
                bus.WriteDoubleWord(RTCClock, 0);
                Expect(bus.ReadDoubleWord(RTCClock) == 0 && bus.ReadDoubleWord(alarm) == 0 && !rtc.SecondIRQ.IsSet,
                    "RTC bus gate is closed, ALM is zero and its first oscillator event is pending");
                bus.WriteDoubleWord(vectors, 0x20003000);
                bus.WriteDoubleWord(vectors + 4, entry | 1);
                bus.WriteDoubleWord(vectors + 12, handler | 1);
                cpu.AssembleBlock(entry, $@"
ldr r0, ={alarm}
movs r1, #{newAlarm}
str.n r1, [r0]
ldr r2, ={results}
ldr r3, ={RTCClock}
movs r1, #1
str r1, [r3]
ldr r1, [r0]
str r1, [r2, #12]
movs r1, #{newAlarm}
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
                RunFor(8_000_000);
                Expect(bus.ReadDoubleWord(RTCClock) == 0 && rtc.SecondIRQ.IsSet &&
                    (bus.ReadDoubleWord(RtcAddress + Flags) & SecondsFlag) != 0,
                    "the independent SXOSC advances to the first RTC seconds event with IPC96 closed");
                cpu.IsHalted = false;
                cpu.TimeHandle.Enabled = true;
                RunFor(1_000_000);

                var ipsr = bus.ReadDoubleWord(results);
                var cfsr = bus.ReadDoubleWord(results + 4);
                var bfar = bus.ReadDoubleWord(results + 8);
                var beforeReopenedWrite = bus.ReadDoubleWord(results + 12);
                var afterReopenedWrite = bus.ReadDoubleWord(results + 16);
                Expect(ipsr == 3 && (cfsr & 0xff00) == 0x8200 && bfar == alarm,
                    $"the closed-gate store raises a precise HardFault at RTC.ALM, observed IPSR=0x{ipsr:x}, " +
                    $"CFSR=0x{cfsr:x}, BFAR=0x{bfar:x}, ALM after reopening=0x{beforeReopenedWrite:x}, " +
                    $"ALM after second store=0x{afterReopenedWrite:x}, PC=0x{cpu.PC.RawValue:x}");
                Expect(beforeReopenedWrite == 0, "the faulting store preserves RTC.ALM");
                Expect(bus.ReadDoubleWord(RTCClock) == 1 && afterReopenedWrite == newAlarm,
                    "the guest reopens IPC96 and the repeated store updates RTC.ALM");
            }

            public void CheckDirectClockPads()
            {
                bus.WriteDoubleWord(RtcAddress + Seconds, 100);
                bus.WriteDoubleWord(RtcAddress + Control, 0x1a);
                gpioc.OnGPIO(4, true);
                bus.WriteDoubleWord(PinControlC4, 0x300);
                gpioa.OnGPIO(7, true);
                Expect(Pads == 0 && rtc.ReadDoubleWord(Seconds) == 100, "direct clock with input pin disconnected");
                bus.WriteDoubleWord(PinControlA7, 0x400);
                Expect(Pads == 0x10, "direct clock on PC4");
                bus.WriteDoubleWord(PinControlC5, 0x300);
                Expect(Pads == 0x30, "direct clock on PC4 and PC5");
                gpioa.OnGPIO(7, false);
                Expect(Pads == 0, "falling external edge");
                bus.WriteDoubleWord(PinControlC4, 0x100);
                Expect(Pads == 0x10, "PC4 external GPIO retained when pad disconnects from RTC");
                gpioc.OnGPIO(4, false);
                bus.WriteDoubleWord(PinControlC4, 0x300);
                bus.WriteDoubleWord(RtcAddress + Control, 0x18);
                bus.WriteDoubleWord(OscillatorControl, 9);
                RunFor(15_258);
                Expect(Pads == 0, "SXOSC before its first half-cycle");
                RunFor(1);
                Expect(Pads == 0x30, "SXOSC first rising edge");
                RunFor(137_328);
                Expect(Pads == 0x30, "SXOSC one nanosecond before the tenth edge");
                RunFor(1);
                Expect(Pads == 0 && rtc.ReadDoubleWord(Seconds) == 100 && rtc.ReadDoubleWord(Enable) == 0,
                    "direct SXOSC output while the seconds counter is disabled");

                bus.WriteDoubleWord(PinControlC4, 0x100);
                bus.WriteDoubleWord(PinControlC5, 0x100);
                RunFor(17_412);
                Expect(Pads == 0, "direct clock hidden while neither pad is routed");
                bus.WriteDoubleWord(PinControlC4, 0x300);
                bus.WriteDoubleWord(PinControlC5, 0x300);
                Expect(Pads == 0x30, "remux immediately exposes the live oscillator level");
                RunFor(13_105);
                Expect(Pads == 0x30, "remux keeps the remaining nanoseconds of the same half-cycle");
                RunFor(1);
                Expect(Pads == 0, "both remuxed pads fall at the original oscillator edge");

                RunFor(15_259);
                Expect(Pads == 0x30, "direct clock reaches its next rising edge");
                bus.WriteDoubleWord(OscillatorControl, 0);
                RunFor(40_000);
                Expect(Pads == 0, "stopped SXOSC keeps the direct output low");
                bus.WriteDoubleWord(OscillatorControl, 9);
                RunFor(15_258);
                Expect(Pads == 0, "restarting SXOSC begins a new half-cycle");
                RunFor(1);
                Expect(Pads == 0x30, "restarted SXOSC reaches its first rising edge");

                scu.SetSxoscBypassClockFrequency(32_000);
                RunFor(15_624);
                Expect(Pads == 0, "direct output is low before the first edge from the replacement clock");
                RunFor(1);
                Expect(Pads == 0x30, "the supplied 32 kHz bypass clock reaches both pads after 15,625 ns");
                RunFor(15_625);
                Expect(Pads == 0, "the direct output follows the falling edge of the supplied bypass clock");
                scu.SetSxoscBypassClockFrequency(32_768);
            }

            public void CheckDividersAndExternalTrim()
            {
                bus.WriteDoubleWord(RtcAddress + Control, 0x10);
                bus.WriteDoubleWord(LowPowerTimerClock, 1);
                bus.WriteDoubleWord(LowPowerTimerTrigger, 44);
                bus.WriteDoubleWord(LowPowerTimerAddress + 0x04, 4);
                bus.WriteDoubleWord(LowPowerTimerAddress + 0x10, 0xffff);
                bus.WriteDoubleWord(LowPowerTimerAddress, 2);
                bus.WriteDoubleWord(LowPowerTimerAddress, 3);
                bus.WriteDoubleWord(RtcAddress + Control, 0x1e);
                for(var divider = 0; divider < 8; divider++)
                {
                    CheckDivider(divider);
                }

                bus.WriteDoubleWord(RtcAddress + Enable, 0);
                bus.WriteDoubleWord(RtcAddress + Seconds, 100);
                bus.WriteDoubleWord(RtcAddress + Alarm, 100);
                bus.WriteDoubleWord(RtcAddress + Compensation, 0x17f);
                bus.WriteDoubleWord(RtcAddress + InterruptEnable, 0x707);
                bus.WriteDoubleWord(RtcAddress + Enable, 1);
                var events = CompareEvents();
                Pulse(32_640);
                Expect(Pads == 0x30 && CompareEvents() == events + 127 && rtc.ReadDoubleWord(Seconds) == 100
                    && rtc.ReadDoubleWord(Compensation) == 0x017f017f, "positive trim before alarm and final divider edge");
                Pulse(1);
                Expect(Pads == 0 && rtc.ReadDoubleWord(Seconds) == 101 && rtc.IRQ.IsSet
                    && rtc.ReadDoubleWord(Compensation) == 0x17f && CompareEvents() == events + 128,
                    "positive trim final divider edge, alarm IRQ and TMU event");

                bus.WriteDoubleWord(RtcAddress + Compensation, 0x80);
                Pulse(32_767);
                Expect(Pads == 0x30 && rtc.ReadDoubleWord(Seconds) == 101, "negative trim before the next second");
                Pulse(1);
                Expect(Pads == 0 && rtc.ReadDoubleWord(Seconds) == 102 && rtc.ReadDoubleWord(Compensation) == 0x800080,
                    "negative trim takes effect after the untrimmed second");
                Pulse(32_895);
                Expect(Pads == 0x30 && rtc.ReadDoubleWord(Seconds) == 102, "negative trim one edge before expiration");
                Pulse(1);
                Expect(Pads == 0 && rtc.ReadDoubleWord(Seconds) == 103, "negative trim extends the last divider interval");
            }

            public void CheckClockInputPad()
            {
                const uint rtcClockInput = 0x400, pullDown = 2, pullUp = 3;
                const uint externalClockOutputAndUnlock = 0x1a;
                bus.WriteDoubleWord(PinControlC4, 0x300);
                bus.WriteDoubleWord(PinControlC5, 0x300);
                bus.WriteDoubleWord(PinControlA7, rtcClockInput | pullDown);
                rtc.WriteDoubleWord(Control, externalClockOutputAndUnlock);
                rtc.WriteDoubleWord(Seconds, 100);
                rtc.WriteDoubleWord(Enable, 1);
                Expect(Pads == 0, "direct RTC_CLKOUT follows pulled-down RTC_CLKIN");

                bus.WriteDoubleWord(PinControlA7, rtcClockInput | pullUp);
                Expect(Pads == 0x30, "direct RTC_CLKOUT follows pulled-up RTC_CLKIN");
                gpioa.OnGPIO(7, false);
                Expect(Pads == 0, "the first external low drive overrides the internal pull-up");

                Pulse(32_766);
                Expect(rtc.ReadDoubleWord(Seconds) == 100, "one input cycle remains after the pull-up edge and external pulses");
                gpioa.OnGPIO(7, true);
                Expect(rtc.ReadDoubleWord(Seconds) == 101 && Pads == 0x30,
                    "the 32,768th rising edge increments SEC and appears at both output pads");
                bus.WriteDoubleWord(PinControlA7, rtcClockInput | pullDown);
                Expect(Pads == 0x30, "an actively driven high input overrides the pull-down");
            }

            public void CheckDebugHalt()
            {
                const uint dhcsr = 0xe000edf0, debugKey = 0xa05f0000;
                const uint debugEnable = 1, haltRequest = 1 << 1, halted = 1 << 17;
                const uint externalClockAndUnlock = 0x12, debugDisable = 1 << 5;
                const uint rtcClockInputWithPullDown = 0x402;
                const int edgesBeforeSecond = 32_767;
                var cpu = (YuntuCortexM)machine["sysbus.cpu"];
                var architecturalHalt = cpu.GetRuntimeCapabilities().Contains(" architectural_debug_halt=1", StringComparison.Ordinal);
                var wasHalted = cpu.IsHalted;
                try
                {
                    cpu.IsHalted = false;
                    bus.WriteDoubleWord(RTCClock, 1);
                    bus.WriteDoubleWord(PinControlA7, rtcClockInputWithPullDown);
                    bus.WriteDoubleWord(RtcAddress + Control, externalClockAndUnlock);
                    bus.WriteDoubleWord(RtcAddress + Seconds, 100);
                    bus.WriteDoubleWord(RtcAddress + InterruptEnable, SecondsFlag);
                    bus.WriteDoubleWord(RtcAddress + Enable, 1);

                    Pulse(edgesBeforeSecond);
                    Expect(bus.ReadDoubleWord(RtcAddress + Seconds) == 100 && !rtc.SecondIRQ.IsSet,
                        "one input edge remains before the first second interrupt");
                    SetDebugHalt(true);
                    Pulse(1);
                    Expect(bus.ReadDoubleWord(RtcAddress + Seconds) == 101 && rtc.SecondIRQ.IsSet,
                        "DBGDIS clear allows the final edge and seconds interrupt during Debug state");
                    SetDebugHalt(false);
                    ClearSecondsFlag();

                    bus.WriteDoubleWord(RtcAddress + Control, externalClockAndUnlock | debugDisable);
                    Pulse(edgesBeforeSecond);
                    Expect(bus.ReadDoubleWord(RtcAddress + Seconds) == 101 && !rtc.SecondIRQ.IsSet,
                        "one input edge remains before the second increment");
                    SetDebugHalt(true);
                    Pulse(2);
                    Expect(bus.ReadDoubleWord(RtcAddress + Seconds) == 101 && !rtc.SecondIRQ.IsSet,
                        "DBGDIS set freezes the count and seconds interrupt during Debug state");
                    SetDebugHalt(false);
                    Pulse(1);
                    Expect(bus.ReadDoubleWord(RtcAddress + Seconds) == 102 && rtc.SecondIRQ.IsSet,
                        "the first input edge after resume completes the preserved second");
                }
                finally
                {
                    if(architecturalHalt)
                    {
                        bus.WriteDoubleWord(dhcsr, debugKey);
                    }
                    cpu.IsHalted = wasHalted;
                }

                void SetDebugHalt(bool halt)
                {
                    if(architecturalHalt)
                    {
                        bus.WriteDoubleWord(dhcsr, debugKey | debugEnable | (halt ? haltRequest : 0));
                        Expect(((bus.ReadDoubleWord(dhcsr) & halted) != 0) == halt, "DHCSR reports the requested Debug state");
                    }
                    else
                    {
                        cpu.IsHalted = halt;
                    }
                    Expect(cpu.DebugHalt.IsSet == halt, "the CPU drives the debug input connected to the RTC");
                }
            }

            public void CheckExternalNegativeTrimWithoutClockOutput()
            {
                const uint softwareReset = 1, externalClockAndUnlock = 0x12, alarmFlag = 2;
                bus.WriteDoubleWord(PinControlA7, 0x400);
                rtc.WriteDoubleWord(Control, softwareReset);
                rtc.WriteDoubleWord(Control, externalClockAndUnlock);
                rtc.WriteDoubleWord(Seconds, 100);
                rtc.WriteDoubleWord(Alarm, 100);
                rtc.WriteDoubleWord(Compensation, 0x80); // Signed -128 extends the interval to 32,896 input cycles.
                rtc.WriteDoubleWord(InterruptEnable, alarmFlag | SecondsFlag);
                rtc.WriteDoubleWord(Enable, 1);
                Pulse(32_895);
                Expect(rtc.ReadDoubleWord(Seconds) == 100 && !rtc.IRQ.IsSet && !rtc.SecondIRQ.IsSet && Pads == 0,
                    "the external clock reaches 32,895 rising edges without advancing the compensated second");
                Pulse(1);
                Expect(rtc.ReadDoubleWord(Seconds) == 101 && rtc.ReadDoubleWord(Flags) == (alarmFlag | SecondsFlag)
                    && rtc.IRQ.IsSet && rtc.SecondIRQ.IsSet && Pads == 0,
                    "the 32,896th rising edge advances the second and signals both IRQs with CLKOUT disabled");
            }

            public void CheckCompensationRewrite()
            {
                const uint unlock = 1 << 4;
                const uint initial = 0x08fc, replacement = 1;
                const ulong firstSecond = 1_000_122_071, writeAt = 500_000_000;
                bus.WriteDoubleWord(OscillatorControl, 1);
                bus.WriteDoubleWord(RtcAddress + Control, unlock);
                bus.WriteDoubleWord(RtcAddress + Seconds, 100);
                // The IPK programs a nine-second interval with -4 ticks, then updates compensation while running.
                bus.WriteDoubleWord(RtcAddress + Compensation, initial);
                bus.WriteDoubleWord(RtcAddress + Enable, 1);
                RunFor(writeAt);
                var before = bus.ReadDoubleWord(RtcAddress + Compensation);
                bus.WriteDoubleWord(RtcAddress + Compensation, (before & 0xffff0000) | replacement);
                Expect(bus.ReadDoubleWord(RtcAddress + Compensation) == 0x08fc0001,
                    "CMP exposes the new configuration and the old active calibration");

                RunFor(firstSecond - writeAt - 1);
                Expect(rtc.ReadDoubleWord(Seconds) == 100, "the first second still needs all 32,772 cycles of the old trim");
                RunFor(1);
                Expect(rtc.ReadDoubleWord(Seconds) == 101 && rtc.ReadDoubleWord(Compensation) == 0x07000001,
                    "the first second ends with seven untrimmed seconds left before the last one");

                RunFor(7_999_999_999);
                Expect(rtc.ReadDoubleWord(Seconds) == 108 && rtc.ReadDoubleWord(Compensation) == replacement,
                    "the last untrimmed second in the old window still uses the full oscillator period");
                RunFor(1);
                Expect(rtc.ReadDoubleWord(Seconds) == 109 && rtc.ReadDoubleWord(Compensation) == 0x00010001,
                    "the next window loads the new one-second interval and trim");

                RunFor(999_969_481);
                Expect(rtc.ReadDoubleWord(Seconds) == 109, "the new second has not yet consumed 32,767 cycles");
                RunFor(1);
                Expect(rtc.ReadDoubleWord(Seconds) == 110, "the new trim shortens the second by one cycle");
            }

            public void CheckZeroCompensationInterval()
            {
                const uint softwareReset = 1, unlock = 1u << 4;
                const uint interval = 3u << 8, intervalCounter = 3u << 24;
                bus.WriteDoubleWord(RtcAddress + Control, softwareReset);
                bus.WriteDoubleWord(RtcAddress + Control, unlock);
                bus.WriteDoubleWord(RtcAddress + Seconds, 100);
                bus.WriteDoubleWord(RtcAddress + Compensation, interval);
                bus.WriteDoubleWord(RtcAddress + Enable, 1);
                Expect(rtc.ReadDoubleWord(Compensation) == (interval | intervalCounter),
                    "enabling RTC loads CMPIVS and leaves CMPVS zero with CMPV zero");

                RunFor(2_000_000_000);
                Expect(rtc.ReadDoubleWord(Seconds) == 102, "zero compensation preserves the nominal second period");
                Expect(rtc.ReadDoubleWord(Compensation) == (interval | intervalCounter),
                    "CMPIVS does not decrement while CMPV is zero");

                const uint nonzeroTrim = (2u << 8) | 1;
                bus.WriteDoubleWord(RtcAddress + Compensation, nonzeroTrim);
                Expect(rtc.ReadDoubleWord(Compensation) == (nonzeroTrim | intervalCounter),
                    "programming nonzero trim leaves the current second untrimmed");
                RunFor(999_999_999);
                Expect(rtc.ReadDoubleWord(Compensation) == (nonzeroTrim | intervalCounter),
                    "nonzero trim waits for the next seconds boundary");
                RunFor(1);
                Expect(rtc.ReadDoubleWord(Compensation) == 0x02010201,
                    "the next seconds boundary starts the new compensation interval");

                bus.WriteDoubleWord(RtcAddress + Compensation, interval);
                Expect(rtc.ReadDoubleWord(Compensation) == 0x02010300,
                    "a pending zero does not change the current trim or interval counter");
                RunFor(2_000_000_000);
                Expect(rtc.ReadDoubleWord(Compensation) == interval,
                    "the buffered zero allows the active interval counter to reach zero");
                RunFor(1_000_000_000);
                Expect(rtc.ReadDoubleWord(Compensation) == (interval | intervalCounter),
                    "the new zero trim and interval load when the previous interval completes");
            }

            public void CheckAlarmUsesPreIncrementSeconds()
            {
                const uint softwareReset = 1, externalClockAndUnlock = 0x12, alarmFlag = 2;
                rtc.WriteDoubleWord(Control, softwareReset);
                rtc.WriteDoubleWord(Control, externalClockAndUnlock);
                rtc.WriteDoubleWord(Seconds, 100);
                rtc.WriteDoubleWord(Alarm, 101);
                rtc.WriteDoubleWord(InterruptEnable, alarmFlag | SecondsFlag);
                rtc.WriteDoubleWord(Enable, 1);

                Pulse(32_768);
                Expect(rtc.ReadDoubleWord(Seconds) == 101 && !rtc.IRQ.IsSet && (rtc.ReadDoubleWord(Flags) & alarmFlag) == 0,
                    "the increment that makes SEC equal to ALM does not signal the alarm");
                Pulse(32_767);
                Expect(rtc.ReadDoubleWord(Seconds) == 101 && !rtc.IRQ.IsSet,
                    "the alarm waits for the next increment even while SEC equals ALM");
                Pulse(1);
                Expect(rtc.ReadDoubleWord(Seconds) == 102 && rtc.ReadDoubleWord(Flags) == (alarmFlag | SecondsFlag) &&
                    rtc.IRQ.IsSet && rtc.SecondIRQ.IsSet, "the increment from matching SEC signals the alarm and second");
                // The IPK alarm helper writes ALM followed by INTF=0.
                rtc.WriteDoubleWord(Alarm, 102);
                rtc.WriteDoubleWord(Flags, 0);
                Expect(!rtc.IRQ.IsSet && rtc.ReadDoubleWord(Flags) == SecondsFlag && rtc.SecondIRQ.IsSet,
                    "the firmware alarm acknowledgment leaves the unarmed SECIF and its IRQ pending");
                ClearSecondsFlag();
                Expect(rtc.ReadDoubleWord(Flags) == 0 && !rtc.SecondIRQ.IsSet,
                    "the seconds interrupt has its own write-one then write-zero acknowledgment");
            }

            public void CheckOverflowRecovery()
            {
                const uint unlock = 1 << 4, overflowFlag = 1, alarmFlag = 2;
                const uint allFlags = overflowFlag | alarmFlag | SecondsFlag;
                bus.WriteDoubleWord(OscillatorControl, 1);
                rtc.WriteDoubleWord(Control, unlock);
                rtc.WriteDoubleWord(Seconds, uint.MaxValue);
                rtc.WriteDoubleWord(Alarm, uint.MaxValue);
                rtc.WriteDoubleWord(InterruptEnable, allFlags);
                rtc.WriteDoubleWord(Enable, 1);

                RunFor(999_999_999);
                Expect(rtc.ReadDoubleWord(Seconds) == uint.MaxValue && rtc.ReadDoubleWord(Flags) == 0,
                    "matching SEC and ALM alone does not set any flags before the wrap");
                RunFor(1);
                Expect(rtc.ReadDoubleWord(Seconds) == 0 && rtc.ReadDoubleWord(Flags) == allFlags &&
                    rtc.IRQ.IsSet && rtc.SecondIRQ.IsSet, "the wrap latches overflow, alarm and second together");

                ClearSecondsFlag();
                rtc.WriteDoubleWord(Seconds, 40);
                rtc.WriteDoubleWord(Flags, overflowFlag | alarmFlag);
                RunFor(1_000_000_000);
                Expect(rtc.ReadDoubleWord(Seconds) == 0 && rtc.ReadDoubleWord(Flags) == (overflowFlag | alarmFlag) &&
                    rtc.IRQ.IsSet && !rtc.SecondIRQ.IsSet, "overflow stops SEC and a write of one only arms its clear");
                rtc.WriteDoubleWord(Flags, 0);
                Expect(rtc.ReadDoubleWord(Flags) == alarmFlag && rtc.IRQ.IsSet,
                    "the falling write clears only OVFIF and the shared IRQ remains pending for ALMIF");
                rtc.WriteDoubleWord(Alarm, 10);
                Expect(!rtc.IRQ.IsSet && rtc.ReadDoubleWord(Flags) == 0, "only writing ALM acknowledges ALMIF");
                RunFor(1_000_000_000);
                Expect(rtc.ReadDoubleWord(Seconds) == 1 && rtc.SecondIRQ.IsSet,
                    "clearing overflow resumes the counter with EN still set");

                rtc.WriteDoubleWord(Enable, 0);
                rtc.WriteDoubleWord(Seconds, uint.MaxValue);
                ClearSecondsFlag();
                rtc.WriteDoubleWord(Enable, 1);
                RunFor(1_000_000_000);
                Expect(rtc.ReadDoubleWord(Flags) == (overflowFlag | SecondsFlag), "the next wrap has no alarm match");
                rtc.WriteDoubleWord(Enable, 0);
                rtc.WriteDoubleWord(Seconds, 42);
                Expect(rtc.ReadDoubleWord(Seconds) == 42 && rtc.ReadDoubleWord(Flags) == SecondsFlag &&
                    !rtc.IRQ.IsSet && rtc.SecondIRQ.IsSet, "a valid SEC write clears overflow independently of SECIF");
            }

            public void CheckAlarmAcknowledgedDuringSecondIRQ()
            {
                const uint softwareReset = 1, unlock = 1u << 4, alarmFlag = 2;
                const uint alarmAndSecond = alarmFlag | SecondsFlag;
                bus.WriteDoubleWord(OscillatorControl, 1);
                rtc.WriteDoubleWord(Control, softwareReset);
                rtc.WriteDoubleWord(Control, unlock);
                rtc.WriteDoubleWord(Seconds, 100);
                rtc.WriteDoubleWord(Alarm, 100);
                rtc.WriteDoubleWord(InterruptEnable, alarmAndSecond);
                var acknowledged = false;
                rtc.SecondIRQ.AddStateChangedHook(AcknowledgeAlarm);
                try
                {
                    rtc.WriteDoubleWord(Enable, 1);
                    RunFor(999_999_999);
                    Expect(!acknowledged && rtc.ReadDoubleWord(Flags) == 0,
                        "both RTC flags stay clear until the first increment");
                    RunFor(1);
                    Expect(acknowledged && rtc.ReadDoubleWord(Flags) == SecondsFlag && rtc.SecondIRQ.IsSet,
                        "the ALM write inside the second IRQ clears only ALMIF");
                    Expect(!rtc.IRQ.IsSet, "the acknowledged alarm cannot reassert the shared IRQ");
                }
                finally
                {
                    rtc.SecondIRQ.RemoveStateChangedHook(AcknowledgeAlarm);
                }

                ClearSecondsFlag();
                RunFor(1_000_000_000);
                Expect(rtc.ReadDoubleWord(Flags) == alarmAndSecond && rtc.IRQ.IsSet && rtc.SecondIRQ.IsSet,
                    "the next matching second still raises both RTC interrupts");

                void AcknowledgeAlarm(bool high)
                {
                    if(!high) return;
                    Expect(rtc.ReadDoubleWord(Flags) == alarmAndSecond, "the increment latched both RTC flags");
                    bus.WriteDoubleWord(RtcAddress + Alarm, 101);
                    acknowledged = true;
                }
            }

            public void CheckSoftwareResetDuringIRQDeassertion()
            {
                const uint softwareReset = 1;
                Expect(rtc.SecondIRQ.IsSet, "a second interrupt is pending before software reset");
                var controlOnFallingEdge = uint.MaxValue;
                rtc.SecondIRQ.AddStateChangedHook(WriteOnIRQDeassertion);
                try
                {
                    bus.WriteDoubleWord(RtcAddress + Control, softwareReset);
                    Expect(controlOnFallingEdge == softwareReset, "SWRST is already asserted when the seconds IRQ falls");
                    Expect(rtc.ReadDoubleWord(Seconds) == 0 && rtc.ReadDoubleWord(Alarm) == 0,
                        "writes from the seconds IRQ callback cannot change the held-reset registers");
                    Expect(rtc.ReadDoubleWord(Flags) == 0 && !rtc.SecondIRQ.IsSet && !rtc.IRQ.IsSet,
                        "software reset clears both interrupt sources");
                }
                finally
                {
                    rtc.SecondIRQ.RemoveStateChangedHook(WriteOnIRQDeassertion);
                }

                void WriteOnIRQDeassertion(bool high)
                {
                    if(high) return;
                    controlOnFallingEdge = bus.ReadDoubleWord(RtcAddress + Control);
                    bus.WriteDoubleWord(RtcAddress + Seconds, 42);
                    bus.WriteDoubleWord(RtcAddress + Alarm, 100);
                }
            }

            public void CheckInternalClockPhase()
            {
                bus.WriteDoubleWord(RtcAddress + Control, 0x11);
                bus.WriteDoubleWord(RtcAddress + Control, 0x1c);
                bus.WriteDoubleWord(RtcAddress + Enable, 1);
                RunFor(125_000_000);
                bus.WriteDoubleWord(RtcAddress + InterruptEnable, 0x104);
                RunFor(124_900_000);
                Expect(Pads == 0 && rtc.ReadDoubleWord(Seconds) == 0, "divider change preserves the elapsed RTC phase");
                RunFor(200_000);
                Expect(Pads == 0x30 && rtc.ReadDoubleWord(Seconds) == 0, "first rising edge after divider change");
                bus.WriteDoubleWord(OscillatorControl, 0);
                RunFor(500_000_000);
                Expect(Pads == 0x30 && rtc.ReadDoubleWord(Seconds) == 0 && !rtc.SecondIRQ.IsSet,
                    "stopped SXOSC holds the divider and suppresses IRQ");
                bus.WriteDoubleWord(OscillatorControl, 9);
                RunFor(250_000_000);
                Expect(Pads == 0 && rtc.ReadDoubleWord(Seconds) == 0 && rtc.SecondIRQ.IsSet,
                    "resumed SXOSC continues the saved divider phase");

                bus.WriteDoubleWord(RtcAddress + Control, 0x11);
                bus.WriteDoubleWord(RtcAddress + Control, 0x10);
                bus.WriteDoubleWord(RtcAddress + Seconds, 100);
                bus.WriteDoubleWord(RtcAddress + Compensation, 1);
                bus.WriteDoubleWord(RtcAddress + InterruptEnable, 4);
                bus.WriteDoubleWord(RtcAddress + Enable, 1);
                RunFor(999_969_482);
                Expect(rtc.ReadDoubleWord(Seconds) == 100 && !rtc.SecondIRQ.IsSet, "before first compensated second");
                RunFor(1);
                Expect(rtc.ReadDoubleWord(Seconds) == 101 && rtc.SecondIRQ.IsSet, "first compensated second");
                ClearSecondsFlag();
                RunFor(999_969_481);
                Expect(rtc.ReadDoubleWord(Seconds) == 101 && !rtc.SecondIRQ.IsSet, "before second compensated second");
                RunFor(1);
                Expect(rtc.ReadDoubleWord(Seconds) == 102 && rtc.SecondIRQ.IsSet,
                    "two compensated seconds total 1999938965 ns");
            }

            public void CheckInternalClockFrequencyChange()
            {
                const uint softwareReset = 1, unlock = 1u << 4, sxoscBypassEnabled = 1;
                rtc.WriteDoubleWord(Control, softwareReset);
                scu.SetSxoscBypassClockFrequency(32_768);
                bus.WriteDoubleWord(OscillatorControl, sxoscBypassEnabled);
                rtc.WriteDoubleWord(Control, unlock);
                rtc.WriteDoubleWord(Seconds, 100);
                rtc.WriteDoubleWord(InterruptEnable, SecondsFlag);
                rtc.WriteDoubleWord(Enable, 1);

                // The first 15,259 ns contribute 0.500006912 cycles of the same SXOSC source.
                RunFor(15_259);
                scu.SetSxoscBypassClockFrequency(32_000);
                RunFor(1_023_984_374);
                Expect(rtc.ReadDoubleWord(Seconds) == 100 && !rtc.SecondIRQ.IsSet,
                    "the retimed second stays pending one nanosecond before its cycle deadline");
                RunFor(1);
                Expect(rtc.ReadDoubleWord(Seconds) == 101 && rtc.SecondIRQ.IsSet,
                    "the running RTC carries the SXOSC fractional cycle across the rate change");
                scu.SetSxoscBypassClockFrequency(32_768);
            }

            public void CheckResetDuringClockEvents()
            {
                const uint softwareReset = 1, unlock = 1u << 4, dividedOutput = 0xc;
                const uint outputPad = 1u << 4, divider2Hz = 1u << 8;
                rtc.WriteDoubleWord(Control, softwareReset);
                bus.WriteDoubleWord(OscillatorControl, 1);
                bus.WriteDoubleWord(PinControlC4, 0x300);
                rtc.WriteDoubleWord(Control, unlock | dividedOutput);
                rtc.WriteDoubleWord(Seconds, 100);
                rtc.WriteDoubleWord(InterruptEnable, divider2Hz | SecondsFlag);
                var outputWasHigh = false;
                var resetFromPad = false;
                var resetFromAlarm = false;
                var secondEvents = 0;
                gpioc.OutputsChanged += ResetOnFallingEdge;
                rtc.AlarmTrigger.AddStateChangedHook(ResetOnAlarm);
                rtc.SecondTrigger.AddStateChangedHook(CountSecond);
                try
                {
                    rtc.WriteDoubleWord(Enable, 1);
                    RunFor(499_999_999);
                    Expect(Pads != 0 && rtc.ReadDoubleWord(Seconds) == 100 && rtc.ReadDoubleWord(Flags) == 0,
                        "the 2 Hz output is high before its first falling edge");
                    RunFor(1);
                    Expect(resetFromPad && rtc.ReadDoubleWord(Control) == softwareReset,
                        "the first falling output edge asserts SWRST");
                    Expect(rtc.ReadDoubleWord(Flags) == 0 && !rtc.SecondIRQ.IsSet && secondEvents == 0,
                        "the interrupted divider event leaves flags and triggers at reset values");

                    rtc.WriteDoubleWord(Control, unlock);
                    rtc.WriteDoubleWord(Seconds, 100);
                    rtc.WriteDoubleWord(Alarm, 100);
                    rtc.WriteDoubleWord(Enable, 1);
                    RunFor(1_000_000_000);
                    Expect(resetFromAlarm && rtc.ReadDoubleWord(Control) == softwareReset,
                        "the alarm trigger can reset the RTC during the second event");
                    Expect(rtc.ReadDoubleWord(Seconds) == 0 && rtc.ReadDoubleWord(Flags) == 0 && secondEvents == 0,
                        "the interrupted second emits no second trigger after the alarm-driven reset");
                }
                finally
                {
                    gpioc.OutputsChanged -= ResetOnFallingEdge;
                    rtc.AlarmTrigger.RemoveStateChangedHook(ResetOnAlarm);
                    rtc.SecondTrigger.RemoveStateChangedHook(CountSecond);
                }

                void ResetOnFallingEdge(uint outputs)
                {
                    var high = (outputs & outputPad) != 0;
                    if(!resetFromPad && outputWasHigh && !high)
                    {
                        resetFromPad = true;
                        rtc.WriteDoubleWord(Control, softwareReset);
                    }
                    outputWasHigh = high;
                }

                void ResetOnAlarm(bool high)
                {
                    if(high)
                    {
                        resetFromAlarm = true;
                        rtc.WriteDoubleWord(Control, softwareReset);
                    }
                }

                void CountSecond(bool high)
                {
                    if(high) secondEvents++;
                }
            }

            public void CheckSoftwareReset()
            {
                const uint softwareReset = 1, unlock = 1 << 4, resetInterruptEnable = 3;
                const uint debugReset = 1 << 9;
                var rcu = (YuntuResetController)machine["sysbus.rcu"];

                rtc.WriteDoubleWord(Control, 0x3f);
                Expect(rtc.ReadDoubleWord(Control) == softwareReset && rtc.ReadDoubleWord(Seconds) == 0 &&
                    rtc.ReadDoubleWord(Flags) == 0 && !rtc.IRQ.IsSet && !rtc.SecondIRQ.IsSet,
                    "SWRST overrides the other fields of the control write and resets the RTC and IRQs");
                rtc.WriteDoubleWord(Seconds, 123);
                rtc.WriteDoubleWord(Compensation, 0x1234);
                rtc.WriteDoubleWord(Alarm, 456);
                rtc.WriteDoubleWord(Enable, 1);
                rtc.WriteDoubleWord(InterruptEnable, 0x707);
                Expect(rtc.ReadDoubleWord(Seconds) == 0 && rtc.ReadDoubleWord(Compensation) == 0 &&
                    rtc.ReadDoubleWord(Alarm) == 0 && rtc.ReadDoubleWord(Enable) == 0 &&
                    rtc.ReadDoubleWord(InterruptEnable) == resetInterruptEnable && Pads == 0,
                    "asserted SWRST holds the register bank and clock output at reset values");

                rcu.WriteDoubleWord(0, rcu.ReadDoubleWord(0));
                rcu.RequestDebugReset();
                RunFor(20_000);
                Expect(rcu.ReadDoubleWord(0) == debugReset && rtc.ReadDoubleWord(Control) == softwareReset,
                    "SWRST survives an RCU debug reset");
                rtc.WriteDoubleWord(Control, unlock);
                rtc.WriteDoubleWord(Seconds, 123);
                rtc.WriteDoubleWord(Enable, 1);
                Expect(rtc.ReadDoubleWord(Control) == unlock && rtc.ReadDoubleWord(Seconds) == 123 &&
                    rtc.ReadDoubleWord(Enable) == 1, "clearing SWRST releases RTC configuration");

                rtc.WriteDoubleWord(Control, softwareReset);
                machine.Reset();
                Expect(rcu.WasPowerOnReset && rtc.ReadDoubleWord(Control) == 0 && rtc.ReadDoubleWord(Seconds) == 0,
                    "power-on reset clears the software reset latch");
            }

            public void CheckWatchdogResetRetention()
            {
                const uint sxoscEnable = 1, watchdog = 1 << 18, alarmAndSeconds = 6;
                const ulong watchdogService = 0x4006a000, watchdogControl = watchdogService + 4;
                const ulong watchdogTimeout = watchdogService + 0xc;
                var cpu = (CortexM)machine["sysbus.cpu"];
                var rcu = (YuntuResetController)machine["sysbus.rcu"];
                cpu.IsHalted = true;
                bus.WriteDoubleWord(OscillatorControl, sxoscEnable);
                rtc.WriteDoubleWord(Control, 0x10);
                rtc.WriteDoubleWord(Seconds, 100);
                rtc.WriteDoubleWord(Alarm, 100);
                rtc.WriteDoubleWord(InterruptEnable, alarmAndSeconds);
                rtc.WriteDoubleWord(Enable, 1);
                RunFor(1_600_000_000);
                Expect(rtc.ReadDoubleWord(Seconds) == 101 && rtc.ReadDoubleWord(Flags) == alarmAndSeconds,
                    "alarm and seconds interrupt are pending before the watchdog reset");

                void HaltOnReset(IMachine _) => cpu.IsHalted = true;
                machine.MachineReset += HaltOnReset;
                try
                {
                    rcu.WriteDoubleWord(0, rcu.ReadDoubleWord(0));
                    bus.WriteDoubleWord(watchdogService, 0xb631);
                    bus.WriteDoubleWord(watchdogService, 0xc278);
                    bus.WriteDoubleWord(watchdogTimeout, 120); // Ten microseconds on SIRC.
                    bus.WriteDoubleWord(watchdogControl, 1);
                    RunFor(20_000);
                }
                finally
                {
                    machine.MachineReset -= HaltOnReset;
                }

                Expect(rcu.ReadDoubleWord(0) == watchdog, "watchdog reaches the system reset path");
                Expect(bus.ReadDoubleWord(OscillatorControl) == sxoscEnable && scu.SourceFrequency(4) == 32_768,
                    "watchdog reset preserves the SXOSC enable and clock");
                Expect(rtc.ReadDoubleWord(Enable) == 1 && rtc.ReadDoubleWord(Seconds) == 101 &&
                    rtc.ReadDoubleWord(Flags) == alarmAndSeconds && rtc.IRQ.IsSet && rtc.SecondIRQ.IsSet,
                    "watchdog reset preserves the running counter and both RTC interrupt sources");
                RunFor(399_979_999);
                Expect(rtc.ReadDoubleWord(Seconds) == 101, "RTC still has one nanosecond left in the retained second");
                RunFor(1);
                Expect(rtc.ReadDoubleWord(Seconds) == 102, "RTC increments at the same deadline after the watchdog reset");

                machine.Reset();
                Expect(rcu.WasPowerOnReset && scu.SourceFrequency(4) == 0 && rtc.ReadDoubleWord(Enable) == 0 &&
                    rtc.ReadDoubleWord(Seconds) == 0 && rtc.ReadDoubleWord(Flags) == 0 && !rtc.IRQ.IsSet && !rtc.SecondIRQ.IsSet,
                    "power-on reset clears the oscillator enable, RTC and interrupt flags");
            }

            public void CheckCounterWriteProtection()
            {
                const uint unlock = 1 << 4;
                bus.WriteDoubleWord(RtcAddress + Seconds, 100);
                bus.WriteDoubleWord(RtcAddress + Enable, 1);
                Expect(bus.ReadDoubleWord(RtcAddress + Enable) == 0 && bus.ReadDoubleWord(RtcAddress + Seconds) == 100,
                    "locked EN ignores attempts to start the counter while SEC remains writable");

                bus.WriteDoubleWord(RtcAddress + Control, unlock);
                bus.WriteDoubleWord(RtcAddress + Enable, 1);
                bus.WriteDoubleWord(RtcAddress + Seconds, 200);
                Expect(bus.ReadDoubleWord(RtcAddress + Enable) == 1 && bus.ReadDoubleWord(RtcAddress + Seconds) == 100,
                    "UNLOCK allows enabling the counter and SEC becomes read-only");

                bus.WriteDoubleWord(RtcAddress + Control, 0);
                bus.WriteDoubleWord(RtcAddress + Enable, 0);
                bus.WriteDoubleWord(RtcAddress + Seconds, 300);
                Expect(bus.ReadDoubleWord(RtcAddress + Enable) == 1 && bus.ReadDoubleWord(RtcAddress + Seconds) == 100,
                    "locking EN while enabled prevents stopping the counter or updating SEC");

                bus.WriteDoubleWord(RtcAddress + Control, unlock);
                bus.WriteDoubleWord(RtcAddress + Enable, 0);
                bus.WriteDoubleWord(RtcAddress + Control, 0);
                bus.WriteDoubleWord(RtcAddress + Seconds, 400);
                Expect(bus.ReadDoubleWord(RtcAddress + Enable) == 0 && bus.ReadDoubleWord(RtcAddress + Seconds) == 400,
                    "disabling the counter restores SEC writes with EN locked again");
            }

            public void CheckOscillatorDisabledAtDirectEdge()
            {
                const uint softwareReset = 1, directOutput = 0x18, rtcPadFunction = 0x300;
                const ulong firstEdgeNs = 15_259;
                rtc.WriteDoubleWord(Control, softwareReset);
                bus.WriteDoubleWord(OscillatorControl, 0);
                bus.WriteDoubleWord(PinControlC4, rtcPadFunction);
                bus.WriteDoubleWord(PinControlC5, 0);
                // Register the stop ahead of the RTC so it runs before the already-queued output edge.
                var stop = new LimitTimer(machine.ClockSource, TimeInterval.TicksPerSecond, rtc, "RTC oscillator stop",
                    limit: firstEdgeNs, workMode: WorkMode.OneShot, eventEnabled: true);
                stop.LimitReached += () => bus.WriteDoubleWord(OscillatorControl, 0);
                using var output = CreateRTC();
                output.WriteDoubleWord(Control, directOutput);
                bus.WriteDoubleWord(OscillatorControl, 1);
                stop.Enabled = true;
                try
                {
                    RunFor(firstEdgeNs - 1);
                    Expect(Pads == 0 && scu.SourceFrequency(4) == 32_768, "SXOSC reaches its last nanosecond before the first edge");
                    RunFor(1);
                    Expect(Pads == 0 && scu.SourceFrequency(4) == 0, "stopping SXOSC discards its queued RTC_CLKOUT edge");
                    bus.WriteDoubleWord(OscillatorControl, 1);
                    RunFor(firstEdgeNs - 1);
                    Expect(Pads == 0, "the restarted SXOSC waits for a full half-cycle");
                    RunFor(1);
                    Expect(Pads == 0x10, "the restarted SXOSC reaches the preconfigured PC4 at its first rising edge");
                }
                finally
                {
                    stop.Enabled = false;
                    output.WriteDoubleWord(Control, softwareReset);
                }
            }

            public void CheckResetAtClockLoss()
            {
                const uint softwareReset = 1, unlock = 1 << 4;
                const ulong second = TimeInterval.TicksPerSecond;
                rtc.WriteDoubleWord(Control, softwareReset);
                bus.WriteDoubleWord(OscillatorControl, 1);
                // Dispatch the reset before the RTC's second expiry at the same virtual time.
                var reset = new LimitTimer(machine.ClockSource, TimeInterval.TicksPerSecond, rtc, "RTC restart",
                    limit: second, workMode: WorkMode.OneShot, eventEnabled: true);
                using var counter = CreateRTC();
                reset.LimitReached += () =>
                {
                    bus.WriteDoubleWord(OscillatorControl, 0);
                    counter.WriteDoubleWord(Control, softwareReset);
                    bus.WriteDoubleWord(OscillatorControl, 1);
                    StartCounter(200);
                };
                var cpu = (CortexM)machine["sysbus.cpu"];
                var wasHalted = cpu.IsHalted;
                try
                {
                    cpu.IsHalted = true;
                    StartCounter(100);
                    reset.Enabled = true;
                    RunFor(second - 1);
                    Expect(counter.ReadDoubleWord(Seconds) == 100 && counter.ReadDoubleWord(Flags) == 0,
                        "the first second is pending before the clock loss");
                    RunFor(1);
                    Expect(counter.ReadDoubleWord(Seconds) == 200 && counter.ReadDoubleWord(Flags) == 0 && !counter.SecondIRQ.IsSet,
                        "the old expiry cannot advance SEC or set SECIF after the counter restarts");
                    RunFor(second - 1);
                    Expect(counter.ReadDoubleWord(Seconds) == 200 && counter.ReadDoubleWord(Flags) == 0 && !counter.SecondIRQ.IsSet,
                        "the first second of the restarted RTC is pending one nanosecond before its deadline");
                    RunFor(1);
                    Expect(counter.ReadDoubleWord(Seconds) == 201 && counter.ReadDoubleWord(Flags) == SecondsFlag && counter.SecondIRQ.IsSet,
                        "the restarted RTC advances SEC and sets SECIF after a full second");
                }
                finally
                {
                    reset.Enabled = false;
                    counter.WriteDoubleWord(Control, softwareReset);
                    cpu.IsHalted = wasHalted;
                }

                void StartCounter(uint initialSeconds)
                {
                    counter.WriteDoubleWord(Control, unlock);
                    counter.WriteDoubleWord(Seconds, initialSeconds);
                    counter.WriteDoubleWord(InterruptEnable, SecondsFlag);
                    counter.WriteDoubleWord(Enable, 1);
                }
            }

            public void CheckDividerChangeAtSecondBoundary(bool changeRate)
            {
                const uint softwareReset = 1, unlock = 1 << 4, divider2Hz = 1 << 8;
                const ulong second = TimeInterval.TicksPerSecond;
                rtc.WriteDoubleWord(Control, softwareReset);
                bus.WriteDoubleWord(OscillatorControl, 1);
                // The divider write runs before the RTC expiry already queued for the same tick.
                var change = new LimitTimer(machine.ClockSource, TimeInterval.TicksPerSecond, rtc, "RTC divider change",
                    limit: second, workMode: WorkMode.OneShot, eventEnabled: true);
                using var counter = CreateRTC();
                change.LimitReached += () =>
                {
                    if(changeRate) scu.SetSxoscBypassClockFrequency(32_000);
                    counter.WriteDoubleWord(InterruptEnable, divider2Hz | SecondsFlag);
                };
                var cpu = (CortexM)machine["sysbus.cpu"];
                var wasHalted = cpu.IsHalted;
                try
                {
                    cpu.IsHalted = true;
                    counter.WriteDoubleWord(Control, unlock);
                    counter.WriteDoubleWord(Seconds, 100);
                    counter.WriteDoubleWord(InterruptEnable, SecondsFlag);
                    counter.WriteDoubleWord(Enable, 1);
                    change.Enabled = true;
                    RunFor(second - 1);
                    Expect(counter.ReadDoubleWord(Seconds) == 100 && !counter.SecondIRQ.IsSet,
                        "SEC remains unchanged one nanosecond before the divider write");
                    RunFor(1);
                    Expect(counter.ReadDoubleWord(InterruptEnable) == (divider2Hz | SecondsFlag) &&
                        counter.ReadDoubleWord(Seconds) == 101 && counter.SecondIRQ.IsSet,
                        "changing SECOCS at the rollover preserves the first SEC increment and IRQ");
                    var nextSecond = changeRate ? second * 32_768 / 32_000 : second;
                    RunFor(nextSecond - 1);
                    Expect(counter.ReadDoubleWord(Seconds) == 101, "the next SEC increment waits for 32,768 cycles");
                    RunFor(1);
                    Expect(counter.ReadDoubleWord(Seconds) == 102, "the new divider preserves the next full second");
                }
                finally
                {
                    change.Enabled = false;
                    counter.WriteDoubleWord(Control, softwareReset);
                    if(changeRate) scu.SetSxoscBypassClockFrequency(32_768);
                    cpu.IsHalted = wasHalted;
                }
            }

            public void CheckOutputMuxChangeAtDividerEdge()
            {
                const uint softwareReset = 1, dividedOutput = 0x1c, rtcPadFunction = 0x300;
                const ulong halfSecond = TimeInterval.TicksPerSecond / 2;
                rtc.WriteDoubleWord(Control, softwareReset);
                bus.WriteDoubleWord(OscillatorControl, 1);
                bus.WriteDoubleWord(PinControlC4, rtcPadFunction);
                bus.WriteDoubleWord(PinControlC5, 0);
                // Detach PC4 before the already-queued rising divider edge is delivered.
                var detach = new LimitTimer(machine.ClockSource, TimeInterval.TicksPerSecond, rtc, "RTC output detach",
                    limit: halfSecond, workMode: WorkMode.OneShot, eventEnabled: true);
                using var counter = CreateRTC();
                detach.LimitReached += () => bus.WriteDoubleWord(PinControlC4, 0);
                var cpu = (CortexM)machine["sysbus.cpu"];
                var wasHalted = cpu.IsHalted;
                try
                {
                    cpu.IsHalted = true;
                    counter.WriteDoubleWord(Control, dividedOutput);
                    counter.WriteDoubleWord(Seconds, 100);
                    counter.WriteDoubleWord(InterruptEnable, SecondsFlag);
                    counter.WriteDoubleWord(Enable, 1);
                    detach.Enabled = true;
                    RunFor(halfSecond);
                    Expect(Pads == 0 && bus.ReadDoubleWord(PinControlC4) == 0 &&
                        counter.ReadDoubleWord(Seconds) == 100 && !counter.SecondIRQ.IsSet,
                        "detaching RTC_CLKOUT at its rising edge does not advance SEC or set SECIF");
                    RunFor(halfSecond - 1);
                    Expect(counter.ReadDoubleWord(Seconds) == 100 && !counter.SecondIRQ.IsSet,
                        "SEC stays unchanged one nanosecond before the full-second deadline");
                    RunFor(1);
                    Expect(Pads == 0 && counter.ReadDoubleWord(Seconds) == 101 && counter.SecondIRQ.IsSet,
                        "SEC and SECIF advance at the full-second deadline with no output pad routed");
                }
                finally
                {
                    detach.Enabled = false;
                    counter.WriteDoubleWord(Control, softwareReset);
                    cpu.IsHalted = wasHalted;
                }
            }

            public void CheckAlarmDeepSleep()
            {
                const uint vectors = 0x20000000, entry = 0x20001000, handler = 0x20001100, results = 0x20002000;
                const ulong powerControl = 0x4007e00c, wakeModuleEnable = 0x40062028, nvicEnable = 0xe000e104;
                const uint alarmIRQ = 46, alarmFlag = 2, sxoscEnabledInDeepSleep = 5;
                var cpu = (CortexM)machine["sysbus.cpu"];
                var nvic = (YuntuNVIC)machine["sysbus.nvic"];
                var pcu = (YuntuPowerController)machine["sysbus.pcu"];

                bus.WriteDoubleWord(vectors, 0x20003000);
                bus.WriteDoubleWord(vectors + 4, entry | 1);
                bus.WriteDoubleWord(vectors + (16 + alarmIRQ) * sizeof(uint), handler | 1);
                cpu.AssembleBlock(entry, $@"
ldr r0, =0xe000ed10
movs r1, #4
str r1, [r0]
dsb sy
isb sy
wfi
ldr r0, ={results}
movs r1, #1
str r1, [r0]
b .");
                cpu.AssembleBlock(handler, $@"
ldr r0, ={RtcAddress}
ldr r1, [r0, #{Flags}]
ldr r2, ={results}
str r1, [r2, #4]
mrs r3, ipsr
str r3, [r2, #8]
movs r1, #0
str r1, [r0, #{Alarm}]
bx lr");
                bus.WriteDoubleWord(powerControl, 0);
                bus.WriteDoubleWord(wakeModuleEnable, 0);
                bus.WriteDoubleWord(nvicEnable, 1u << (int)(alarmIRQ - 32));
                bus.WriteDoubleWord(RTCClock, 1);
                bus.WriteDoubleWord(OscillatorControl, sxoscEnabledInDeepSleep);
                rtc.WriteDoubleWord(Control, 0x10);
                rtc.WriteDoubleWord(Seconds, 100);
                rtc.WriteDoubleWord(Alarm, 100);
                rtc.WriteDoubleWord(InterruptEnable, alarmFlag);
                rtc.WriteDoubleWord(Enable, 1);
                cpu.VectorTableOffset = vectors;
                cpu.PerformanceInMips = 10;

                var resets = 0;
                void CountReset(IMachine _) => resets++;
                machine.MachineReset += CountReset;
                try
                {
                    machine.ScheduleAction(TimeInterval.FromMicroseconds(20u), _ => { });
                    cpu.IsHalted = false;
                    cpu.TimeHandle.Enabled = true;
                    RunFor(100_000);
                    Expect(nvic.InDeepSleep.IsSet && !pcu.IsPowerDown && scu.SlowBusFrequency == 0 &&
                        scu.SourceFrequency(4) == 32_768,
                        "the guest reaches DeepSleep while SXOSC continues to clock the RTC");
                    RunFor(999_800_000);
                    Expect(nvic.InDeepSleep.IsSet && resets == 0 && !rtc.IRQ.IsSet && bus.ReadDoubleWord(results) == 0,
                        "the alarm leaves the guest asleep until the RTC second elapses");
                    RunFor(200_000);
                    Expect(!nvic.InDeepSleep.IsSet && scu.SlowBusFrequency != 0 && resets == 0 &&
                        bus.ReadDoubleWord(wakeModuleEnable) == 0,
                        "the IRQ route wakes DeepSleep without a WKU request or reset");
                    Expect((bus.ReadDoubleWord(results + 4) & alarmFlag) != 0 && bus.ReadDoubleWord(results + 8) == 16 + alarmIRQ,
                        "the guest handles IRQ46 with RTC.ALMIF set");
                    Expect(bus.ReadDoubleWord(results) == 1 && rtc.ReadDoubleWord(Seconds) == 101 && !rtc.IRQ.IsSet,
                        "the handler clears ALMIF and guest execution continues after WFI");
                }
                finally
                {
                    cpu.IsHalted = true;
                    machine.MachineReset -= CountReset;
                }
            }

            public void CheckPowerDownClockPhase(bool wakeOnAlarm)
            {
                const uint vectors = 0x20000000, handler = 0x20000100, irqHandler = 0x20000200;
                const ulong powerControl = 0x4007e00c, wakeModuleEnable = 0x40062028;
                const ulong nvicEnable = 0xe000e104, nvicPending = 0xe000e204, nvicClearPending = 0xe000e284;
                const uint alarmFlag = 2, sxoscEnabledInPowerDown = 9;
                const uint alarmWake = 1, secondsWake = 2;
                var irqNumber = wakeOnAlarm ? 46u : 47u;
                var irqMask = 1u << (int)(irqNumber - 32);
                var wakeRoute = wakeOnAlarm ? alarmWake : secondsWake;
                var otherWakeRoute = wakeOnAlarm ? secondsWake : alarmWake;
                var irq = wakeOnAlarm ? rtc.IRQ : rtc.SecondIRQ;
                var otherIrq = wakeOnAlarm ? rtc.SecondIRQ : rtc.IRQ;
                var cpu = (CortexM)machine["sysbus.cpu"];
                var pcu = (YuntuPowerController)machine["sysbus.pcu"];
                var rcu = (YuntuResetController)machine["sysbus.rcu"];

                bus.WriteDoubleWord(vectors, 0x20003000);
                bus.WriteDoubleWord(vectors + 4, handler | 1);
                bus.WriteDoubleWord(vectors + (16 + irqNumber) * 4, irqHandler | 1);
                cpu.AssembleBlock(handler, "ldr r0, =0xe000ed10\nmovs r1, #4\nstr r1, [r0]\nwfi\nb .");
                cpu.AssembleBlock(irqHandler, "b .");
                bus.WriteDoubleWord(OscillatorControl, sxoscEnabledInPowerDown);
                rtc.WriteDoubleWord(Control, 0x18);
                rtc.WriteDoubleWord(Seconds, 100);
                rtc.WriteDoubleWord(Alarm, 100);
                rtc.WriteDoubleWord(InterruptEnable, wakeOnAlarm ? alarmFlag : SecondsFlag);
                rtc.WriteDoubleWord(Enable, 1);

                var resets = 0;
                var lostClock = false;
                void ObserveClock() => lostClock |= scu.SourceFrequency(4) == 0;
                void HaltOnReset(IMachine _)
                {
                    resets++;
                    cpu.IsHalted = true;
                }
                scu.ClockChanged += ObserveClock;
                machine.MachineReset += HaltOnReset;
                try
                {
                    EnterPowerDown(otherWakeRoute);
                    RunFor(999_917_500);
                    Expect(rtc.ReadDoubleWord(Seconds) == 101 && rtc.ReadDoubleWord(Flags) == (alarmFlag | SecondsFlag) &&
                        irq.IsSet && !otherIrq.IsSet && pcu.IsPowerDown && (bus.ReadDoubleWord(nvicPending) & irqMask) == 0,
                        "the other WKU route leaves the core in PowerDown even with both RTC flags latched");
                    bus.WriteDoubleWord(wakeModuleEnable, wakeRoute);
                    RunFor(3_000);
                    Expect(resets == 1 && rcu.WasPowerDownWake && !pcu.IsPowerDown && irq.IsSet && !otherIrq.IsSet,
                        "enabling the matching WKU.MER route delivers the pending RTC event through a wake reset");
                    Expect((bus.ReadDoubleWord(nvicPending) & irqMask) != 0,
                        "the retained RTC interrupt reaches the NVIC after the core returns to active mode");
                    Expect(!lostClock, "the SXOSC clock remains present throughout the wake reset");
                    bus.WriteDoubleWord(PinControlC4, 0x300);
                    Expect(Pads == 0x10, "remux after wake exposes the original SXOSC high half-cycle");
                    RunFor(10_017);
                    Expect(Pads == 0x10, "SXOSC output stays high one nanosecond before the next edge");
                    RunFor(1);
                    Expect(Pads == 0, "SXOSC falls at the original oscillator deadline after wake");
                    bus.WriteDoubleWord(PinControlC4, 0);

                    // The ME0 SDK skips SXOSC configuration when the oscillator is already enabled.
                    rtc.WriteDoubleWord(Alarm, 101);
                    ClearSecondsFlag();
                    bus.WriteDoubleWord(nvicClearPending, irqMask);
                    EnterPowerDown(wakeRoute);
                    Expect(resets == 1 && scu.SourceFrequency(4) == 32_768 &&
                        bus.ReadDoubleWord(OscillatorControl) == sxoscEnabledInPowerDown,
                        "the second PowerDown must retain SXOSC without reprogramming SXOSC_CTRL");
                    RunFor(1_000_000_000);
                    Expect(resets == 2 && rcu.WasPowerDownWake && !pcu.IsPowerDown && !lostClock &&
                        rtc.ReadDoubleWord(Seconds) == 102 && rtc.ReadDoubleWord(Flags) == (alarmFlag | SecondsFlag) &&
                        irq.IsSet && !otherIrq.IsSet, "the next RTC second must wake the MCU again through the selected WKU route");
                }
                finally
                {
                    cpu.IsHalted = true;
                    machine.MachineReset -= HaltOnReset;
                    scu.ClockChanged -= ObserveClock;
                }

                machine.Reset();
                Expect(rcu.WasPowerOnReset && bus.ReadDoubleWord(OscillatorControl) == 0 &&
                    scu.SourceFrequency(4) == 0 && rtc.ReadDoubleWord(Enable) == 0,
                    "POR must clear SXOSC_CTRL and stop the retained RTC");

                void EnterPowerDown(uint route)
                {
                    cpu.VectorTableOffset = vectors;
                    cpu.PC = handler | 1;
                    cpu.SP = 0x20003000;
                    bus.WriteDoubleWord(powerControl, 1);
                    bus.WriteDoubleWord(nvicEnable, irqMask);
                    bus.WriteDoubleWord(wakeModuleEnable, route);
                    machine.ScheduleAction(TimeInterval.FromMicroseconds(20u), _ => { });
                    cpu.IsHalted = false;
                    cpu.TimeHandle.Enabled = true;
                    RunFor(100_000);
                    Expect(pcu.IsPowerDown && !irq.IsSet, "guest WFI reaches PowerDown before the RTC event");
                }
            }

            public void CheckOverflowPowerDown()
            {
                const uint vectors = 0x20000000, entry = 0x20000100, stack = 0x20003000;
                const ulong powerControl = 0x4007e00c, wakePinFlags = 0x40062020, wakeModuleEnable = 0x40062028;
                const ulong nvicEnable = 0xe000e104, nvicPending = 0xe000e204;
                const uint rtcIRQ = 1u << (46 - 32), rtcSecondsIRQ = 1u << (47 - 32);
                const uint rtcWake = 1, overflowFlag = 1, sxoscEnabledInPowerDown = 9;
                var cpu = (CortexM)machine["sysbus.cpu"];
                var pcu = (YuntuPowerController)machine["sysbus.pcu"];
                var rcu = (YuntuResetController)machine["sysbus.rcu"];
                var priorResetStatus = rcu.ReadDoubleWord(0);

                bus.WriteDoubleWord(vectors, stack);
                bus.WriteDoubleWord(vectors + 4, entry | 1);
                cpu.AssembleBlock(entry, "ldr r0, =0xe000ed10\nmovs r1, #4\nstr r1, [r0]\nwfi\nb .");
                cpu.VectorTableOffset = vectors;
                cpu.PC = entry | 1;
                cpu.SP = stack;
                bus.WriteDoubleWord(powerControl, 1);
                bus.WriteDoubleWord(nvicEnable, rtcIRQ);
                bus.WriteDoubleWord(wakeModuleEnable, rtcWake);
                bus.WriteDoubleWord(OscillatorControl, sxoscEnabledInPowerDown);
                rtc.WriteDoubleWord(Control, 1u << 4);
                rtc.WriteDoubleWord(Seconds, uint.MaxValue);
                rtc.WriteDoubleWord(Alarm, 0);
                rtc.WriteDoubleWord(InterruptEnable, overflowFlag);
                rtc.WriteDoubleWord(Enable, 1);

                var resets = 0;
                void ObserveReset(IMachine _)
                {
                    resets++;
                    cpu.IsHalted = true;
                }

                machine.MachineReset += ObserveReset;
                try
                {
                    machine.ScheduleAction(TimeInterval.FromMicroseconds(20u), _ => { });
                    cpu.IsHalted = false;
                    cpu.TimeHandle.Enabled = true;
                    RunFor(100_000);
                    Expect(pcu.IsPowerDown && scu.SourceFrequency(4) == 32_768,
                        "guest WFI enters PowerDown with SXOSC retained");
                    RunFor(999_800_000);
                    Expect(pcu.IsPowerDown && resets == 0 && !rtc.IRQ.IsSet &&
                        rtc.ReadDoubleWord(Seconds) == uint.MaxValue && rtc.ReadDoubleWord(Flags) == 0,
                        "PowerDown persists while SEC is still at its last value");
                    RunFor(200_000);
                    Expect(resets == 1 && !pcu.IsPowerDown && rcu.WasPowerDownWake,
                        "RTC overflow autonomously causes one PowerDown wake reset");
                    Expect(rcu.ReadDoubleWord(0) == priorResetStatus && bus.ReadDoubleWord(wakePinFlags) == 0,
                        "the RTC wake preserves RSSR and leaves the external WKU pin flags clear");
                    Expect(rtc.ReadDoubleWord(Seconds) == 0 && rtc.ReadDoubleWord(Flags) == (overflowFlag | SecondsFlag),
                        "the wake reset retains OVFIF and SECIF, with SEC stopped at zero and no alarm match");
                    Expect(rtc.IRQ.IsSet && !rtc.SecondIRQ.IsSet &&
                        (bus.ReadDoubleWord(nvicPending) & (rtcIRQ | rtcSecondsIRQ)) == rtcIRQ,
                        "OVFIE delivers the retained overflow through IRQ46 without an enabled seconds IRQ");

                    rtc.WriteDoubleWord(Flags, overflowFlag);
                    Expect(rtc.IRQ.IsSet, "writing one to OVFIF only arms the acknowledgment");
                    rtc.WriteDoubleWord(Flags, 0);
                    Expect(!rtc.IRQ.IsSet && rtc.ReadDoubleWord(Flags) == SecondsFlag,
                        "writing zero completes the OVFIF acknowledgment and preserves SECIF");
                }
                finally
                {
                    cpu.IsHalted = true;
                    machine.MachineReset -= ObserveReset;
                }
            }

            private void CheckDivider(int divider)
            {
                rtc.WriteDoubleWord(Enable, 0);
                rtc.WriteDoubleWord(InterruptEnable, ((uint)divider << 8) | SecondsFlag);
                ClearSecondsFlag();
                rtc.WriteDoubleWord(Enable, 1);
                var seconds = rtc.ReadDoubleWord(Seconds);
                var events = CompareEvents();
                var halfPeriod = 16_384 >> divider;
                Pulse(halfPeriod - 1);
                Expect(Pads == 0 && !rtc.SecondIRQ.IsSet, $"divider {divider} before rising edge");
                Pulse(1);
                Expect(Pads == 0x30 && !rtc.SecondIRQ.IsSet, $"divider {divider} rising edge");
                Pulse(halfPeriod - 1);
                Expect(Pads == 0x30 && rtc.ReadDoubleWord(Seconds) == seconds, $"divider {divider} before falling edge");
                Pulse(1);
                Expect(Pads == 0 && rtc.ReadDoubleWord(Seconds) == seconds + (divider == 0 ? 1u : 0u),
                    $"divider {divider} falling edge and seconds counter");
                Expect(rtc.SecondIRQ.IsSet && CompareEvents() == events + 1, $"divider {divider} IRQ and TMU event");
                ClearSecondsFlag();
                Expect(!rtc.SecondIRQ.IsSet && (rtc.ReadDoubleWord(Flags) & SecondsFlag) == 0,
                    $"divider {divider} seconds flag and IRQ clear");
            }

            private void Pulse(int count)
            {
                for(var i = 0; i < count; i++)
                {
                    gpioa.OnGPIO(7, true);
                    gpioa.OnGPIO(7, false);
                }
            }

            private uint CompareEvents()
            {
                lowPowerTimer.WriteDoubleWord(0x14, 0);
                return lowPowerTimer.ReadDoubleWord(0x18);
            }

            private void ClearSecondsFlag()
            {
                rtc.WriteDoubleWord(Flags, SecondsFlag);
                rtc.WriteDoubleWord(Flags, 0);
            }

            private YuntuRTC CreateRTC() => new YuntuRTC(machine, scu, (YuntuIPC)machine["sysbus.ipc"],
                (YuntuResetController)machine["sysbus.rcu"], gpioa, (YuntuPinControl)machine["sysbus.pctrla"], 7, 4,
                gpioc, (YuntuPinControl)machine["sysbus.pctrlc"]);

            private uint Pads => gpioc.ReadDoubleWord(0x10) & 0x30;

            private static void RunFor(ulong nanoseconds)
                => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(nanoseconds));

            private static void Expect(bool condition, string description)
            {
                if(!condition)
                {
                    throw new RecoverableException($"RTC check failed: {description}");
                }
            }

            private const ulong RtcAddress = 0x40060000;
            private const ulong RTCClock = 0x4007d180;
            private const int Seconds = 0, Compensation = 8, Alarm = 0xc, Enable = 0x10, Control = 0x14;
            private const int Flags = 0x18, InterruptEnable = 0x1c;
            private const uint SecondsFlag = 4;
            private const ulong PinControlA7 = 0x4001201c, PinControlC4 = 0x40014010, PinControlC5 = 0x40014014;
            private const ulong OscillatorControl = 0x4007c01c;
            private const ulong LowPowerTimerAddress = 0x4005d000, LowPowerTimerClock = 0x4007d120;
            private const ulong LowPowerTimerTrigger = 0x40048064;
            private readonly IMachine machine;
            private readonly IBusController bus;
            private readonly YuntuRTC rtc;
            private readonly YuntuSystemClock scu;
            private readonly YuntuGPIO gpioa, gpioc;
            private readonly YuntuLowPowerTimer lowPowerTimer;
        }
    }
}
