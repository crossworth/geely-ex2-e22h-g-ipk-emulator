using System;
using System.Collections.Generic;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuLowPowerTimerTests
    {
        public static void CheckYuntuLowPowerTimer(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var fixture = new LowPowerTimerFixture(machine);
            fixture.CheckTimeCounter();
            fixture.CheckFreeRunningWrap();
            fixture.CheckDMAHandshake();
            fixture.CheckPulseRoutes();
            fixture.CheckAlt3PadRemux();
            fixture.CheckPulledPulseInputWithoutClock();
            fixture.CheckClockAndFilterPhase();
            fixture.CheckLiveComparisonWrite();
            fixture.CheckFunctionalDivider();
            fixture.CheckFractionalPLLComparison();
            Console.WriteLine("lpTMR comparison and pulse checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuLowPowerTimerWake(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new LowPowerTimerFixture(machine).CheckPowerDownWakeAndRetention();
            Console.WriteLine("lpTMR PowerDown wake and retention checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuLowPowerTimerPulseWake(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new LowPowerTimerFixture(machine).CheckPowerDownPulseWake();
            Console.WriteLine("lpTMR wakes PowerDown on the third PE2 rising edge without retained oscillators");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuLowPowerTimerGuestTiming(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new LowPowerTimerFixture(machine).CheckGuestCounterStart();
            Console.WriteLine("lpTMR guest enable and counter latch checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuLowPowerTimerGuestCounterLatch(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new LowPowerTimerFixture(machine).CheckGuestCounterLatch();
            Console.WriteLine("lpTMR LCNT snapshots reflect the guest write times");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuLowPowerTimerGuestFirstIRQ(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var fixture = new LowPowerTimerFixture(machine);
            fixture.CheckGuestFirstIRQ();
            fixture.CheckGuestLiveComparisonWrite();
            Console.WriteLine("lpTMR first IRQ follows the guest enable write");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuLowPowerTimerGuestCompareTiming(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new LowPowerTimerFixture(machine).CheckGuestCompareTiming();
            Console.WriteLine("lpTMR guest status reads and IRQ58 edges follow the comparison and acknowledgement");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuLowPowerTimerGuestGateFault(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new LowPowerTimerFixture(machine).CheckGuestGateFault();
            Console.WriteLine("lpTMR guest bus gate faults and independent comparison checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuLowPowerTimerDisableDuringFilter(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new LowPowerTimerFixture(machine).CheckDisableDuringExpiry();
            Console.WriteLine("lpTMR disable discards a queued filtered input");
            Environment.ExitCode = 0;
        }

        private sealed class LowPowerTimerFixture
        {
            public LowPowerTimerFixture(IMachine machine)
            {
                ((YuntuSystemClock)machine["sysbus.scu"]).SetSxoscBypassClockFrequency(32_768);
                this.machine = machine;
                bus = machine.SystemBus;
                timer = (YuntuLowPowerTimer)machine["sysbus.lowPowerTimer"];
                gpiob = (YuntuGPIO)machine["sysbus.gpiob"];
                gpiod = (YuntuGPIO)machine["sysbus.gpiod"];
                gpioe = (YuntuGPIO)machine["sysbus.gpioe"];
                var tmu = (YuntuTriggerMux)machine["sysbus.tmu"];
                trigger = tmu.Connections[12];
                bus.WriteDoubleWord(TMUClock, 1);
                bus.WriteDoubleWord(TMUProbe, 21);
            }

            public void CheckTimeCounter()
            {
                Write(Prescaler, 0x11); // SIRC divided by eight.
                Write(Compare, 2);
                Write(InterruptEnable, 1);
                Write(Control, Enable);
                RunFor(1_990);
                Expect(LatchCount() == 2 && !Flag && !trigger.IsSet, "before the first time mode comparison");
                RunFor(20);
                Expect(LatchCount() == 0 && Flag && timer.IRQ.IsSet && trigger.IsSet, "time comparison resets CNT and routes the trigger");
                Write(Status, 1);
                Expect(trigger.IsSet && !timer.IRQ.IsSet, "clearing CCF only deasserts IRQ");
                RunFor(650);
                Expect(trigger.IsSet, "time mode trigger stays high before the next increment");
                RunFor(20);
                Expect(LatchCount() == 1 && !trigger.IsSet, "the next increment lowers the trigger");
            }

            public void CheckFreeRunningWrap()
            {
                const ulong firstSircTick = 84, lastNsBeforeWrap = 5_461_333;
                Write(Control, FreeRunning);
                Write(Prescaler, Bypass | 1);
                Write(Compare, 0);
                Write(Control, FreeRunning | Enable);
                RunFor(firstSircTick);
                Expect(LatchCount() == 1 && Flag && trigger.IsSet, "zero compare latches trigger during free running");

                Write(Compare, ushort.MaxValue);
                Write(Status, 1);
                RunFor(lastNsBeforeWrap - firstSircTick);
                Expect(LatchCount() == ushort.MaxValue && !Flag && trigger.IsSet,
                    "zero-compare trigger remains latched through a live CMP update");
                RunFor(1);
                Expect(LatchCount() == 0 && Flag && trigger.IsSet,
                    "free-running counter wraps and compares at 65536 SIRC ticks");
                Write(Control, 0);
                Expect(!Flag && !trigger.IsSet, "disabling clears the last comparison and the latched trigger");
            }

            public void CheckDMAHandshake()
            {
                const uint irqEnable = 1, dmaEnable = 2;
                Write(Control, 0);
                Write(Prescaler, Bypass | 1); // SIRC without prescaling.
                Write(Compare, 2);
                Write(InterruptEnable, irqEnable);
                Write(Control, Enable);
                RunFor(250);
                Expect(Flag && timer.IRQ.IsSet && !timer.DMARequest.IsSet && trigger.IsSet,
                    "a compare initially routes only to the enabled IRQ and the TMU");
                timer.CompleteDMARequest();
                Expect(Flag && timer.IRQ.IsSet, "completion while DMAEN is clear leaves CCF pending");

                Write(InterruptEnable, dmaEnable);
                Expect(Flag && !timer.IRQ.IsSet && timer.DMARequest.IsSet,
                    "enabling DMA with CCF already set raises its request independently of IRQ");
                Write(InterruptEnable, irqEnable | dmaEnable);
                timer.CompleteDMARequest();
                Expect(!Flag && !timer.IRQ.IsSet && !timer.DMARequest.IsSet && trigger.IsSet,
                    "DMA completion clears CCF and both requests while preserving the current TMU pulse");

                RunFor(250);
                Expect(Flag && timer.IRQ.IsSet && timer.DMARequest.IsSet, "the next comparison reasserts both requests");
                Write(Status, 1);
                Expect(!Flag && !timer.IRQ.IsSet && !timer.DMARequest.IsSet, "W1C removes both requests without a DMA completion");
                Write(Control, 0);
            }

            public void CheckPulseRoutes()
            {
                Write(Control, PulseMode | Input(1));
                Write(Prescaler, Bypass);
                Write(Control, Enable | PulseMode | Input(1));
                gpioe.OnGPIO(11, true);
                bus.WriteDoubleWord(PortEControl + 11 * 4, 0x300);
                bus.WriteDoubleWord(PortDControl + 5 * 4, 0x300);
                bus.WriteDoubleWord(PortEControl + 2 * 4, 0x300);
                Expect(LatchCount() == 0, "a high pad level does not create an edge on selection");
                Pulse(gpiod, 5);
                Expect(LatchCount() == 0, "unselected PD5 does not clock the counter");
                gpioe.OnGPIO(11, false);
                Pulse(gpioe, 11);
                Expect(LatchCount() == 1, "first rising edge through PE11");
                Pulse(gpioe, 11);
                Expect(Read(Counter) == 1 && LatchCount() == 2 && !trigger.IsSet, "CNT stays latched until LCNT is written");
                Write(Control, Enable | PulseMode | FallingEdge | Input(3));
                Expect(Read(Control) == (Enable | PulseMode | Input(1)), "mode and input fields are protected while enabled");
                gpioe.OnGPIO(11, true);
                Expect(LatchCount() == 0 && trigger.IsSet && Flag, "third PE11 rising edge reaches comparison");
                RunFor(5_000);
                Expect(trigger.IsSet, "pulse trigger release waits for an input edge");
                gpioe.OnGPIO(11, false);
                Expect(trigger.IsSet, "falling edge does not release a rising-edge trigger");
                gpioe.OnGPIO(11, true);
                Expect(LatchCount() == 1 && !trigger.IsSet, "next rising edge lowers the trigger");

                Write(Control, PulseMode | FreeRunning | FallingEdge | Input(2));
                Write(Compare, 1);
                Write(Control, Enable | PulseMode | FreeRunning | FallingEdge | Input(2));
                gpiod.OnGPIO(5, true);
                Expect(LatchCount() == 0, "rising edges are ignored when PINPOL selects falling edges");
                gpiod.OnGPIO(5, false);
                Expect(LatchCount() == 1, "first falling edge through PD5");
                Pulse(gpiod, 5);
                Expect(LatchCount() == 2 && trigger.IsSet, "free running through the comparison");

                Write(Control, PulseMode | Input(3));
                Write(Compare, 0);
                bus.WriteDoubleWord(TimerClock, 0x201);
                Write(Prescaler, 0x18); // Eight cycles of the functional clock.
                Write(Control, Enable | PulseMode | Input(3));
                gpioe.OnGPIO(2, true);
                RunFor(400);
                gpioe.OnGPIO(2, false);
                RunFor(2_000);
                Expect(!trigger.IsSet && !Flag, "short PE2 pulse is rejected by the glitch filter");
                gpioe.OnGPIO(2, true);
                RunFor(550);
                bus.WriteDoubleWord(TimerClock, 0);
                RunFor(2_000);
                Expect(!trigger.IsSet && !Flag, "clock gate pauses a pending qualification");
                bus.WriteDoubleWord(TimerClock, 0x201);
                RunFor(116);
                Expect(!trigger.IsSet, "before the eighth resumed filter cycle");
                RunFor(1);
                Expect(trigger.IsSet && Flag, "qualifying PE2 edge reaches a zero comparison");
                Write(Status, 1);
                Expect(trigger.IsSet && !Flag, "zero compare keeps trigger asserted after CCF clear");
                gpioe.OnGPIO(2, false);
                RunFor(1_000);
                gpioe.OnGPIO(2, true);
                RunFor(1_000);
                Expect(trigger.IsSet && Flag, "later matching edges leave the latched trigger high");

                Write(Control, PulseMode);
                Write(Prescaler, Bypass);
                Write(Compare, 1);
                bus.WriteDoubleWord(TMUInput, 63); // CIM software trigger.
                bus.WriteDoubleWord(CIMControl, 0x50001);
                Write(Control, Enable | PulseMode);
                Expect(LatchCount() == 0 && !trigger.IsSet, "before the first CIM input event");
                bus.WriteDoubleWord(CIMSoftwareTrigger, 1);
                RunFor(1_000);
                Expect(LatchCount() == 1 && !trigger.IsSet, "first CIM pulse reaches ALT0 over TMU");
                bus.WriteDoubleWord(CIMSoftwareTrigger, 1);
                RunFor(1_000);
                Expect(LatchCount() == 0 && Flag && trigger.IsSet, "second CIM pulse reaches compare");
                Write(Control, 0);
                Expect(!trigger.IsSet && !Flag, "disabling the timer clears trigger and CCF");
            }

            public void CheckClockAndFilterPhase()
            {
                bus.WriteDoubleWord(TimerClock, 0x201);
                Write(Prescaler, Bypass);
                Write(Compare, 5);
                Write(InterruptEnable, 1);
                Write(Control, Enable);
                RunFor(217);
                bus.WriteDoubleWord(SCUDividers, 0x10000);
                RunFor(282);
                Expect(!Flag && !timer.IRQ.IsSet && !trigger.IsSet, "before six functional cycles");
                RunFor(1);
                Expect(Flag && timer.IRQ.IsSet && trigger.IsSet, "slow-bus divider change preserves the 500 ns comparison");
                Write(Status, 1);
                RunFor(31);
                bus.WriteDoubleWord(TimerClock, 0x200);
                RunFor(10_000);
                Expect(trigger.IsSet && !timer.IRQ.IsSet, "clock gate holds the remainder of the compare pulse");
                bus.WriteDoubleWord(TimerClock, 0x201);
                RunFor(52);
                Expect(trigger.IsSet, "before the last nanosecond of the compare pulse");
                RunFor(1);
                Expect(!trigger.IsSet, "the compare pulse falls at the next source cycle");

                Write(Control, PulseMode | Input(3));
                Write(Prescaler, 0x18);
                Write(Compare, 0);
                gpioe.OnGPIO(2, false);
                Write(Control, Enable | PulseMode | Input(3));
                gpioe.OnGPIO(2, true);
                RunFor(217);
                bus.WriteDoubleWord(TimerClock, 0x200);
                bus.WriteDoubleWord(SCUDividers, 0x10001);
                RunFor(10_000);
                Expect(!Flag && !timer.IRQ.IsSet && !trigger.IsSet, "filter remains paused while the gate is closed");
                bus.WriteDoubleWord(TimerClock, 0x201);
                RunFor(449);
                Expect(!timer.IRQ.IsSet && !trigger.IsSet, "before eight functional filter cycles");
                RunFor(1);
                Expect(Flag && timer.IRQ.IsSet && trigger.IsSet, "filter retains the 667 ns edge across the gate");
                Write(Control, 0);
            }

            public void CheckAlt3PadRemux()
            {
                const ulong pb0 = PortBControl, pe2 = PortEControl + 2 * 4;
                var mode = PulseMode | FreeRunning | Input(3);
                Write(Control, mode);
                Write(Prescaler, Bypass);
                Write(Compare, 1);
                bus.WriteDoubleWord(pe2, 0x100); // PE2 as GPIO.
                bus.WriteDoubleWord(pb0, 0x300); // PB0 ALT3 is SPI0_PCS0.
                Write(Control, mode | Enable);
                Pulse(gpiob, 0);
                Expect(LatchCount() == 0, "PB0 ALT3 does not drive lpTMR0_ALT3");

                gpiob.OnGPIO(0, true);
                bus.WriteDoubleWord(pb0, 0x400);
                Pulse(gpiob, 1);
                Expect(LatchCount() == 0, "selecting PB0 while high and transitions on PB1 do not count");
                gpiob.OnGPIO(0, false);
                Pulse(gpiob, 0);
                Expect(LatchCount() == 1 && !Flag, "PB0 ALT4 rising edge reaches lpTMR0_ALT3");

                bus.WriteDoubleWord(pb0, 0x100);
                Pulse(gpiob, 0);
                Expect(LatchCount() == 1, "PB0 stops clocking the counter when switched to GPIO");
                gpioe.OnGPIO(2, false);
                bus.WriteDoubleWord(pe2, 0x300);
                Pulse(gpioe, 2);
                Expect(LatchCount() == 2 && Flag && trigger.IsSet, "PE2 ALT3 resumes the same counter after remux");

                Write(Control, mode);
                Write(Prescaler, 0x09); // Two SIRC filter ticks.
                Write(Compare, 0);
                Write(Control, mode | Enable);
                gpioe.OnGPIO(2, true);
                RunFor(100);
                bus.WriteDoubleWord(pb0, 0x500); // PB0 as CAN0_RX.
                RunFor(67);
                Expect(Flag, "remuxing inactive PB0 preserves the PE2 filter interval");
                gpioe.OnGPIO(2, false);
                Write(Control, 0);
            }

            public void CheckPulledPulseInputWithoutClock()
            {
                const int pin = 11;
                const ulong pinControl = PortEControl + pin * 4;
                const uint alt3 = 0x300, pullUp = 3;
                var mode = PulseMode | FreeRunning | FallingEdge | Input(1);
                Write(Control, mode);
                Write(Prescaler, Bypass);
                Write(Compare, 1);
                Write(InterruptEnable, 1);
                bus.WriteDoubleWord(TimerClock, 0);
                gpioe.ReleaseExternalInput(pin);
                bus.WriteDoubleWord(pinControl, alt3 | pullUp);
                Write(Control, mode | Enable);
                Expect(LatchCount() == 0, "enabling a pulled-high input does not count an edge");

                gpioe.OnGPIO(pin, false);
                Expect(LatchCount() == 1 && !Flag, "the first falling edge from the pulled-high pad counts without a functional clock");
                gpioe.ReleaseExternalInput(pin);
                Expect(LatchCount() == 1, "releasing the driver restores the high level without counting a falling edge");
                gpioe.OnGPIO(pin, false);
                Expect(LatchCount() == 2 && Flag && timer.IRQ.IsSet, "the next falling edge reaches compare and asserts IRQ");

                Write(Control, 0);
                gpioe.ReleaseExternalInput(pin);
                bus.WriteDoubleWord(pinControl, alt3);
            }

            public void CheckDisableDuringExpiry()
            {
                const uint sirc = 1, filterEight = 3 << 3;
                const uint ipcSirc = 0x200, ipcSircEnabled = ipcSirc | 1;
                const ulong filterDuration = 667;
                var originalClock = bus.ReadDoubleWord(TimerClock);
                // Register this callback before the counter and filter can queue their expiries.
                var earlier = new LimitTimer(machine.ClockSource, 12_000_000, timer, "lpTMR simultaneous action",
                    limit: 8, workMode: WorkMode.OneShot, eventEnabled: true);
                using var testTimer = new YuntuLowPowerTimer(machine, (YuntuResetController)machine["sysbus.rcu"],
                    (YuntuIPC)machine["sysbus.ipc"], 93, gpiob, gpiod, gpioe,
                    (YuntuPinControl)machine["sysbus.pctrlb"], (YuntuPinControl)machine["sysbus.pctrld"],
                    (YuntuPinControl)machine["sysbus.pctrle"]);
                Action onExpiry = () => testTimer.WriteDoubleWord((long)Control, PulseMode);
                earlier.LimitReached += () => onExpiry();
                testTimer.WriteDoubleWord((long)Control, PulseMode);
                testTimer.WriteDoubleWord((long)Prescaler, filterEight | sirc);
                testTimer.WriteDoubleWord((long)Compare, 0);
                testTimer.WriteDoubleWord((long)InterruptEnable, 1);
                testTimer.WriteDoubleWord((long)Control, PulseMode | Enable);
                testTimer.OnGPIO(0, true);
                earlier.Enabled = true;
                try
                {
                    RunFor(filterDuration - 1);
                    Expect(testTimer.ReadDoubleWord((long)Status) == 0, "no comparison before eight filter cycles");
                    RunFor(1);
                    Expect(testTimer.ReadDoubleWord((long)Control) == PulseMode, "the disable callback cleared EN");
                    CheckCleared("a queued filter expiry cannot advance the disabled pulse counter or signal a comparison");

                    testTimer.WriteDoubleWord((long)Control, PulseMode | Enable);
                    testTimer.OnGPIO(0, false);
                    RunFor(filterDuration);
                    testTimer.OnGPIO(0, true);
                    RunFor(filterDuration - 1);
                    Expect(testTimer.ReadDoubleWord((long)Status) == 0, "after re-enable a new edge needs its full filter window");
                    RunFor(1);
                    Expect(testTimer.ReadDoubleWord((long)Status) == 1 && testTimer.IRQ.IsSet && testTimer.CompareTrigger.IsSet,
                        "the next qualified rising edge reaches the enabled comparator");

                    foreach(var enableAgain in new[] { false, true })
                    {
                        onExpiry = () =>
                        {
                            testTimer.WriteDoubleWord((long)Control, 0);
                            if(enableAgain)
                            {
                                testTimer.WriteDoubleWord((long)Control, Enable);
                            }
                        };
                        testTimer.WriteDoubleWord((long)Control, 0);
                        testTimer.WriteDoubleWord((long)Prescaler, sirc | Bypass);
                        testTimer.WriteDoubleWord((long)Compare, 7);
                        testTimer.WriteDoubleWord((long)InterruptEnable, 3);
                        testTimer.WriteDoubleWord((long)Control, Enable);
                        earlier.Reset();
                        earlier.Enabled = true;
                        RunFor(filterDuration);
                        Expect(testTimer.ReadDoubleWord((long)Control) == (enableAgain ? Enable : 0),
                            "the control callback has executed at the queued comparison deadline");
                        CheckCleared($"a queued time comparison cannot advance or signal after clearing EN, restarted={enableAgain}");

                        testTimer.WriteDoubleWord((long)Control, Enable);
                        RunFor(filterDuration - 1);
                        Expect(testTimer.ReadDoubleWord((long)Status) == 0, "the newly enabled counter has not compared yet");
                        RunFor(1);
                        Expect(testTimer.ReadDoubleWord((long)Status) == 1 && testTimer.IRQ.IsSet
                            && testTimer.DMARequest.IsSet && testTimer.CompareTrigger.IsSet,
                            "restarted time mode publishes all requests after a full interval");
                    }

                    // Keep CCF set so the earlier callback can replace CMP at the eighth SIRC tick.
                    testTimer.WriteDoubleWord((long)Control, FreeRunning);
                    testTimer.WriteDoubleWord((long)Prescaler, sirc | Bypass);
                    testTimer.WriteDoubleWord((long)Compare, 3);
                    testTimer.WriteDoubleWord((long)InterruptEnable, 3);
                    onExpiry = () => testTimer.WriteDoubleWord((long)Compare, 15);
                    earlier.Reset();
                    earlier.Enabled = true;
                    testTimer.WriteDoubleWord((long)Control, FreeRunning | Enable);
                    RunFor(334);
                    CheckState(4, true, true, "the first match permits live CMP writes");
                    testTimer.WriteDoubleWord((long)Compare, 7);
                    RunFor(332);
                    CheckState(7, true, false, "CCF survives the first trigger pulse");
                    Expect(testTimer.ReadDoubleWord((long)Compare) == 7, "the second comparison is armed");
                    RunFor(1);
                    testTimer.WriteDoubleWord((long)LatchCounter, 0);
                    Expect(testTimer.ReadDoubleWord((long)Compare) == 15 && testTimer.ReadDoubleWord((long)Counter) == 8,
                        "replacing CMP at the queued match cannot advance the free-running counter to the new target");
                    testTimer.WriteDoubleWord((long)Status, 1);
                    RunFor(666);
                    CheckState(15, false, false, "the new comparison is still pending at 1333 ns");
                    RunFor(1);
                    CheckState(16, true, true, "the new comparison raises CCF, IRQ, DMA and the trigger at 1334 ns");
                    RunFor(82);
                    CheckState(16, true, true, "the trigger stays high until the seventeenth SIRC tick");
                    RunFor(1);
                    CheckState(17, true, false, "only the trigger drops after one tick");

                    bus.WriteDoubleWord(TimerClock, ipcSircEnabled);
                    testTimer.WriteDoubleWord((long)Control, PulseMode | FreeRunning);
                    testTimer.WriteDoubleWord((long)Prescaler, filterEight);
                    testTimer.WriteDoubleWord((long)Compare, 0);
                    testTimer.OnGPIO(0, false);
                    testTimer.WriteDoubleWord((long)Control, Enable | PulseMode | FreeRunning);
                    onExpiry = () => bus.WriteDoubleWord(TimerClock, ipcSirc);
                    testTimer.OnGPIO(0, true);
                    earlier.Reset();
                    earlier.Enabled = true;
                    RunFor(filterDuration);
                    Expect(bus.ReadDoubleWord(TimerClock) == ipcSirc, "IPC stops the filter before its queued callback");
                    CheckCleared("a filter expiry delivered after the clock stops cannot raise CCF, IRQ, DMA or the trigger");
                    testTimer.OnGPIO(0, false);
                    bus.WriteDoubleWord(TimerClock, ipcSircEnabled);
                    RunFor(filterDuration);
                    CheckCleared("a pulse withdrawn while gated cannot qualify after IPC reopens");

                    onExpiry = () =>
                    {
                        bus.WriteDoubleWord(TimerClock, ipcSirc);
                        testTimer.OnGPIO(0, false);
                        testTimer.OnGPIO(0, true);
                    };
                    testTimer.OnGPIO(0, true);
                    earlier.Reset();
                    earlier.Enabled = true;
                    RunFor(filterDuration);
                    Expect(bus.ReadDoubleWord(TimerClock) == ipcSirc, "the IPC gate closed at the old filter deadline");
                    CheckCleared("a queued expiry cannot qualify the replacement edge with IPC gated");
                    RunFor(filterDuration);
                    CheckCleared("the replacement edge remains pending while IPC is gated");

                    bus.WriteDoubleWord(TimerClock, ipcSircEnabled);
                    RunFor(filterDuration - 1);
                    CheckCleared("the replacement edge needs eight active filter cycles after IPC reopens");
                    RunFor(1);
                    testTimer.WriteDoubleWord((long)LatchCounter, 0);
                    Expect(testTimer.ReadDoubleWord((long)Counter) == 1 && testTimer.ReadDoubleWord((long)Status) == 1
                        && testTimer.IRQ.IsSet && testTimer.DMARequest.IsSet && testTimer.CompareTrigger.IsSet,
                        "the replacement edge compares once after its own filter window");

                    testTimer.WriteDoubleWord((long)Control, PulseMode | FreeRunning);
                    testTimer.OnGPIO(0, false);
                    testTimer.WriteDoubleWord((long)Control, Enable | PulseMode | FreeRunning);
                    onExpiry = () => bus.WriteDoubleWord(TimerClock, ipcSirc);
                    testTimer.OnGPIO(0, true);
                    earlier.Reset();
                    earlier.Enabled = true;
                    RunFor(filterDuration);
                    Expect(bus.ReadDoubleWord(TimerClock) == ipcSirc, "IPC gates a completed window with the input still high");
                    RunFor(filterDuration);
                    CheckCleared("the held input cannot signal while IPC is gated");
                    bus.WriteDoubleWord(TimerClock, ipcSircEnabled);
                    testTimer.WriteDoubleWord((long)LatchCounter, 0);
                    Expect(testTimer.ReadDoubleWord((long)Counter) == 1 && testTimer.ReadDoubleWord((long)Status) == 1
                        && testTimer.IRQ.IsSet && testTimer.DMARequest.IsSet && testTimer.CompareTrigger.IsSet,
                        "IPC resumes the completed window without waiting another eight cycles");
                    testTimer.WriteDoubleWord((long)Status, 1);
                    RunFor(filterDuration);
                    testTimer.WriteDoubleWord((long)LatchCounter, 0);
                    Expect(testTimer.ReadDoubleWord((long)Counter) == 1 && testTimer.ReadDoubleWord((long)Status) == 0
                        && !testTimer.IRQ.IsSet && !testTimer.DMARequest.IsSet,
                        "the held input qualifies only once");
                }
                finally
                {
                    earlier.Enabled = false;
                    testTimer.WriteDoubleWord((long)Control, 0);
                    bus.WriteDoubleWord(TimerClock, originalClock);
                }

                void CheckCleared(string description) => CheckState(0, false, false, description);

                void CheckState(uint count, bool requests, bool trigger, string description)
                {
                    testTimer.WriteDoubleWord((long)LatchCounter, 0);
                    Expect(testTimer.ReadDoubleWord((long)Counter) == count && testTimer.ReadDoubleWord((long)Status) == (requests ? 1u : 0u)
                        && testTimer.IRQ.IsSet == requests && testTimer.DMARequest.IsSet == requests
                        && testTimer.CompareTrigger.IsSet == trigger, description);
                }
            }

            public void CheckLiveComparisonWrite()
            {
                bus.WriteDoubleWord(TimerClock, 0x201);
                Write(Prescaler, 0x10); // Functional clock divided by eight.
                Write(Compare, 1);
                Write(Control, Enable);
                RunFor(1_333);
                Expect(!Flag, "before the first divided comparison");
                RunFor(1);
                Expect(Flag, "first divided comparison at 1334 ns");
                RunFor(216);
                Write(Compare, 2);
                Expect(Read(Compare) == 2 && LatchCount() == 0, "CCF permits CMP to change during an active prescaler interval");
                Write(Status, 1);
                Write(Compare, 3);
                Expect(Read(Compare) == 2, "a live CMP write with CCF clear is ignored");
                bus.WriteDoubleWord(TimerClock, 0x200);
                RunFor(500);
                bus.WriteDoubleWord(TimerClock, 0x201);
                RunFor(1_783);
                Expect(!Flag && LatchCount() == 2, "before the new compare at the original prescaler phase");
                RunFor(1);
                Expect(Flag && LatchCount() == 0, "the new compare occurs at 3334 ns of active time");
            }

            public void CheckFunctionalDivider()
            {
                const uint sircDiv7 = 0x60201, sircDiv5 = 0x40201, crystalDiv3 = 0x20401;
                Write(Control, 0);
                bus.WriteDoubleWord(TimerClock, sircDiv7);
                Write(Prescaler, Bypass);
                Write(Compare, 11);
                Write(Control, Enable);
                RunFor(6_999);
                Expect(!Flag && LatchCount() == 11, "before twelve SIRC/7 counter ticks");
                RunFor(1);
                Expect(Flag && LatchCount() == 0, "twelve SIRC/7 ticks compare at 7000 ns");

                Write(Control, 0);
                Write(Prescaler, 8); // Divide the functional clock by four inside lpTMR.
                Write(Compare, 2);
                Write(Control, Enable);
                RunFor(3_500);
                Expect(!Flag && LatchCount() == 1, "one CNT increment and two prescaler cycles at SIRC/7");
                bus.WriteDoubleWord(TimerClock, sircDiv5);
                RunFor(2_499);
                Expect(!Flag && LatchCount() == 2, "before the last of six SIRC/5 cycles");
                RunFor(1);
                Expect(Flag && LatchCount() == 0, "IPC divider changes preserve elapsed lpTMR prescaler cycles");

                Write(Control, PulseMode | Input(3));
                bus.WriteDoubleWord(SXOSCControl, 9);
                bus.WriteDoubleWord(TimerClock, crystalDiv3);
                Write(Prescaler, 0x18); // Eight cycles of the divided SXOSC.
                Write(Compare, 0);
                gpioe.OnGPIO(2, false);
                Write(Control, Enable | PulseMode | Input(3));
                gpioe.OnGPIO(2, true);
                RunFor(732_421);
                Expect(!Flag, "before twenty-four SXOSC source cycles");
                RunFor(1);
                Expect(Flag && timer.CompareTrigger.IsSet, "eight SXOSC/3 filter ticks qualify the pulse at 732422 ns");

                Write(Control, PulseMode | Input(3));
                bus.WriteDoubleWord(TimerClock, sircDiv7);
                gpioe.OnGPIO(2, false);
                Write(Control, Enable | PulseMode | Input(3));
                gpioe.OnGPIO(2, true);
                RunFor(3_500);
                Expect(!Flag, "before the last two filter ticks at SIRC/7");
                bus.WriteDoubleWord(TimerClock, sircDiv5);
                RunFor(833);
                Expect(!Flag, "before the two remaining filter ticks at SIRC/5");
                RunFor(1);
                Expect(Flag && timer.CompareTrigger.IsSet, "IPC divider changes preserve elapsed pulse filter ticks");
                Write(Control, 0);
            }

            public void CheckFractionalPLLComparison()
            {
                const ulong clockStatus = 0x4007c008, pllControl = 0x4007c020;
                const uint pllLocked = 1u << 5, fircFractionalPll = 0x00180a11, pllDividedBySix = 0x00050501;
                bus.WriteDoubleWord(pllControl, fircFractionalPll);
                RunFor(620_000);
                Expect((bus.ReadDoubleWord(clockStatus) & pllLocked) != 0, "the FIRC-derived fractional PLL is locked");

                Write(Control, 0);
                bus.WriteDoubleWord(TimerClock, pllDividedBySix);
                Write(Prescaler, Bypass);
                Write(Compare, 1);
                Write(InterruptEnable, 1);
                Write(Control, Enable);
                // Two timer cycles at 1,200,000,000/(11 * 6) Hz take exactly 110 ns.
                RunFor(109);
                Expect(!Flag && !timer.IRQ.IsSet && !timer.CompareTrigger.IsSet, "fractional PLL comparison is pending at 109 ns");
                RunFor(1);
                Expect(Flag && timer.IRQ.IsSet && timer.CompareTrigger.IsSet, "fractional PLL comparison sets CCF, IRQ and trigger at 110 ns");
                Write(Control, 0);
            }

            public void CheckPowerDownWakeAndRetention()
            {
                var cpu = (CortexM)machine["sysbus.cpu"];
                var pcu = (YuntuPowerController)machine["sysbus.pcu"];
                var rcu = (YuntuResetController)machine["sysbus.rcu"];
                const uint restartPolling = PowerDownResetHandler + 0x40;
                const uint wakeSource = 1u << 2;

                LoadPowerDownBootCounter();
                // The Yuntu ME0 polling demo's RestartInit restores IPC for lpTMR, clears CCF,
                // and requests PowerDown again using the retained timer and WKU.MER setup.
                cpu.AssembleBlock(restartPolling,
                    $"ldr r0, =0x{TimerClock:x}\nldr r1, =0x201\nstr r1, [r0]\n"
                    + $"ldr r0, =0x{Base + Status:x}\nmovs r1, #1\nstr r1, [r0]\n"
                    + $"ldr r0, =0x{PowerControl:x}\nstr r1, [r0]\n"
                    + "ldr r0, =0xe000ed10\nmovs r1, #4\nstr r1, [r0]\nwfi\nb .");
                cpu.VectorTableOffset = PowerDownVectors;

                bus.WriteDoubleWord(PowerControl, 1);
                bus.WriteDoubleWord(SIRCControl, 9);
                bus.WriteDoubleWord(TimerClock, 0x201);
                bus.WriteDoubleWord(WakeModuleEnable, wakeSource);
                Write(Prescaler, 0x21); // Retained SIRC divided by 32.
                Write(Compare, 374);
                Write(InterruptEnable, 3);
                Write(Control, Enable);
                var resetStatus = rcu.ReadDoubleWord(0);
                var resets = 0;
                void CountReset(IMachine _)
                {
                    resets++;
                    cpu.VectorTableOffset = PowerDownVectors;
                }
                machine.MachineReset += CountReset;
                try
                {
                    machine.ScheduleAction(TimeInterval.FromMicroseconds(20u), _ => { });
                    RunFor(100_000);
                    Expect(pcu.IsPowerDown && resets == 0 && bus.ReadDoubleWord(PowerDownBootCount) == 1,
                        $"synthetic firmware enters PowerDown via WFI (PC={cpu.PC}, boots={bus.ReadDoubleWord(PowerDownBootCount)}, "
                        + $"resets={resets}, mode={pcu.IsPowerDown}, SCR={bus.ReadDoubleWord(0xe000ed10):x}, "
                        + $"clocked={cpu.Clocked}, first-op={bus.ReadDoubleWord(PowerDownResetHandler):x})");
                    Expect(LatchCount() == 37 && !Flag, "direct SIRC counts in PowerDown before comparison");
                    RunFor(899_999);
                    Expect(pcu.IsPowerDown && resets == 0 && LatchCount() == 374 && !Flag,
                        "one nanosecond before the direct SIRC match");
                    RunFor(1);
                    Expect(Flag, "lpTMR compares after 1 ms of retained SIRC");
                    RunFor(50_000);
                    Expect(resets == 1 && rcu.WasPowerDownWake && !pcu.IsPowerDown && bus.ReadDoubleWord(PowerDownBootCount) == 2,
                        "WKU.MER routes the comparison to a PowerDown wake reset");
                    Expect(Flag && timer.IRQ.IsSet && timer.DMARequest.IsSet && Read(Control) == Enable
                        && Read(Prescaler) == 0x21 && Read(Compare) == 374 && Read(InterruptEnable) == 3,
                        "lpTMR control, clock selection and both requests survive the wake reset");
                    Expect(bus.ReadDoubleWord(WakeModuleEnable) == wakeSource && rcu.ReadDoubleWord(0) == resetStatus,
                        "wake mask and RCU reset status survive the wake reset");

                    cpu.PC = restartPolling | 1;
                    RunFor(100_000);
                    Expect(pcu.IsPowerDown && resets == 1 && bus.ReadDoubleWord(PowerDownBootCount) == 2,
                        "RestartInit reenters PowerDown without an immediate wake from the previous comparison");
                    Expect(!Flag && !timer.IRQ.IsSet && !timer.DMARequest.IsSet,
                        "RestartInit clears the retained compare flag and both requests");
                    RunFor(1_000_000);
                    Expect(resets == 2 && rcu.WasPowerDownWake && !pcu.IsPowerDown && bus.ReadDoubleWord(PowerDownBootCount) == 3,
                        "the next comparison wakes from PowerDown using the original WKU.MER setup");
                    Expect(Flag && timer.IRQ.IsSet && timer.DMARequest.IsSet && Read(Control) == Enable
                        && Read(Prescaler) == 0x21 && Read(Compare) == 374 && Read(InterruptEnable) == 3,
                        "the second wake retains the timer configuration and requests");
                    Expect(bus.ReadDoubleWord(WakeModuleEnable) == wakeSource && rcu.ReadDoubleWord(0) == resetStatus,
                        "the second wake retains the wake mask and RCU reset status");
                    timer.CompleteDMARequest();
                    Expect(!Flag && !timer.IRQ.IsSet && !timer.DMARequest.IsSet, "DMA completion clears the retained lpTMR flag");
                }
                finally
                {
                    machine.MachineReset -= CountReset;
                }
            }

            public void CheckPowerDownPulseWake()
            {
                const int pulsePin = 2;
                const uint pulseAlt = 3u << 8, wakeSource = 1u << 2, compare = 2;
                const ulong wakePinFlags = 0x40062020;
                var pulseMode = PulseMode | Input(3);
                var cpu = (CortexM)machine["sysbus.cpu"];
                var scu = (YuntuSystemClock)machine["sysbus.scu"];
                var pcu = (YuntuPowerController)machine["sysbus.pcu"];
                var rcu = (YuntuResetController)machine["sysbus.rcu"];
                var resetStatus = rcu.ReadDoubleWord(0);

                LoadPowerDownBootCounter();
                cpu.VectorTableOffset = PowerDownVectors;
                bus.WriteDoubleWord(PowerControl, 1);
                bus.WriteDoubleWord(SIRCControl, 1);
                bus.WriteDoubleWord(SXOSCControl, 0);
                bus.WriteDoubleWord(TimerClock, 1);
                bus.WriteDoubleWord(WakeModuleEnable, wakeSource);
                gpioe.OnGPIO(pulsePin, false);
                bus.WriteDoubleWord(PortEControl + pulsePin * sizeof(uint), pulseAlt);
                Write(Control, pulseMode);
                Write(Prescaler, Bypass);
                Write(Compare, compare);
                Write(InterruptEnable, 1);
                Write(Control, pulseMode | Enable);
                Expect(Read(Control) == (pulseMode | Enable), "PE2 pulse-counter mode is armed before WFI");

                var resets = 0;
                void CountReset(IMachine _)
                {
                    resets++;
                    cpu.VectorTableOffset = PowerDownVectors;
                }

                machine.MachineReset += CountReset;
                try
                {
                    machine.ScheduleAction(TimeInterval.FromMicroseconds(20u), _ => { });
                    RunFor(100_000);
                    Expect(pcu.IsPowerDown && resets == 0 && bus.ReadDoubleWord(PowerDownBootCount) == 1 &&
                        scu.SourceFrequency(2) == 0 && scu.SourceFrequency(4) == 0 && !Flag && !timer.IRQ.IsSet,
                        "guest WFI enters PowerDown without retained oscillators or a pending comparison");

                    for(var pulse = 1; pulse <= compare; pulse++)
                    {
                        Pulse(gpioe, pulsePin);
                        RunFor(20_000);
                        Expect(pcu.IsPowerDown && resets == 0 && !Flag && !timer.IRQ.IsSet,
                            $"PE2 pulse {pulse} leaves the comparison pending and the guest in PowerDown");
                    }

                    gpioe.OnGPIO(pulsePin, true);
                    RunFor(50_000);
                    Expect(resets == 1 && rcu.WasPowerDownWake && !pcu.IsPowerDown,
                        $"the third rising edge wakes through one reset (resets={resets}, CCF={Flag}, IRQ={timer.IRQ.IsSet}, PowerDown={pcu.IsPowerDown})");
                    // A host pin change can defer reset until the end of this time grant.
                    RunFor(50_000);
                    Expect(resets == 1 && bus.ReadDoubleWord(PowerDownBootCount) == 2,
                        $"the CPU executes the retained reset vector exactly once (PC={cpu.PC}, boots={bus.ReadDoubleWord(PowerDownBootCount)})");
                    Expect(Flag && timer.IRQ.IsSet && Read(Control) == (pulseMode | Enable) && Read(Prescaler) == Bypass && Read(Compare) == compare,
                        "the reset preserves CCF and the direct pulse-counter configuration");
                    Expect(bus.ReadDoubleWord(WakeModuleEnable) == wakeSource && rcu.ReadDoubleWord(0) == resetStatus &&
                        bus.ReadDoubleWord(wakePinFlags) == 0, "only the internal lpTMR WKU route was armed and RSSR is unchanged");
                    Write(Status, 1);
                    Expect(!Flag && !timer.IRQ.IsSet, "W1C clears the retained CCF and lowers the IRQ");
                }
                finally
                {
                    machine.MachineReset -= CountReset;
                }
            }

            private void LoadPowerDownBootCounter()
            {
                // Count reset entries in retained SRAM, entering WFI on the first boot only.
                bus.WriteDoubleWord(PowerDownVectors, 0x20003000);
                bus.WriteDoubleWord(PowerDownVectors + 4, PowerDownResetHandler | 1);
                bus.WriteDoubleWord(PowerDownResetHandler, 0x68014805); // ldr r0, =bootCount; ldr r1, [r0]
                bus.WriteDoubleWord(PowerDownResetHandler + 4, 0x60013101); // adds r1, #1; str r1, [r0]
                bus.WriteDoubleWord(PowerDownResetHandler + 8, 0xd1032901); // cmp r1, #1; bne spin
                bus.WriteDoubleWord(PowerDownResetHandler + 12, 0x23044a03); // ldr r2, =SCB_SCR; movs r3, #4
                bus.WriteDoubleWord(PowerDownResetHandler + 16, 0xbf306013); // str r3, [r2]; wfi
                // Keep the core awake for RestartInit. Portable TLib treats a self-branch as WFI.
                bus.WriteDoubleWord(PowerDownResetHandler + 20, 0xe7fdbf00); // spin: nop; b spin
                bus.WriteDoubleWord(PowerDownResetHandler + 24, PowerDownBootCount);
                bus.WriteDoubleWord(PowerDownResetHandler + 28, 0xe000ed10);
                bus.WriteDoubleWord(PowerDownBootCount, 0);
            }

            public void CheckGuestCounterStart()
            {
                const uint vectorTable = 0x20000000, handler = vectorTable + 0x100;
                const uint literals = vectorTable + 0x400, result = vectorTable + 0x900;
                const uint branches = 128;
                var cpu = (CortexM)machine["sysbus.cpu"];
                cpu.PerformanceInMips = 100;
                bus.WriteDoubleWord(vectorTable, vectorTable + 0x3000);
                bus.WriteDoubleWord(vectorTable + 4, handler | 1);
                bus.WriteDoubleWord(literals, (uint)Base);
                bus.WriteDoubleWord(literals + 4, result);
                bus.WriteDoubleWord(result, uint.MaxValue);
                bus.WriteDoubleWord(TimerClock, 1);
                Write(Prescaler, Bypass | 1); // SIRC at 12 MHz.
                Write(Compare, ushort.MaxValue);

                bus.WriteWord(handler, 0x48bf); // ldr r0, =lpTMR0
                bus.WriteWord(handler + 2, 0x2101); // movs r1, #1
                for(var branch = 0u; branch < branches; branch++)
                {
                    // Cross translation-block boundaries before the first peripheral access.
                    bus.WriteWord(handler + 4 + 2 * branch, 0xe7ff); // b to the next instruction
                }
                var sample = handler + 4 + 2 * branches;
                bus.WriteWord(sample, 0x6001); // str r1, [r0, #0] (CTRL.EN)
                bus.WriteWord(sample + 2, 0x6141); // str r1, [r0, #20] (LCNT)
                bus.WriteWord(sample + 4, 0x6982); // ldr r2, [r0, #24] (CNT)
                bus.WriteWord(sample + 6, 0x487e); // ldr r0, =result
                bus.WriteWord(sample + 8, 0x6002); // str r2, [r0]
                bus.WriteWord(sample + 10, 0xe7fe); // b .
                cpu.VectorTableOffset = vectorTable;

                RunFor(25_000);
                var count = bus.ReadDoubleWord(result);
                Expect(count == 0, $"guest latches CNT before the first SIRC tick (latched {count})");
            }

            public void CheckGuestCounterLatch()
            {
                const uint observations = 0x20002000, finished = 0x5a;
                var cpu = (YuntuCortexM)machine["sysbus.cpu"];
                var split = RunTrial(splitBlocks: true);
                // LCNT captures 28 and 40 cycles at 2400 and 3400 ns. The following LDRs are one
                // instruction later, when a live 12 MHz counter would already read 30 and 42.
                Expect(split == (28u, 40u, 2_500UL, 3_500UL), $"CNT reads at 2500/3500 ns must preserve both LCNT snapshots, got {split}");
                var inline = RunTrial(splitBlocks: false);
                Expect(inline == split, $"inline LCNT snapshots match the split values and times, expected {split}, got {inline}");

                (uint FirstCount, uint SecondCount, ulong FirstTime, ulong SecondTime) RunTrial(bool splitBlocks)
                {
                    var entry = splitBlocks ? 0x20001000u : 0x20001200u;
                    var firstBoundary = splitBlocks ? "b.n first_capture" : "nop";
                    var secondBoundary = splitBlocks ? "b.n second_capture" : "nop";
                    cpu.IsHalted = true;
                    bus.WriteDoubleWord(TimerClock, 1);
                    Write(Control, 0);
                    Write(Prescaler, Bypass | 1);
                    Write(Compare, ushort.MaxValue);
                    bus.WriteDoubleWord(observations, uint.MaxValue);
                    bus.WriteDoubleWord(observations + 4, uint.MaxValue);
                    bus.WriteDoubleWord(observations + 8, 0);
                    cpu.AssembleBlock(entry, $@"
movw r0, #0x{Base & 0xffff:x}
movt r0, #0x{Base >> 16:x}
movs r1, #1
movw r4, #0x{observations & 0xffff:x}
movt r4, #0x{observations >> 16:x}
.rept 18
nop
.endr
{firstBoundary}
first_capture:
str.n r1, [r0, #{LatchCounter}]
ldr.n r2, [r0, #{Counter}]
str.n r2, [r4]
.rept 6
nop
.endr
{secondBoundary}
second_capture:
str.n r1, [r0, #{LatchCounter}]
ldr.n r2, [r0, #{Counter}]
str.n r2, [r4, #4]
movs r2, #{finished}
str.n r2, [r4, #8]
wait_for_monitor:
nop
b.n wait_for_monitor");

                    ulong? firstTime = null, secondTime = null;
                    uint RecordSnapshot(uint value, long offset)
                    {
                        if(offset == (long)Counter)
                        {
                            var now = machine.ClockSource.CurrentValue.Ticks;
                            if(!firstTime.HasValue)
                            {
                                firstTime = now;
                            }
                            else
                            {
                                secondTime ??= now;
                            }
                        }
                        return value;
                    }

                    cpu.PerformanceInMips = 10;
                    cpu.SP = 0x20003000;
                    cpu.PC = entry | 1;
                    var start = machine.ClockSource.CurrentValue.Ticks;
                    bus.SetHookAfterPeripheralRead<uint>(timer, RecordSnapshot);
                    Write(Control, Enable);
                    cpu.IsHalted = false;
                    try
                    {
                        RunFor(8_000);
                    }
                    finally
                    {
                        cpu.IsHalted = true;
                        bus.SetHookAfterPeripheralRead<uint>(timer, null);
                    }

                    Expect(bus.ReadDoubleWord(observations + 8) == finished && firstTime.HasValue && secondTime.HasValue,
                        $"guest completed both counter snapshots, split blocks={splitBlocks}");
                    return (bus.ReadDoubleWord(observations), bus.ReadDoubleWord(observations + 4),
                        firstTime.Value - start, secondTime.Value - start);
                }
            }

            public void CheckGuestFirstIRQ()
            {
                const uint observations = 0x20002000;
                var cpu = (YuntuCortexM)machine["sysbus.cpu"];
                RunTrial(splitBlock: true);
                if(cpu.GetRuntimeCapabilities().Contains(" mmio_prefix_sync=1", StringComparison.Ordinal))
                {
                    RunTrial(splitBlock: false);
                }

                void RunTrial(bool splitBlock)
                {
                    var entry = splitBlock ? 0x20001000u : 0x20001200u;
                    var boundary = splitBlock ? "b.n enable_timer" : "nop";
                    cpu.IsHalted = true;
                    bus.WriteDoubleWord(TimerClock, 1);
                    Write(Control, 0);
                    Write(Prescaler, Bypass | 1); // SIRC at 12 MHz.
                    Write(Compare, 11);
                    Write(InterruptEnable, 1);
                    bus.WriteDoubleWord(observations, 0);
                    bus.WriteDoubleWord(observations + 4, 0);
                    cpu.AssembleBlock(entry, $@"
movw r0, #0x{Base & 0xffff:x}
movt r0, #0x{Base >> 16:x}
movs r1, #1
movw r4, #0x{observations & 0xffff:x}
movt r4, #0x{observations >> 16:x}
.rept 54
nop
.endr
{boundary}
enable_timer:
str.n r1, [r0]
.rept 4
nop
.endr
str.n r1, [r4]
.rept 8
nop
.endr
str.n r1, [r4, #4]
wait_for_monitor:
nop
b.n wait_for_monitor");

                    ulong? irqAt = null;
                    uint firstMarkerAtIRQ = 0, secondMarkerAtIRQ = 0;
                    void ObserveIRQ(bool high)
                    {
                        if(high && !irqAt.HasValue)
                        {
                            irqAt = machine.ClockSource.CurrentValue.Ticks;
                            firstMarkerAtIRQ = bus.ReadDoubleWord(observations);
                            secondMarkerAtIRQ = bus.ReadDoubleWord(observations + 4);
                        }
                    }

                    cpu.PerformanceInMips = 10;
                    cpu.SP = 0x20003000;
                    cpu.PC = entry | 1;
                    var start = machine.ClockSource.CurrentValue.Ticks;
                    timer.IRQ.AddStateChangedHook(ObserveIRQ);
                    try
                    {
                        cpu.IsHalted = false;
                        cpu.TimeHandle.Enabled = true;
                        RunFor(10_000);
                    }
                    finally
                    {
                        cpu.IsHalted = true;
                        timer.IRQ.RemoveStateChangedHook(ObserveIRQ);
                    }

                    Expect(irqAt.HasValue && Flag, $"the guest enables the timer and it sets CCF, split block={splitBlock}");
                    var delay = irqAt.Value - start;
                    // 60 guest instructions at 10 MIPS followed by 12 SIRC cycles.
                    Expect(delay is >= 6_900 and <= 7_100,
                        $"first IRQ follows the enable store by 12 SIRC cycles, got {delay} ns from entry, split block={splitBlock}");
                    Expect(firstMarkerAtIRQ == 1 && secondMarkerAtIRQ == 0,
                        $"IRQ arrives between ordinary guest stores at 6.5 and 7.4 us, split block={splitBlock}");
                    Expect(bus.ReadDoubleWord(observations + 4) == 1, "the later guest store completes after the first IRQ");
                }
            }

            public void CheckGuestCompareTiming()
            {
                const uint entry = 0x20001000, sircDiv12 = 0xb0201;
                const uint irqEnable = 1, dmaEnable = 2;
                var cpu = (CortexM)machine["sysbus.cpu"];
                cpu.IsHalted = true;
                bus.WriteDoubleWord(TimerClock, sircDiv12);
                Write(Prescaler, Bypass);
                Write(Compare, 3); // The fourth 1 MHz tick sets CCF and resets CNT.
                Write(InterruptEnable, irqEnable | dmaEnable);

                cpu.AssembleBlock(entry, $@"
movw r0, #0x{Base & 0xffff:x}
movt r0, #0x{Base >> 16:x}
movs r1, #1
movs r2, #{dmaEnable}
movs r7, #{irqEnable | dmaEnable}
.rept 30
nop
.endr
str.n r1, [r0, #{LatchCounter}]
ldr.n r3, [r0, #{Counter}]
nop
nop
ldr.n r4, [r0, #{Status}]
nop
ldr.n r5, [r0, #{Status}]
nop
str.n r1, [r0, #{LatchCounter}]
ldr.n r6, [r0, #{Counter}]
nop
str.n r2, [r0, #{InterruptEnable}]
nop
nop
str.n r7, [r0, #{InterruptEnable}]
nop
nop
nop
str.n r1, [r0, #{Status}]
nop
ldr.n r7, [r0, #{Status}]
wfi
b .");
                cpu.PerformanceInMips = 10;
                cpu.SP = 0x20003000;
                cpu.PC = entry | 1;
                var reads = new List<(ulong Time, uint Value)>();
                var edges = new List<(ulong Time, bool High)>();
                var dmaEdges = new List<(ulong Time, bool High)>();
                var start = machine.ClockSource.CurrentValue.Ticks;
                void RecordIRQ(bool high) => edges.Add((machine.ClockSource.CurrentValue.Ticks - start, high));
                void RecordDMA(bool high) => dmaEdges.Add((machine.ClockSource.CurrentValue.Ticks - start, high));
                uint RecordRead(uint value, long offset)
                {
                    if(offset == (long)Status) reads.Add((machine.ClockSource.CurrentValue.Ticks - start, value));
                    return value;
                }

                bus.SetHookAfterPeripheralRead<uint>(timer, RecordRead);
                timer.IRQ.AddStateChangedHook(RecordIRQ);
                timer.DMARequest.AddStateChangedHook(RecordDMA);
                try
                {
                    Write(Control, Enable);
                    cpu.IsHalted = false;
                    RunFor(7_000);
                }
                finally
                {
                    cpu.IsHalted = true;
                    timer.DMARequest.RemoveStateChangedHook(RecordDMA);
                    timer.IRQ.RemoveStateChangedHook(RecordIRQ);
                    bus.SetHookAfterPeripheralRead<uint>(timer, null);
                }

                Expect(cpu.GetRegister(3).RawValue == 3 && cpu.GetRegister(6).RawValue == 0,
                    "LCNT captures CNT before and after the 4 us comparison");
                Expect(reads.Count == 3 && reads[0] == (3_900UL, 0u) && reads[1] == (4_100UL, 1u) && reads[2] == (5_500UL, 0u),
                    $"guest STS loads at 3900, 4100 and 5500 ns must see CCF clear, set and clear, got {string.Join(", ", reads)}");
                Expect(edges.Count == 4 && edges[0] == (4_000UL, true) && edges[1] == (4_600UL, false) &&
                    edges[2] == (4_900UL, true) && edges[3] == (5_300UL, false),
                    $"IRQ58 must follow comparison, masking, unmasking and W1C at 4000, 4600, 4900 and 5300 ns, got {string.Join(", ", edges)}");
                Expect(dmaEdges.Count == 2 && dmaEdges[0] == (4_000UL, true) && dmaEdges[1] == (5_300UL, false),
                    $"DMA stays asserted across IRQ masking until W1C, got {string.Join(", ", dmaEdges)}");
                Expect(!Flag && !timer.IRQ.IsSet && !timer.DMARequest.IsSet && Read(InterruptEnable) == (irqEnable | dmaEnable),
                    "W1C leaves IRQ58 and DMA enabled and inactive");
            }

            public void CheckGuestLiveComparisonWrite()
            {
                const uint entry = 0x20001400, observations = 0x20002000;
                const uint sircDiv12 = 0xB0201, newCompare = 8;
                var cpu = (YuntuCortexM)machine["sysbus.cpu"];
                var native = cpu.GetRuntimeCapabilities().Contains(" mmio_prefix_sync=1", StringComparison.Ordinal);
                var boundary = native ? "nop" : "b.n write_cmp";
                cpu.IsHalted = true;
                bus.WriteDoubleWord(TimerClock, sircDiv12);
                Write(Control, 0);
                Write(Prescaler, Bypass); // 1 MHz functional clock.
                Write(Compare, 15);
                Write(InterruptEnable, 0);
                Write(Control, Enable);
                RunFor(17_000);
                Expect(Flag && !timer.CompareTrigger.IsSet && LatchCount() == 1,
                    "the completed comparison leaves CMP writable and the next trigger low");

                bus.WriteDoubleWord(observations, 0);
                bus.WriteDoubleWord(observations + 4, 0);
                cpu.AssembleBlock(entry, $@"
movw r0, #0x{Base & 0xffff:x}
movt r0, #0x{Base >> 16:x}
movs r1, #{newCompare}
movw r4, #0x{observations & 0xffff:x}
movt r4, #0x{observations >> 16:x}
.rept 54
nop
.endr
{boundary}
write_cmp:
str.n r1, [r0, #{Compare}]
.rept 4
nop
.endr
str.n r1, [r4]
.rept 18
nop
.endr
str.n r1, [r4, #4]
wait_for_monitor:
nop
b.n wait_for_monitor");

                ulong? comparedAt = null;
                uint earlyStore = 0, lateStore = 0;
                void ObserveComparison(bool high)
                {
                    if(high && !comparedAt.HasValue)
                    {
                        comparedAt = machine.ClockSource.CurrentValue.Ticks;
                        earlyStore = bus.ReadDoubleWord(observations);
                        lateStore = bus.ReadDoubleWord(observations + 4);
                    }
                }

                cpu.PerformanceInMips = 10;
                cpu.SP = 0x20003000;
                cpu.PC = entry | 1;
                var start = machine.ClockSource.CurrentValue.Ticks;
                timer.CompareTrigger.AddStateChangedHook(ObserveComparison);
                try
                {
                    cpu.IsHalted = false;
                    cpu.TimeHandle.Enabled = true;
                    RunFor(11_000);
                }
                finally
                {
                    cpu.IsHalted = true;
                    timer.CompareTrigger.RemoveStateChangedHook(ObserveComparison);
                }

                Expect(Read(Compare) == newCompare && comparedAt.HasValue, "the accepted guest CMP write brings the next comparison forward");
                Expect(comparedAt.Value - start == 8_000,
                    $"the guest CMP write preserves counter phase, got {comparedAt.Value - start} ns from entry");
                Expect(earlyStore == newCompare && lateStore == 0,
                    "the live CMP deadline is observed between guest stores at 6.5 and 8.4 us");
                Expect(bus.ReadDoubleWord(observations + 4) == newCompare, "the later store still completes");
            }

            public void CheckGuestGateFault()
            {
                const uint vectors = 0x20000000, entry = 0x20001000, handler = 0x20001100, results = 0x20002000;
                const uint stack = 0x20003000, faultStatus = 0xe000ed28, unread = 0xa5, completed = 0x5a;
                const ulong timerStatus = Base + Status;
                var cpu = (CortexM)machine["sysbus.cpu"];
                cpu.IsHalted = true;
                bus.WriteDoubleWord(TimerClock, 1);
                Write(Prescaler, 0x21); // Direct 12 MHz SIRC divided by 32.
                Write(Compare, 3749);
                Write(InterruptEnable, 1);
                Write(Control, Enable);
                bus.WriteDoubleWord(TimerClock, 0);
                RunFor(9_999_999);
                Expect(!Flag && !timer.IRQ.IsSet, "the closed gate precedes the first direct SIRC comparison");
                RunFor(1);
                Expect(Flag && timer.IRQ.IsSet, "direct SIRC reaches the compare deadline with IPC93 closed");

                bus.WriteDoubleWord(vectors, stack);
                bus.WriteDoubleWord(vectors + 4, entry | 1);
                bus.WriteDoubleWord(vectors + 12, handler | 1);
                cpu.AssembleBlock(entry, $@"
ldr r0, ={timerStatus}
ldr r2, ={results}
movs r1, #{unread}
ldr.n r1, [r0]
str r1, [r2, #4]
movs r1, #1
str.n r1, [r0]
ldr r3, ={TimerClock}
str r1, [r3]
ldr r1, [r0]
str r1, [r2, #8]
movs r1, #1
str r1, [r0]
ldr r1, [r0]
str r1, [r2, #12]
movs r1, #{completed}
str r1, [r2, #16]
wfi
b .");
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
                cpu.TimeHandle.Enabled = true;
                try
                {
                    RunFor(1_000_000);
                }
                finally
                {
                    cpu.IsHalted = true;
                }

                var faultCount = bus.ReadDoubleWord(results);
                var closedRead = bus.ReadDoubleWord(results + 4);
                var reopenedRead = bus.ReadDoubleWord(results + 8);
                var clearedRead = bus.ReadDoubleWord(results + 12);
                var trace = $"PC=0x{cpu.PC.RawValue:x}, faults={faultCount}, closed={closedRead}, " +
                    $"reopened={reopenedRead}, cleared={clearedRead}";
                Expect(bus.ReadDoubleWord(results + 16) == completed && faultCount == 2,
                    $"the closed-gate STS read and W1C each raise a fault and the guest finishes, {trace}");
                for(var fault = 1u; fault <= 2; fault++)
                {
                    var record = results + 32 * fault;
                    Expect(bus.ReadDoubleWord(record) == 3 && (bus.ReadDoubleWord(record + 4) & 0xff00) == 0x8200
                        && bus.ReadDoubleWord(record + 8) == timerStatus, $"STS access {fault} raises a precise HardFault at STS");
                }
                Expect(closedRead == unread && reopenedRead == 1,
                    "the faulting read preserves its destination and the faulting W1C preserves CCF");
                Expect(bus.ReadDoubleWord(TimerClock) == 1 && clearedRead == 0 && !timer.IRQ.IsSet,
                    "reopening IPC93 restores guest access and lets the same W1C clear CCF and IRQ");
            }

            private uint LatchCount()
            {
                Write(LatchCounter, 0);
                return Read(Counter);
            }

            private bool Flag => Read(Status) == 1;
            private uint Read(ulong offset) => bus.ReadDoubleWord(Base + offset);
            private void Write(ulong offset, uint value) => bus.WriteDoubleWord(Base + offset, value);
            private static uint Input(uint value) => value << 4;

            private static void Pulse(YuntuGPIO gpio, int pin)
            {
                gpio.OnGPIO(pin, true);
                gpio.OnGPIO(pin, false);
            }

            private static void RunFor(ulong nanoseconds) =>
                EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(nanoseconds));

            private static void Expect(bool condition, string message)
            {
                if(!condition)
                {
                    throw new RecoverableException($"lpTMR {message}");
                }
            }

            private const ulong Base = 0x4005d000, TimerClock = 0x4007d174, SCUDividers = 0x4007c004;
            private const ulong TMUClock = 0x4007d120, TMUProbe = 0x4004800c, TMUInput = 0x40048064;
            private const ulong CIMControl = 0x4007b000, CIMSoftwareTrigger = CIMControl + 0x14;
            private const ulong PowerControl = 0x4007e00c, SIRCControl = 0x4007c014, SXOSCControl = 0x4007c01c;
            private const ulong WakeModuleEnable = 0x40062028;
            private const uint PowerDownVectors = 0x20000000, PowerDownResetHandler = PowerDownVectors + 0x100;
            private const uint PowerDownBootCount = 0x20000ff0;
            private const ulong PortBControl = 0x40013000, PortDControl = 0x40015000, PortEControl = 0x40016000;
            private const ulong Control = 0, Prescaler = 4, InterruptEnable = 8, Status = 0xc;
            private const ulong Compare = 0x10, LatchCounter = 0x14, Counter = 0x18;
            private const uint Enable = 1, PulseMode = 2, FreeRunning = 4, FallingEdge = 8, Bypass = 4;
            private readonly IMachine machine;
            private readonly IBusController bus;
            private readonly IGPIO trigger;
            private readonly YuntuLowPowerTimer timer;
            private readonly YuntuGPIO gpiob, gpiod, gpioe;
        }
    }
}
