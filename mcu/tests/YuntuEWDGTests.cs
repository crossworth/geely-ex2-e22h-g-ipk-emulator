using System;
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
    public static class YuntuEWDGTests
    {
        public static void CheckYuntuEWDGServiceWindows(this IMachine machine)
        {
            Environment.ExitCode = 1;
            ((CortexM)machine["sysbus.cpu"]).Clocked = false;
            var fixture = new WatchdogFixture(machine);
            fixture.CheckDisableAtTimeout(machine);
            fixture.CheckSharedInterruptAndLockedRegisters();
            fixture.CheckServiceWindows();
            fixture.CheckClockAndPins();
            fixture.CheckServiceBusDivision();
            fixture.CheckServiceBusSourceChange();
            Console.WriteLine("EWDG clock selection, pin routing and reset verified");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuEWDGInputPulls(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new WatchdogFixture(machine).CheckInputPulls();
            Console.WriteLine("EWDG input respects pad pulls and external drive");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuEWDGSoftwareReset(this IMachine machine)
        {
            Environment.ExitCode = 1;
            ((CortexM)machine["sysbus.cpu"]).Clocked = false;
            new WatchdogFixture(machine).CheckSoftwareReset();
            Console.WriteLine("EWDG software reset clears faults and write-once locks");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuEWDGLockedWriteFault(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            const uint vectorTable = 0x20000000, thumbCode = 0x20000100, busFaultHandler = 0x20000120;
            bus.WriteDoubleWord(EwdgBase + ClockControl, 3);
            bus.WriteDoubleWord(0xe000ed24, 0x20000);
            bus.WriteDoubleWord(vectorTable, 0x20003000);
            bus.WriteDoubleWord(vectorTable + 4, thumbCode | 1);
            bus.WriteDoubleWord(vectorTable + 5 * 4, busFaultHandler | 1);
            // The Thumb routine writes CLK_CTRL again. Both fall-through and the fault handler loop locally.
            bus.WriteDoubleWord(thumbCode, 0x21034801);
            bus.WriteDoubleWord(thumbCode + 4, 0xe7fe6001);
            bus.WriteDoubleWord(thumbCode + 8, EwdgBase + ClockControl);
            bus.WriteWord(busFaultHandler, 0xe7fe);
            cpu.VectorTableOffset = vectorTable;
            RunFor(100_000);
            Equal(0x8200, bus.ReadDoubleWord(0xe000ed28) & 0x8200, "CFSR.PRECISERR and CFSR.BFARVALID");
            Equal(EwdgBase + ClockControl, bus.ReadDoubleWord(0xe000ed38), "BFAR identifies the locked CLK_CTRL address");
            Equal(5, bus.ReadDoubleWord(0xe000ed04) & 0x1ff, "ICSR.VECTACTIVE identifies BusFault");
            Console.WriteLine("EWDG locked MMIO write raised a precise Cortex-M BusFault");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuEWDGGuestService(this IMachine machine, bool lateKey)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            const uint vectors = 0x20000000, code = 0x20000400, result = 0x20001000;
            const uint sharedIRQ = 1u << 22;
            bus.WriteDoubleWord(0x4007d1ac, 1); // EWDG APB gate, 24 MHz at reset.
            bus.WriteDoubleWord(EwdgBase + CompareLow, 0);
            bus.WriteDoubleWord(EwdgBase + CompareHigh, 83); // 84 SIRC cycles, or 7 us.
            bus.WriteDoubleWord(EwdgBase + ClockControl, 0);
            bus.WriteDoubleWord(vectors, 0x20003000);
            bus.WriteDoubleWord(vectors + 4, code | 1);
            bus.WriteDoubleWord(result, uint.MaxValue);
            bus.WriteDoubleWord(result + 4, uint.MaxValue);
            // At 100 MIPS the writes are 660 or 670 ns apart. Sixteen APB cycles take 667 ns.
            var instructionsBetweenKeys = lateKey ? 66 : 65;
            cpu.AssembleBlock(code, $@"
ldr r0, ={EwdgBase}
ldr r1, ={result}
ldr r5, =0xe000e200
movs r2, #0xa8
movs r3, #0x6c
movs r4, #9
str r4, [r0, #0xc]
.rept 230
nop
.endr
str r2, [r0]
.rept {instructionsBetweenKeys}
nop
.endr
str r3, [r0]
.rept 520
nop
.endr
ldr r4, [r5]
str r4, [r1]
.rept 270
nop
.endr
ldr r4, [r5]
str r4, [r1, #4]
b .
");
            cpu.VectorTableOffset = vectors;
            cpu.PerformanceInMips = 100;
            try
            {
                RunFor(1_000_000);
            }
            finally
            {
                cpu.IsHalted = true;
            }
            var first = bus.ReadDoubleWord(result);
            var second = bus.ReadDoubleWord(result + 4);
            Expect(first != uint.MaxValue && second != uint.MaxValue, "both guest IRQ observations completed");
            Equal(lateKey ? sharedIRQ : 0, first & sharedIRQ, "only the late key leaves the original timeout in effect");
            Equal(sharedIRQ, second & sharedIRQ, "the watchdog eventually pends the shared interrupt");
            Console.WriteLine("EWDG service window follows Cortex-M store timing");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuEWDGCompareStoreMultiple(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint vectors = 0x20000000, code = 0x20000400, fault = 0x20000500, stack = 0x20003000;
            const uint result = 0x20001000, compareBase = EwdgBase + CompareLow;
            const ulong shcsr = 0xe000ed24, cfsr = 0xe000ed28, bfar = 0xe000ed38;
            const ulong timeout = 25_000;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var watchdog = (YuntuExternalWatchdog)machine["sysbus.ewdg0"];

            CheckStores("scalar STR", @"str r1, [r0]
str r2, [r0, #4]
adds r0, #8");
            CheckStores("STMIA", "stmia.w r0!, {r1-r2}");
            Console.WriteLine("EWDG STMIA commits both write-once compare registers");
            Environment.ExitCode = 0;

            void CheckStores(string operation, string stores)
            {
                machine.Reset();
                bus.WriteDoubleWord(0x4007d1ac, 1);
                bus.WriteDoubleWord(EwdgBase + ClockControl, 11); // SIRC / 12 gives a 1 us counter cycle.
                bus.WriteDoubleWord(shcsr, 1u << 17);
                var initialBfar = bus.ReadDoubleWord(bfar);
                bus.WriteDoubleWord(vectors, stack);
                bus.WriteDoubleWord(vectors + 4, code | 1);
                bus.WriteDoubleWord(vectors + 3 * 4, fault | 1);
                bus.WriteDoubleWord(vectors + 5 * 4, fault | 1);
                bus.WriteWord(fault, 0xe7fe);
                bus.WriteDoubleWord(result, uint.MaxValue);
                cpu.AssembleBlock(code, $@"
ldr r0, ={compareBase}
movs r1, #2
movs r2, #24
{stores}
ldr r3, ={result}
str r0, [r3]
b .");
                cpu.VectorTableOffset = vectors;
                cpu.SP = stack;
                cpu.PC = code | 1;
                cpu.PerformanceInMips = 100;
                cpu.IsHalted = false;
                cpu.TimeHandle.Enabled = true;
                try
                {
                    RunFor(5_000);
                }
                finally
                {
                    cpu.IsHalted = true;
                }

                var faultAddress = bus.ReadDoubleWord(bfar);
                Equal(0, bus.ReadDoubleWord(cfsr), $"EWDG {operation} leaves CFSR clear (BFAR 0x{faultAddress:x})");
                Equal(initialBfar, faultAddress, $"EWDG {operation} leaves BFAR unchanged");
                Equal(compareBase + 8, bus.ReadDoubleWord(result), $"EWDG {operation} advances the base by two words");

                bus.WriteDoubleWord(EwdgBase + Control, 9);
                RunFor(timeout - 1);
                Expect(watchdog.OutputB.IsSet && !watchdog.IRQ.IsSet, $"EWDG {operation} is one nanosecond before the upper compare");
                RunFor(1);
                Expect(!watchdog.OutputB.IsSet && watchdog.IRQ.IsSet, $"EWDG {operation} reaches the programmed upper compare");
            }
        }

        private sealed class WatchdogFixture
        {
            public WatchdogFixture(IMachine machine)
            {
                bus = machine.SystemBus;
                ewdg = (YuntuExternalWatchdog)machine["sysbus.ewdg0"];
                ((YuntuSystemClock)machine["sysbus.scu"]).SetSxoscBypassClockFrequency(32_768);
                wdg = (YuntuWatchdog)machine["sysbus.wdg0"];
                nvic = (YuntuNVIC)machine["sysbus.nvic"];
                gpioA = (YuntuGPIO)machine["sysbus.gpioa"];
                gpioC = (YuntuGPIO)machine["sysbus.gpioc"];
                gpioE = (YuntuGPIO)machine["sysbus.gpioe"];
            }

            public void CheckDisableAtTimeout(IMachine machine)
            {
                const uint enable = 1, interruptEnable = 8;
                const ulong timeout = 10_000;
                // Register the write first so it runs before the queued timeout at the same tick.
                var disable = new LimitTimer(machine.ClockSource, 12_000_000, ewdg, "EWDG disable",
                    limit: 120, workMode: WorkMode.OneShot, eventEnabled: true);
                using var watchdog = new YuntuExternalWatchdog(machine, (YuntuIPC)machine["sysbus.ipc"], 107,
                    gpioA, (YuntuPinControl)machine["sysbus.pctrla"], gpioC, (YuntuPinControl)machine["sysbus.pctrlc"],
                    gpioE, (YuntuPinControl)machine["sysbus.pctrle"]);
                disable.LimitReached += () => watchdog.WriteDoubleWord(Control, interruptEnable);
                watchdog.WriteDoubleWord(ClockControl, 11); // SIRC / 12 gives one count per microsecond.
                watchdog.WriteDoubleWord(CompareHigh, 9);
                watchdog.WriteDoubleWord(Control, enable | interruptEnable);
                disable.Enabled = true;
                RunFor(timeout - 1);
                Equal(enable | interruptEnable, watchdog.ReadDoubleWord(Control), "EWDG remains enabled before timeout");
                Expect(watchdog.OutputB.IsSet && !watchdog.IRQ.IsSet, "EWDG has not faulted before timeout");
                RunFor(1);
                Equal(interruptEnable, watchdog.ReadDoubleWord(Control), "the timed write clears only CTRL.EN");
                Expect(watchdog.OutputB.IsSet && !watchdog.IRQ.IsSet,
                    "the queued timeout cannot fault the disabled EWDG or raise its IRQ");
            }

            public void CheckSharedInterruptAndLockedRegisters()
            {
                bus.WriteDoubleWord(0x4007d1ac, 1);
                bus.WriteDoubleWord(0x40012008, 0x400);
                bus.WriteDoubleWord(0x40012010, 0x500);
                bus.WriteDoubleWord(0x40016010, 0x700);
                Configure();
                CheckOutputPins(0x14, 0x10);
                Equal(0, Read(Service), "SERVICE reads as zero");
                Equal(0, Read(CompareLow), "COMP_LOW reads as zero");
                Equal(0, Read(CompareHigh), "COMP_HIGH reads as zero");
                ExpectLocked(CompareLow, 100);
                ExpectLocked(CompareHigh, 2);
                ExpectLocked(ClockControl, 4);
                ExpectLocked(Control, 0xf);
                Equal(119, Read(ClockControl), "locked CLK_CTRL retains its value");
                Equal(9, Read(Control), "locked CTRL retains its value");

                RunFor(200_000);
                Write(Service, 0xa8);
                RunFor(625);
                Write(Service, 0x6c);
                RunFor(499_400);
                Expect(ewdg.OutputB.IsSet && !ewdg.IRQ.IsSet, "second key at 15 bus cycles refreshes the watchdog");
                RunFor(1200);
                Expect(!ewdg.OutputB.IsSet && ewdg.IRQ.IsSet, "timeout drives fault output and IRQ");
                CheckOutputPins(0, 0);
                Equal(SharedIrqBit, bus.ReadDoubleWord(0xe000e200) & SharedIrqBit, "EWDG pends NVIC IRQ 22");

                bus.WriteDoubleWord(0xe000e100, SharedIrqBit);
                bus.WriteDoubleWord(WdgBase, 0xb631);
                bus.WriteDoubleWord(WdgBase, 0xc278);
                bus.WriteDoubleWord(WdgBase + 0x0c, 120);
                bus.WriteDoubleWord(WdgBase + 4, 0x11);
                RunFor(11_000);
                Expect(wdg.IRQ.IsSet, "internal watchdog asserts its IRQ");
                Expect(nvic.AcknowledgeIRQ() == SharedException, "both watchdogs assert the shared exception");
                Write(Control, 1);
                Expect(!ewdg.IRQ.IsSet, "disabling EWDG interrupt clears its IRQ");
                CheckOutputPins(0, 0);
                Write(Control, 9);
                Expect(!ewdg.OutputB.IsSet && ewdg.IRQ.IsSet, "enabling INTEN while EWDG_OUT_b is asserted restores the IRQ");
                CheckOutputPins(0, 0);
                Write(Control, 1);
                nvic.CompleteIRQ(SharedException);
                Expect(nvic.AcknowledgeIRQ() == SharedException, "internal watchdog keeps the shared IRQ asserted");
                bus.WriteDoubleWord(WdgBase + 0x18, 1);
                bus.WriteDoubleWord(WdgBase + 4, 0);
                nvic.CompleteIRQ(SharedException);
                Expect(nvic.AcknowledgeIRQ() == null, "the shared exception clears after both watchdogs are acknowledged");
            }

            public void CheckServiceWindows()
            {
                Configure();
                RunFor(200_000);
                Write(Service, 0xa8);
                RunFor(667);
                Write(Service, 0x6c);
                RunFor(299_400);
                Expect(!ewdg.OutputB.IsSet, "second key at 16 bus cycles leaves the original timeout in place");

                Configure();
                RunFor(200_000);
                Write(Service, 0x6c);
                Write(Service, 0xa8);
                Write(Service, 0);
                Write(Service, 0x6c);
                Expect(ewdg.OutputB.IsSet, "bad service sequence does not immediately fault");
                RunFor(301_000);
                Expect(!ewdg.OutputB.IsSet, "bad service sequence does not refresh the counter");

                Configure();
                RunFor(90_500);
                Refresh();
                Expect(!ewdg.OutputB.IsSet, "refresh before the service window immediately faults");
                Configure();
                RunFor(100_500);
                Refresh();
                Expect(ewdg.OutputB.IsSet, "refresh near the start of the service window succeeds");
                RunFor(490_500);
                Refresh();
                Expect(ewdg.OutputB.IsSet, "refresh near the end of the service window succeeds");
                RunFor(20_000);
                Expect(ewdg.OutputB.IsSet, "second refresh extends the timeout");
            }

            public void CheckClockAndPins()
            {
                bus.WriteDoubleWord(0x4007c01c, 0);
                Configure(low: 0, high: 8, clock: 0x10003);
                RunFor(2_000_000);
                Expect(ewdg.OutputB.IsSet, "counter waits for its selected clock");
                bus.WriteDoubleWord(0x4007c01c, 9);
                RunFor(1_098_000);
                Expect(ewdg.OutputB.IsSet, "counter remains within its window before the clock boundary");
                RunFor(2000);
                Expect(!ewdg.OutputB.IsSet, "selected clock advances the counter to timeout");
                Configure(low: 0, high: 255, clock: 0x10003);
                RunFor(40_000_000);
                Expect(ewdg.OutputB.IsSet, "long window remains active at 40 ms");

                bus.WriteDoubleWord(0x40016014, 0x700);
                gpioE.OnGPIO(5, true);
                Configure(low: 0, high: 255, control: 0xd);
                CheckOutputPins(0x14, 0x10);
                gpioE.OnGPIO(5, false);
                gpioE.OnGPIO(5, true);
                Expect(!ewdg.OutputB.IsSet && ewdg.IRQ.IsSet, "E5 transition drives EWDG output and IRQ");
                CheckOutputPins(0, 0);

                bus.WriteDoubleWord(0x40016014, 0);
                bus.WriteDoubleWord(0x40014010, 0x500);
                Configure(low: 0, high: 255, control: 0xf);
                Expect(ewdg.OutputB.IsSet, "C4 fault input starts inactive");
                gpioC.OnGPIO(4, true);
                Expect(!ewdg.OutputB.IsSet, "C4 transition drives the fault output");

                Configure(low: 0, high: 255, control: 1);
                Write(Control, 0);
                ExpectLocked(Control, 1);
                Equal(0, Read(Control), "disabling EWDG locks out later re-enable");
                ewdg.Reset();
                Equal(0, Read(Control), "reset clears CTRL");
                Equal(0, Read(ClockControl), "reset clears CLK_CTRL");
                Expect(ewdg.OutputB.IsSet && !ewdg.IRQ.IsSet, "reset restores output and IRQ levels");
            }

            public void CheckInputPulls()
            {
                const ulong inputPadA = 0x4001200c, inputPadE = 0x40016014, ewdgClock = 0x4007d1ac;
                const uint inputMuxA = 4u << 8, inputMuxE = 7u << 8, pullUp = 3, pullDown = 2;
                const uint activeLowInputAndIRQ = 0xd;
                bus.WriteDoubleWord(ewdgClock, 1);

                bus.WriteDoubleWord(inputPadA, inputMuxA | pullUp);
                Configure(low: 0, high: 255, control: activeLowInputAndIRQ);
                Expect(ewdg.OutputB.IsSet && !ewdg.IRQ.IsSet, "the undriven PA3 pull-up holds EWDG_IN inactive");
                gpioA.OnGPIO(3, false);
                Expect(!ewdg.OutputB.IsSet && ewdg.IRQ.IsSet, "the first external low overrides the pull-up and faults");

                bus.WriteDoubleWord(inputPadA, 0);
                bus.WriteDoubleWord(inputPadE, inputMuxE | pullUp);
                Configure(low: 0, high: 255, control: activeLowInputAndIRQ);
                Expect(ewdg.OutputB.IsSet && !ewdg.IRQ.IsSet, "the selected PE5 pull-up holds EWDG_IN inactive");
                bus.WriteDoubleWord(inputPadE, inputMuxE | pullDown);
                Expect(!ewdg.OutputB.IsSet && ewdg.IRQ.IsSet, "changing only the pull polarity asserts EWDG_IN");
            }

            public void CheckSoftwareReset()
            {
                const uint aircr = 0xe000ed0c, requestSoftwareReset = 0x05fa0004;
                const uint resetStatus = 0x4007f000, softwareReset = 1u << 8;
                const uint ewdgClock = 0x4007d1ac;
                const uint enabledWithInterrupt = 9;

                bus.WriteDoubleWord(ewdgClock, 1);
                Write(CompareLow, 8);
                Write(CompareHigh, 9);
                Write(ClockControl, 119); // SIRC / 120 gives a 10 us counter cycle.
                Write(Control, enabledWithInterrupt);
                RunFor(101_000);
                Expect(!ewdg.OutputB.IsSet && ewdg.IRQ.IsSet, "EWDG fault and IRQ are asserted before software reset");
                ExpectLocked(CompareLow, 0);
                ExpectLocked(CompareHigh, 29);
                ExpectLocked(ClockControl, 11);
                ExpectLocked(Control, 0xf);

                bus.WriteDoubleWord(resetStatus, bus.ReadDoubleWord(resetStatus));
                bus.WriteDoubleWord(aircr, requestSoftwareReset);
                RunFor(5_000);
                Equal(softwareReset, bus.ReadDoubleWord(resetStatus), "SYSRESETREQ reaches the RCU");
                bus.WriteDoubleWord(ewdgClock, 1);
                Equal(0, Read(Control), "software reset restores EWDG CTRL");
                Equal(0, Read(ClockControl), "software reset restores EWDG CLK_CTRL");
                Expect(ewdg.OutputB.IsSet && !ewdg.IRQ.IsSet, "software reset clears the EWDG fault and IRQ");

                ewdg.WriteDoubleWord(CompareLow, 0);
                ewdg.WriteDoubleWord(CompareHigh, 29);
                ewdg.WriteDoubleWord(ClockControl, 11); // SIRC / 12 gives a 1 us counter cycle.
                ewdg.WriteDoubleWord(Control, enabledWithInterrupt);
                Equal(11, Read(ClockControl), "EWDG accepts a new clock configuration after software reset");
                RunFor(25_000);
                Expect(ewdg.OutputB.IsSet && !ewdg.IRQ.IsSet, "the reprogrammed EWDG remains active before its new timeout");
                RunFor(10_000);
                Expect(!ewdg.OutputB.IsSet && ewdg.IRQ.IsSet, "the new clock and compare value produce a fresh timeout");
            }

            public void CheckServiceBusDivision()
            {
                const ulong systemClock = 0x4007c000, clockDividers = 0x4007c004, ewdgClock = 0x4007d1ac;
                bus.WriteDoubleWord(systemClock, 3); // SIRC, 12 MHz.
                void StartService()
                {
                    bus.WriteDoubleWord(clockDividers, 0x00060402); // CORE /7, FAST /5, SLOW /3.
                    Configure(low: 0, high: 239, clock: 11); // Counter period of 1 us and timeout of 240 us.
                    RunFor(20_000);
                    Write(Service, 0xa8);
                }

                StartService();
                RunFor(140_000); // Exactly 16 slow-bus cycles, past the service window.
                Write(Service, 0x6c);
                RunFor(79_999);
                Expect(ewdg.OutputB.IsSet && !ewdg.IRQ.IsSet, "An expired service key has not yet reached the watchdog timeout");
                RunFor(1);
                Expect(!ewdg.OutputB.IsSet && ewdg.IRQ.IsSet, "A key at the sixteenth slow-bus cycle leaves the original timeout in place");

                StartService();
                RunFor(139_999);
                Write(Service, 0x6c);
                RunFor(80_001); // The original oscillator deadline.
                Expect(ewdg.OutputB.IsSet && !ewdg.IRQ.IsSet, "A key before the sixteenth bus cycle postpones the original timeout");
                RunFor(159_916);
                Expect(ewdg.OutputB.IsSet && !ewdg.IRQ.IsSet, "The counter is still active before the new oscillator deadline");
                RunFor(1); // 239918 ns after service, with the running SIRC phase retained.
                Expect(!ewdg.OutputB.IsSet && ewdg.IRQ.IsSet, "The accepted key starts a new interval on the running oscillator");

                StartService();
                RunFor(20_000); // Two complete slow-bus cycles and part of the next one.
                bus.WriteDoubleWord(clockDividers, 0x00060200); // CORE /7, FAST /3, SLOW /1.
                RunFor(24_500); // The remaining 14 cycles at 1750 ns per cycle.
                Write(Service, 0x6c);
                RunFor(175_500);
                Expect(!ewdg.OutputB.IsSet && ewdg.IRQ.IsSet, "Changing the divider keeps the two previous bus cycles in the service window");

                StartService();
                bus.WriteDoubleWord(ewdgClock, 0);
                RunFor(1000);
                bus.WriteDoubleWord(ewdgClock, 1);
                Write(Service, 0x6c);
                RunFor(219_000);
                Expect(!ewdg.OutputB.IsSet && ewdg.IRQ.IsSet, "Closing the bus gate discards the first key without pausing the oscillator");
            }

            public void CheckServiceBusSourceChange()
            {
                const ulong systemClock = 0x4007c000, clockDividers = 0x4007c004, fircControl = 0x4007c010;
                const ulong ewdgClock = 0x4007d1ac;
                const uint sirc = 3, firc = 0, coreDivideByTwelve = 11u << 16;
                const ulong firstKeyTime = 100_000, switchDelay = 2_900, watchdogTimeout = 500_000;
                const ulong retimedDeadline = 1_638;

                bus.WriteDoubleWord(fircControl, 1);
                RunFor(3_000);
                bus.WriteDoubleWord(clockDividers, coreDivideByTwelve);
                bus.WriteDoubleWord(ewdgClock, 1);
                CheckSecondKey(retimedDeadline - 1, accepted: true);
                CheckSecondKey(retimedDeadline, accepted: false);

                void CheckSecondKey(ulong delay, bool accepted)
                {
                    bus.WriteDoubleWord(systemClock, sirc);
                    Configure(); // The EWDG counter uses SIRC / 120 independently of SLOW_BUS.
                    RunFor(firstKeyTime);
                    Write(Service, 0xa8);
                    RunFor(switchDelay);
                    bus.WriteDoubleWord(systemClock, firc);
                    // The original 192 source cycles have 157.2 left, or 1,637.5 ns at 96 MHz.
                    RunFor(delay);
                    Write(Service, 0x6c);
                    RunFor(watchdogTimeout - firstKeyTime - switchDelay - delay - 1);
                    Expect(ewdg.OutputB.IsSet && !ewdg.IRQ.IsSet, "the watchdog has one nanosecond before its original timeout");
                    RunFor(1);
                    Expect(ewdg.OutputB.IsSet == accepted && ewdg.IRQ.IsSet != accepted,
                        accepted ? "the key just before the retimed bus deadline refreshes the watchdog"
                            : "the key at the retimed bus deadline leaves the original timeout in effect");
                }
            }

            private uint Read(uint offset) => bus.ReadDoubleWord(EwdgBase + offset);
            private void Write(uint offset, uint value) => bus.WriteDoubleWord(EwdgBase + offset, value);

            private void Configure(uint low = 10, uint high = 49, uint clock = 119, uint control = 9)
            {
                ewdg.Reset();
                Write(CompareLow, low);
                Write(CompareHigh, high);
                Write(ClockControl, clock);
                Write(Control, control);
            }

            private void Refresh()
            {
                Write(Service, 0xa8);
                Write(Service, 0x6c);
            }

            private void CheckOutputPins(uint expectedA, uint expectedE)
            {
                Equal(expectedA, gpioA.ReadDoubleWord(0x10) & 0x14, "watchdog output routed to GPIOA pins 2 and 4");
                Equal(expectedE, gpioE.ReadDoubleWord(0x10) & 0x10, "watchdog output routed to GPIOE pin 4");
            }

            private void ExpectLocked(uint offset, uint value)
            {
                try
                {
                    ewdg.WriteDoubleWord(offset, value);
                }
                catch(BusAccessException)
                {
                    return;
                }
                throw new RecoverableException($"EWDG offset 0x{offset:x} accepted a locked write of 0x{value:x}");
            }

            private readonly IBusController bus;
            private readonly YuntuExternalWatchdog ewdg;
            private readonly YuntuWatchdog wdg;
            private readonly YuntuNVIC nvic;
            private readonly YuntuGPIO gpioA, gpioC, gpioE;

            private const uint WdgBase = 0x4006a000;
            private const int SharedException = 38;
            private const uint SharedIrqBit = 1 << (SharedException - 16);
        }

        private static void RunFor(ulong nanoseconds)
            => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(nanoseconds));

        private static void Equal(uint expected, uint actual, string description)
            => Expect(expected == actual, $"{description}, expected 0x{expected:x}, got 0x{actual:x}");

        private static void Expect(bool condition, string description)
        {
            if(!condition)
            {
                throw new RecoverableException(description);
            }
        }

        private const uint EwdgBase = 0x4006b000;
        private const uint Service = 0, CompareLow = 4, CompareHigh = 8, Control = 0x0c, ClockControl = 0x10;
    }
}
