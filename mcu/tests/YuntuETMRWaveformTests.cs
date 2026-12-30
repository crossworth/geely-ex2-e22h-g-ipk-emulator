using System;
using System.IO;
using System.Net.Sockets;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Analog;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuETMRWaveformTests
    {
        public static void CheckYuntuETMRBacklightReload(this IMachine machine, string backlight)
            => Check(machine, fixture => fixture.CheckBacklightReload(backlight), "eTMR synchronization checks passed");

        public static void CheckYuntuETMRLateBacklightAttachment(this IMachine machine, string backlight)
            => Check(machine, fixture => fixture.CheckLateBacklightAttachment(backlight), "Late LCD attachment and GPIO mux checks passed");

        public static void CheckYuntuETMRHeldDuty(this IMachine machine)
            => Check(machine, fixture => fixture.CheckHeldDuty(), "eTMR1 CHINIT duty follows PA12 until the first compare");

        public static void CheckYuntuSoCPowerPin(this IMachine machine, string socketPath)
            => Check(machine, fixture => fixture.CheckSoCPowerPin(socketPath), "PA11 GPIO power transitions send one datagram each");

        public static void CheckYuntuETMROutputPadMux(this IMachine machine)
            => Check(machine, fixture => fixture.CheckOutputPadMux(), "eTMR PWM, compare and high impedance reach the pad mux");

        public static void CheckYuntuETMRGuestPWMCompare(this IMachine machine)
            => Check(machine, fixture => fixture.CheckGuestPWMCompare(),
                "eTMR1 immediate PWM compare writes preserve PA12 edge timing");

        public static void CheckYuntuETMRIdleOverflow(this IMachine machine)
            => Check(machine, fixture => fixture.CheckIdleOverflow(), "eTMR idle overflow timing checks passed");

        public static void CheckYuntuETMRExternalClock(this IMachine machine)
            => Check(machine, fixture => fixture.CheckExternalClock(), "eTMR external clock checks passed");

        public static void CheckYuntuETMRChannelCompare(this IMachine machine)
            => Check(machine, fixture => fixture.CheckChannelCompare(), "eTMR comparison checks passed");

        public static void CheckYuntuETMRCapture(this IMachine machine)
            => Check(machine, fixture => fixture.CheckCapture(), "eTMR capture checks passed");

        public static void CheckYuntuETMRCaptureFilterRearm(this IMachine machine)
            => Check(machine, fixture => fixture.CheckCaptureFilterRearm(),
                "eTMR capture filter completes its new qualification after a stale expiry");

        public static void CheckYuntuETMRFaultRecovery(this IMachine machine, string backlight)
            => Check(machine, fixture => fixture.CheckFaultRecovery(backlight), "eTMR fault checks passed");

        public static void CheckYuntuETMRQuadrature(this IMachine machine)
            => Check(machine, fixture => fixture.CheckQuadrature(), "eTMR quadrature checks passed");

        public static void CheckYuntuETMRPairedPWM(this IMachine machine, string backlight)
            => Check(machine, fixture => fixture.CheckPairedPWM(backlight), "eTMR paired PWM checks passed");

        public static void CheckYuntuETMRPairedPWMClockPhase(this IMachine machine, string backlight)
            => Check(machine, fixture => fixture.CheckPairedPWMClockPhase(backlight),
                "eTMR paired PWM retains its fractional dead-time clock phase");

        public static void CheckYuntuETMRPWMPeriodPhase(this IMachine machine)
            => Check(machine, fixture => fixture.CheckPWMPeriodPhase(), "eTMR preserves fractional cycles between PWM edges and wrap");

        public static void CheckYuntuETMRTriggerPulseTiming(this IMachine machine)
            => Check(machine, fixture =>
            {
                fixture.CheckSimultaneousExpiry();
                fixture.CheckTriggerPulseTiming();
                fixture.CheckFractionalPLLTriggerPulse();
            }, "eTMR trigger pulses follow fast-bus cycles through the TMU");

        public static void CheckYuntuETMRTriggerRoutes(this IMachine machine)
            => Check(machine, fixture => fixture.CheckTriggerRoutes(), "eTMR trigger checks passed");

        public static void CheckYuntuETMRFilterClockPhase(this IMachine machine)
            => Check(machine, fixture => fixture.CheckFilterClockPhase(),
                "eTMR input qualification and fault stretch retain their fractional clock phase");

        public static void CheckYuntuETMRDithering(this IMachine machine, string backlight)
            => Check(machine, fixture => fixture.CheckDithering(backlight), "eTMR dithering checks passed");

        private static void Check(IMachine machine, Action<WaveformFixture> action, string marker)
        {
            Environment.ExitCode = 1;
            action(new WaveformFixture(machine));
            Console.WriteLine(marker);
            Environment.ExitCode = 0;
        }

        private sealed class WaveformFixture
        {
            public WaveformFixture(IMachine machine)
            {
                this.machine = machine;
                bus = machine.SystemBus;
                timer = (YuntuEnhancedTimer)machine["sysbus.etmr1"];
                portA = Port('a');
            }

            public void CheckBacklightReload(string backlight)
            {
                const ulong ioStatus = Status + 4, sync = Status + 0x14, channelMask = Status + 0x28;
                const ulong tmuClock = 0x4007d120, tmu44Select = 0x4004802c, cimSoftwareTrigger = 0x4007b014;
                const ulong compare = Channel6 + 8;
                const uint loadPending = 1, midpointFlag = 1u << 12, eventFlags = midpointFlag | OverflowIRQ;

                ((YuntuBoardInputs)machine["sysbus.boardInputs"]).ConnectBacklight(backlight);
                Write(PinMuxA12, 0x200);
                Write(tmuClock, 1);
                Write(TimerClock, 1);
                Write(tmu44Select, 63);
                Write(Modulus, 39);
                Write(Midpoint, 10);
                Write(Channel6, 0x10000001);
                Write(compare, 20);
                Write(Control, 0x2f01);
                CheckBacklightDuty(128, "initial PA12 duty");

                Write(sync, 0xe1);
                Write(compare, 10);
                Write(cimSoftwareTrigger, 1);
                RunFor(3_000);
                Equal(20, Read(compare), "disabled hardware trigger leaves the compare pending");
                Equal(128, timer.GetDuty(6), "disabled hardware trigger keeps the previous duty");
                Equal(loadPending, Read(sync) & loadPending, "disabled hardware trigger keeps LDOK set");
                Write(sync, 0x300e0);
                Equal(20, Read(compare), "software trigger is excluded by the selected source");
                Equal(0x200e1, Read(sync), "LDOK survives the excluded trigger");

                Write(cimSoftwareTrigger, 1);
                Equal(10, Read(compare), "TMU44 rising edge commits the compare");
                Equal(0x200e0, Read(sync), "TMU44 rising edge consumes LDOK");
                Equal(midpointFlag, Read(Status) & midpointFlag, "TMU44 trigger leaves the midpoint flag set");
                Equal(0, Read(Counter), "TMU44 rising edge resets CNT");
                CheckBacklightDuty(64, "PA12 duty after the TMU44 trigger");

                RunFor(1_000);
                Write(sync, 0xd040);
                Write(channelMask, Even);
                Write(sync, 0xd041);
                RunFor(42_000);
                Equal(0, Read(channelMask), "MOD consumes the shared LDOK while the mask stays pending");
                Equal(64, timer.GetDuty(6), "pending mask keeps the previous duty");
                Equal(0xd040, Read(sync), "MOD clears shared LDOK");
                Equal(eventFlags, Read(Status) & eventFlags, "both MID and MOD events occurred");

                Write(sync, 0x1d040);
                Equal(0, Read(channelMask), "software trigger after MOD finds no pending LDOK");
                Equal(64, timer.GetDuty(6), "a separate software trigger keeps the previous duty");
                Write(sync, 0x1d041);
                Equal(Even, Read(channelMask), "a single write with LDOK and software trigger commits the mask");
                CheckBacklightDuty(0, "PA12 duty with the mask committed");
                Write(channelMask, 0x10000040);
                Write(sync, 0x1d041);
                Equal(Even, Read(ioStatus) & Even, "forced-high channel is visible in I/O status");
                CheckBacklightDuty(255, "PA12 duty with the forced-high channel");

                Write(Status, eventFlags);
                Write(Counter, 0);
                Write(sync, 0x0c80);
                Write(channelMask, 0);
                Write(compare, 16);
                Write(sync, 0x0c81);
                RunFor(9_000);
                Equal(9, Read(Counter), "counter before MID");
                Equal(10, Read(compare), "compare remains pending before MID");
                Equal(0x10000040, Read(channelMask), "mask remains pending before MID");
                Equal(0, Read(Status) & eventFlags, "event flags stay clear before MID");
                RunFor(1_000);
                Equal(10, Read(Counter), "MID commits the buffered values without resetting CNT");
                Equal(16, Read(compare), "MID commits the compare");
                Equal(0, Read(channelMask), "MID commits the mask");
                Equal(midpointFlag, Read(Status) & eventFlags, "MID sets only the midpoint flag");
                CheckBacklightDuty(102, "PA12 duty after the MID reload");
                RunFor(30_000);
                Equal(0, Read(Counter), "MOD wraps CNT at the original deadline");
                Equal(eventFlags, Read(Status) & eventFlags, "MOD sets overflow at the original deadline");

                Write(sync, 0x0a00);
                RunFor(4_000);
                Equal(4, Read(Counter), "counter advances with LDOK clear");
                Write(sync, 0x10a00);
                Equal(4, Read(Counter), "TRIGS1 excludes the software trigger");
                Write(sync, 0x20a00);
                Write(cimSoftwareTrigger, 1);
                Equal(0, Read(Counter), "TRIGS1 hardware input resets CNT");
                Equal(0x20a00, Read(sync), "TRIGS1 hardware input preserves the sync configuration");

                void CheckBacklightDuty(uint expected, string description)
                {
                    Equal(expected, timer.GetDuty(6), description);
                    CheckBrightness(expected, backlight, description);
                }
            }

            public void CheckGuestPWMCompare()
            {
                const uint vectors = 0x20000000, entry = 0x20001000, stack = 0x20003000;
                const ulong first = Channel6 + 4, last = Channel6 + 8;
                const uint pin = 1u << 12, cpuMips = 10, instructionsBeforeWrite = 41;
                const ulong storeDelay = 1000 * instructionsBeforeWrite / cpuMips;
                var cpu = (YuntuCortexM)machine["sysbus.cpu"];

                RunTrial(first, 7, storeDelay);
                RunTrial(last, 0, storeDelay);
                RunTrial(last, 7, 7_000);

                void RunTrial(ulong compare, uint newCompare, ulong expectedEdge)
                {
                    cpu.Reset();
                    cpu.IsHalted = true;
                    cpu.Clocked = true;
                    Write(TimerClock, 3);
                    Write(TimerClock, 1);
                    Write(PinMuxA12, 0x200);
                    Write(Modulus, 39);
                    Write(Channel6, 1);
                    Write(last, 20);
                    Write(Control, 0x2f01);
                    Expect(portA.IsDrivingHigh(12), "eTMR1 channel 6 starts its PWM period high");

                    Write(vectors, stack);
                    Write(vectors + 4, entry | 1);
                    cpu.VectorTableOffset = vectors;
                    cpu.PerformanceInMips = cpuMips;
                    cpu.AssembleBlock(entry, $@"
movw r0, #{compare & 0xffff}
movt r0, #{compare >> 16}
movs r1, #{newCompare}
.rept {instructionsBeforeWrite - 3}
nop
.endr
str r1, [r0]
.rept 210
nop
.endr
wfi
b .");

                    ulong? entryTime = null, fallingEdge = null;
                    void RecordEntry(ICpuSupportingGdb _, ulong address)
                    {
                        cpu.SyncTime();
                        entryTime ??= machine.ClockSource.CurrentValue.Ticks;
                    }
                    void RecordOutput(uint outputs)
                    {
                        if((outputs & pin) == 0)
                        {
                            fallingEdge ??= machine.ClockSource.CurrentValue.Ticks;
                        }
                    }

                    cpu.AddHook(entry, RecordEntry);
                    portA.OutputsChanged += RecordOutput;
                    try
                    {
                        cpu.IsHalted = false;
                        cpu.TimeHandle.Enabled = true;
                        RunFor(25_000);
                    }
                    finally
                    {
                        cpu.IsHalted = true;
                        portA.OutputsChanged -= RecordOutput;
                        cpu.RemoveHook(entry, RecordEntry);
                    }

                    var edgeDelay = fallingEdge - entryTime;
                    Expect(edgeDelay == expectedEdge,
                        $"Writing CH6_VAL{(compare == first ? 0 : 1)}={newCompare} drops PA12 after {expectedEdge} ns, got {edgeDelay} ns");
                    Equal(newCompare, Read(compare), "the guest compare write becomes active");
                }
            }

            public void CheckLateBacklightAttachment(string backlight)
            {
                const ulong gpioA = 0x40011000, setOutput = gpioA + 4, outputEnable = gpioA + 0x14;
                const uint pa12 = 1u << 12;

                Write(PinMuxA12, 0x200);
                Write(TimerClock, 1);
                Write(Modulus, 39);
                Write(Channel6, 1);
                Write(Channel6 + 8, 20);
                Write(Control, 0x2f01);
                RunFor(5_000);

                ((YuntuBoardInputs)machine["sysbus.boardInputs"]).ConnectBacklight(backlight);
                CheckBrightness(128, backlight, "late attachment publishes the running PWM duty");
                const int debugHalt = 3, globalBase = 4;
                timer.OnGPIO(debugHalt, true);
                RunFor(21_000);
                Expect(portA.IsDrivingHigh(12), "PA12 holds its high level while halted");
                CheckBrightness(255, backlight, "a frozen high PWM output lights the LCD continuously");
                timer.OnGPIO(debugHalt, false);
                CheckBrightness(128, backlight, "resuming the counter restores the PWM duty");
                RunFor(15_000);
                Write(Control, 0x2f03); // GLOBEN waits for the global time base.
                Expect(!portA.IsDrivingHigh(12), "the global gate stops the PWM in its low phase");
                CheckBrightness(0, backlight, "a frozen low PWM output extinguishes the LCD");
                timer.OnGPIO(debugHalt, true);
                timer.OnGPIO(globalBase, true);
                CheckBrightness(0, backlight, "global enable alone cannot restart a halted counter");
                Write(Counter, 0);
                CheckBrightness(255, backlight, "loading INIT while halted restores the high pad level");
                timer.OnGPIO(debugHalt, false);
                CheckBrightness(128, backlight, "both gates released restore the PWM duty");
                Write(Channel6 + 8, 0);
                CheckBrightness(0, backlight, "backlight follows the updated compare");
                Write(PinMuxA12, 0x100);
                Write(outputEnable, pa12);
                Write(setOutput, pa12);
                CheckBrightness(255, backlight, "backlight follows the GPIO output after the mux switches");
                Write(PinMuxA12, 0x200);
                CheckBrightness(0, backlight, "backlight follows the timer after the mux switches back");
            }

            public void CheckHeldDuty()
            {
                const ulong channelInitial = Status + 0x20;
                const uint pwm = 1, initializeOutput = 1u << 4;
                Write(PinMuxA12, 0x200);
                Write(TimerClock, 1);
                Write(Modulus, 7);
                SetEdges(8); // Neither edge is reachable before the counter wraps.
                Write(Channel6, pwm);
                Write(Control, 0x2f01); // One count per microsecond.
                Write(channelInitial, Even);
                byte published = 0;
                timer.DutyChanged += Observe;
                try
                {
                    Write(Channel6, pwm | initializeOutput);
                    RunFor(16_000);
                    CheckLevel(true, "CHINIT survives two wraps without a match");
                    SetEdges(3);
                    RunFor(2_999);
                    CheckLevel(true, "CHINIT still holds one ns before the first match");
                    RunFor(1);
                    CheckLevel(false, "coincident edges restore zero duty");

                    SetEdges(0);
                    Write(Channel6, pwm | initializeOutput);
                    RunFor(4_999);
                    CheckLevel(true, "CHINIT holds until the match at INIT");
                    RunFor(1);
                    CheckLevel(false, "the wrap match restores zero duty");
                }
                finally
                {
                    timer.DutyChanged -= Observe;
                }

                void SetEdges(uint value)
                {
                    Write(Channel6 + 4, value);
                    Write(Channel6 + 8, value);
                }

                void Observe(int channel, byte duty)
                {
                    if(channel == 6) published = duty;
                }

                void CheckLevel(bool high, string stage)
                {
                    var expected = high ? 255u : 0u;
                    Expect(high ? portA.IsDrivingHigh(12) : portA.IsDrivingLow(12), $"{stage} on PA12");
                    Equal(expected, timer.GetDuty(6), $"{stage} in GetDuty");
                    Equal(expected, published, $"{stage} in DutyChanged");
                }
            }

            public void CheckOutputPadMux()
            {
                const ulong pinMuxC0 = 0x40014000, gpioABase = 0x40011000, pa12InterruptControl = gpioABase + 0xb0;
                const long gpioInput = 0x10, gpioInterruptFlags = 0x1c;
                const ulong channelMask = Status + 0x28, channelFaultValue = Status + 0x2c;
                const ulong timer0Base = 0x40049000, timer0Clock = TimerClock - 4;
                const ulong timer0Channel0 = timer0Base + 0x80;
                const uint pa12 = 1u << 12;
                var portC = Port('c');

                Write(PinMuxA12, 0x200);
                Write(pinMuxC0, 0x600);
                Write(TimerClock, 1);
                Write(Modulus, 39);
                Write(Channel6, 1);
                Write(Channel6 + 8, 20);
                Write(Control, 0x2f01);
                Expect(portA.IsDrivingHigh(12) && portC.IsDrivingHigh(0), "eTMR1 PWM starts high on PA12 and PC0");
                Equal(128, timer.GetDuty(6), "eTMR1 channel 6 starts at 50% duty");

                Write(pa12InterruptControl, 10);
                RunFor(19_900);
                Expect(portA.IsDrivingHigh(12) && portC.IsDrivingHigh(0) && !portA.IRQ.IsSet,
                    "both pads stay high before the PWM compare");
                RunFor(200);
                Expect(!portA.IsDrivingHigh(12) && !portC.IsDrivingHigh(0), "both pads go low at the PWM compare");
                Expect(portA.IRQ.IsSet, "PA12 falling edge raises the GPIO IRQ");
                Equal(pa12, portA.ReadDoubleWord(gpioInterruptFlags) & pa12, "PA12 falling edge sets its GPIO flag");
                Write(gpioABase + (ulong)gpioInterruptFlags, pa12);
                Expect(!portA.IRQ.IsSet, "writing one to the PA12 flag releases the IRQ");

                portA.OnGPIO(12, true);
                Equal(0, portA.ReadDoubleWord(gpioInput) & pa12, "driven PWM low overrides the external level");
                Write(channelMask, 0x20000040);
                CheckPA12HighImpedance("first channel mask encoding leaves PA12 in high impedance");
                Write(channelMask, 0x30000040);
                CheckPA12HighImpedance("second channel mask encoding leaves PA12 in high impedance");
                Write(channelMask, 0);
                Equal(0, portA.ReadDoubleWord(gpioInput) & pa12, "clearing the mask restores PWM low on PA12");

                Write(pinMuxC0, 0x200);
                Write(timer0Clock, 1);
                Write(timer0Base + (Modulus - Status), 9);
                Write(timer0Channel0, 0x1002);
                Write(timer0Channel0 + 4, 2);
                Write(timer0Channel0 + 8, 6);
                Write(timer0Base + (Control - Status), 0x2f01);
                RunFor(2_100);
                Expect(portC.IsDrivingHigh(0), "eTMR0 compare drives PC0 high after remux");
                RunFor(4_000);
                Expect(!portC.IsDrivingHigh(0) && !portA.IsDrivingHigh(12), "eTMR0 compare and eTMR1 PWM are both low");
                RunFor(14_000);
                Expect(portA.IsDrivingHigh(12) && !portC.IsDrivingHigh(0), "eTMR1 PWM wraps independently of the eTMR0 compare");

                Write(PinMuxC8, 0x300);
                Write(channelFaultValue, 0x2000);
                Write(Fault, 0xe0001);
                portC.OnGPIO(8, true);
                CheckPA12HighImpedance("first fault output encoding releases PA12");
                Write(channelFaultValue, 0x3000);
                CheckPA12HighImpedance("second fault output encoding releases PA12");
                portC.OnGPIO(8, false);
                Expect(portA.IsDrivingHigh(12), "clearing the fault restores PWM high on PA12");
                Write(Channel6, 3);
                CheckPA12HighImpedance("input capture mode releases PA12");

                void CheckPA12HighImpedance(string description)
                {
                    Equal(pa12, portA.ReadDoubleWord(gpioInput) & pa12, $"{description} and reads the external high level");
                    Expect(!portA.IsDrivingHigh(12), $"{description} without driving the pad high");
                }
            }

            public void CheckIdleOverflow()
            {
                const ulong sync = Status + 0x14, initial = Status + 0x30, compare = Channel6 + 8;
                Write(PinMuxA12, 0x200);
                Write(TimerClock, 1);
                Write(initial, 4);
                Write(Modulus, 11);
                Write(sync, 4);
                Write(Channel6, 0x10000001);
                Write(Channel6 + 4, 4);
                Write(compare, 4);
                Write(Control, 0x2f01);

                RunFor(1_203_250);
                Equal(7, Read(Counter), "counter phase remains visible across idle wraps");
                Equal(OverflowIRQ, Read(Status) & OverflowIRQ, "idle wraps latch the overflow flag");
                Expect(!timer.IRQ.IsSet, "masked overflow keeps the IRQ low");
                Expect(!portA.IsDrivingHigh(12), "PA12 stays low with coincident PWM compares");
                Write(InterruptEnable, OverflowIRQ);
                Expect(timer.IRQ.IsSet, "unmasking the pending overflow raises the IRQ");

                RunFor(8_000);
                Write(Status, OverflowIRQ);
                Equal(7, Read(Counter), "acknowledging overflow preserves the counter phase");
                Equal(0, Read(Status) & OverflowIRQ, "acknowledging overflow clears the flag");
                Expect(!timer.IRQ.IsSet, "acknowledging overflow releases the IRQ");
                RunFor(4_740);
                Equal(11, Read(Counter), "counter is at MOD ten ns before the next wrap");
                Equal(0, Read(Status) & OverflowIRQ, "overflow stays clear before the next wrap");
                Expect(!timer.IRQ.IsSet, "IRQ stays low before the next wrap");
                RunFor(20);
                Equal(4, Read(Counter), "counter wraps to its programmed initial value");
                Equal(OverflowIRQ, Read(Status) & OverflowIRQ, "overflow returns at the original deadline");
                Expect(timer.IRQ.IsSet, "IRQ returns at the original overflow deadline");

                RunFor(2_990);
                Write(TimerClock, 0);
                RunFor(113_000);
                Equal(7, Read(Counter), "clock gate freezes the current count");
                Expect(timer.IRQ.IsSet && !portA.IsDrivingHigh(12), "clock gate preserves the IRQ and low PWM output");
                Write(TimerClock, 1);
                RunFor(5_000);
                Equal(4, Read(Counter), "clock release keeps the original period phase");
                Expect(timer.IRQ.IsSet, "clock release preserves the pending overflow IRQ");

                Write(sync, 0x44);
                Write(compare, 9);
                Write(sync, 0x45);
                RunFor(6_990);
                Equal(4, Read(compare), "compare remains buffered before MOD reload");
                Expect(!portA.IsDrivingHigh(12), "PA12 stays low before MOD reload");
                RunFor(10);
                Equal(9, Read(compare), "MOD reload commits the new compare");
                Equal(11, Read(Counter), "MOD reload precedes the counter wrap");
                Expect(!portA.IsDrivingHigh(12), "PA12 stays low through the MOD reload");
                RunFor(1_000);
                Equal(9, Read(compare), "new compare remains active after the wrap");
                Equal(4, Read(Counter), "counter reloads one tick after MOD");
                Expect(portA.IsDrivingHigh(12), "PA12 rises when the counter reloads");
                RunFor(5_000);
                Equal(9, Read(Counter), "counter reaches the newly committed compare");
                Expect(!portA.IsDrivingHigh(12), "PA12 falls at the newly committed compare");
            }

            public void CheckExternalClock()
            {
                const ulong timer0Status = 0x40049000, timer0Control = timer0Status + 0x10, timer0Counter = timer0Status + 8;
                const ulong timer0Clock = TimerClock - 4, externalClockSelect = 0x4007b018;
                const ulong pinMuxA5 = 0x40012014, pinMuxE0 = 0x40016000, pinMuxB3 = 0x4001300c;
                const ulong channel0 = Status + 0x80, channel1 = Status + 0xc0, ioStatus = Status + 4;
                const ulong captureValue = channel1 + 0x14, pulseWidth = channel1 + 0x1c;
                const ulong dmaClock = 0x4007d020, dma = 0x40008000, descriptor = dma + 0x400;
                const ulong dmaDestination = 0x20000030;
                var portB = Port('b');
                var portE = Port('e');

                Write(dmaClock, 1);
                Write(timer0Clock, 1);
                Write(TimerClock, 1);
                Write(timer0Control, 0x11);
                Write(Modulus, 3);
                Write(channel0, 0x1002);
                Write(channel0 + 4, 2);
                Write(channel0 + 8, 3);
                Write(channel1, 0x43000003);
                Write(Channel6, 1);
                Write(Channel6 + 8, 2);
                Write(TriggerEnable, 0x610);
                Write(InterruptEnable, 0x2003);
                Write(Control, 0x111);
                Write(pinMuxA5, 0x300);
                Write(pinMuxE0, 0x300);
                Write(PinMuxE5, 0x200);
                Write(pinMuxB3, 0x200);
                bus.WriteByte(dma + 0x40, 21);
                Write(descriptor, (uint)captureValue);
                Write(descriptor + 4, 0x02020000);
                Write(descriptor + 8, 4);
                Write(descriptor + 0x10, (uint)dmaDestination);
                Write(descriptor + 0x14, 0x20004);
                Write(descriptor + 0x1c, 0x28000);
                Write(dma + 0x18, 1);

                portB.OnGPIO(1, true);
                Write(PinMuxB1, 0x400);
                RunFor(5_000);
                Equal(0, Read(timer0Counter), "remuxing an already high input leaves the undivided count at zero");
                Equal(0, Read(Counter), "an idle external clock leaves the divided count at zero");
                Expect(timer.ExtTrigger.IsSet, "external trigger retains its initial output level");
                portB.OnGPIO(1, false);
                Pulse(portB, 1);
                Equal(1, Read(timer0Counter), "first PB1 pulse reaches the undivided counter");
                Equal(0, Read(Counter), "first PB1 pulse is held by the divide-by-two prescaler");
                portB.OnGPIO(1, true);
                Equal(2, Read(timer0Counter), "second TCLK_IN0 edge reaches eTMR0");
                Equal(1, Read(Counter), "second TCLK_IN0 edge increments the divided eTMR1 count");
                Expect(timer.ExtTrigger.IsSet, "trigger stays high after the first divided count");
                portB.OnGPIO(1, false);
                portB.OnGPIO(3, true);
                Equal(1, Read(captureValue), "rising capture latches the externally driven count");
                Equal(1, Read(dmaDestination), "DMA writes the first capture to SRAM");
                Equal(0x10004, Read(descriptor + 0x14), "one DMA beat remains after the first capture");

                Write(externalClockSelect, 4);
                Pulse(portB, 1);
                Equal(3, Read(timer0Counter), "changing eTMR1 clock source leaves eTMR0 on TCLK_IN0");
                Equal(1, Read(Counter), "eTMR1 ignores the previously selected external clock");
                Pulse(portE, 0);
                Equal(1, Read(Counter), "first TCLK_IN1 edge on PE0 advances the prescaler");
                portA.OnGPIO(5, true);
                Equal(2, Read(Counter), "PA5 supplies the second TCLK_IN1 edge");
                Equal(1, Read(ioStatus) & 1, "external compare sets the channel output");
                Equal(1, Read(Status) & 1, "external compare sets its status flag");
                Expect(timer.Connections[0].IsSet && !timer.ExtTrigger.IsSet, "external compare raises the channel IRQ and lowers EXT_TRIG");
                Pulse(portE, 0);
                Equal(2, Read(Counter), "another edge on PE0 keeps the divided count at two");
                portA.OnGPIO(5, false);

                Write(externalClockSelect, 12);
                Pulse(portB, 1);
                Pulse(portA, 5);
                Pulse(portE, 5);
                Equal(4, Read(timer0Counter), "disconnected eTMR1 clock leaves eTMR0 counting on PB1");
                Equal(2, Read(Counter), "selector three disconnects every eTMR1 clock input");
                portB.OnGPIO(3, false);
                Equal(2, Read(captureValue), "falling capture latches the current count");
                Equal(1, Read(pulseWidth), "capture pulse width is measured in timer ticks");
                Equal(2, Read(dmaDestination + 4), "DMA writes the second capture to SRAM");
                Equal(1, Read(dma + 0x24), "the second capture completes the DMA channel");

                Write(Status, 1);
                Write(TriggerEnable, 0x170004);
                Write(externalClockSelect, 8);
                Pulse(portE, 5);
                Equal(2, Read(Counter), "first TCLK_IN2 edge advances the prescaler");
                Write(TimerClock, 0);
                Pulse(portE, 5);
                Pulse(portE, 5);
                Equal(2, Read(Counter), "gated external clock discards incoming edges");
                Expect(!timer.ExtTrigger.IsSet, "gated timer keeps EXT_TRIG low");
                Write(TimerClock, 1);
                Pulse(portE, 5);
                Equal(3, Read(Counter), "TCLK_IN2 resumes the saved prescaler phase");
                Equal(0, Read(ioStatus) & 1, "channel output goes low at the next external compare");
                Equal(1, Read(Status) & (OverflowIRQ | 1), "external match sets the channel flag before overflow");
                Expect(timer.ExtTrigger.IsSet, "external match starts EXT_TRIG");
                RunFor(490);
                Expect(timer.ExtTrigger.IsSet, "EXT_TRIG remains high before its bus-clock deadline");
                Equal(3, Read(Counter), "the counter stays at MOD without external edges");
                RunFor(20);
                Expect(!timer.ExtTrigger.IsSet, "EXT_TRIG falls after its bus-clock deadline");
                Equal(3, Read(Counter), "EXT_TRIG ends without additional TCLK edges");
                Pulse(portE, 5);
                Pulse(portE, 5);
                Equal(0, Read(Counter), "external modulus wrap resets the counter");
                Equal(OverflowIRQ, Read(Status) & OverflowIRQ, "external modulus wrap sets the overflow flag");
                Expect(timer.IRQ.IsSet, "external modulus wrap asserts the overflow IRQ");

                Write(Control, 0x2f01);
                Pulse(portE, 5);
                Pulse(portE, 5);
                Equal(0, Read(Counter), "internal clock mode ignores external pulses");
                RunFor(1_020);
                Equal(1, Read(Counter), "internal clock advances the counter after switching sources");

                static void Pulse(YuntuGPIO port, int pin)
                {
                    port.OnGPIO(pin, true);
                    port.OnGPIO(pin, false);
                }
            }

            public void CheckChannelCompare()
            {
                const ulong ioStatus = Status + 4, channelInitial = Status + 0x20;
                const ulong channel0 = Status + 0x80, channel1 = Status + 0xc0;
                const ulong pinMuxB2 = 0x40013008, pinMuxB3 = 0x4001300c;
                const ulong dmaClock = 0x4007d020, dma = 0x40008000, descriptor = dma + 0x400;
                const ulong dmaDestination = 0x20000000, dmaComplete = dma + 4, dmaDone = dma + 0x24;
                const ulong timer3 = 0x4004c000, timer3Clock = Timer2Clock + 4;
                const ulong timer3Counter = timer3 + 8, timer3Initial = timer3 + 0x30;
                const ulong timer3Control = timer3 + 0x10, timer3Sync = timer3 + 0x14, timer3Modulus = timer3 + 0x34;
                const ulong timer3Channel0 = timer3 + 0x80, timer3Channel1 = timer3 + 0xc0;
                const uint channel0Flag = 1, channel1Flag = 2, pair = channel0Flag | channel1Flag;
                const uint timer3Flags = OverflowIRQ | pair, initializeOutput = 1u << 4, sentinel = uint.MaxValue;
                var portB = Port('b');

                Write(dmaClock, 1);
                Write(TimerClock, 1);
                Write(pinMuxB2, 0x200);
                Write(pinMuxB3, 0x200);
                Write(Modulus, 31);
                Write(channelInitial, channel1Flag);
                Write(channel0, 0x1012);
                Write(channel0 + 4, 6);
                Write(channel0 + 8, 18);
                Write(channel1, 0xa012);
                Write(channel1 + 4, 10);
                Write(channel1 + 8, 24);
                Write(InterruptEnable, pair);
                Write(Control, 0x2f01);
                Equal(0, Read(ioStatus) & pair, "both IOSTS bits reflect the initially low even channel");
                Expect(!portB.IsDrivingHigh(2) && portB.IsDrivingHigh(3), "CHINIT initializes PB2 low and PB3 high");
                Equal(0, Read(channel0) & initializeOutput, "output initialization self-clears on the even channel");
                Equal(0, Read(channel1) & initializeOutput, "output initialization self-clears on the odd channel");
                RunFor(5_900);
                Equal(0, Read(ioStatus) & pair, "IOSTS stays low before the first compare");
                Expect(!portB.IsDrivingHigh(2) && portB.IsDrivingHigh(3), "pads retain their initial states before the first compare");
                Equal(0, Read(Status) & pair, "channel flags stay clear before the first compare");
                Expect(!timer.Connections[0].IsSet, "paired IRQ stays low before the first compare");
                RunFor(120);
                Equal(pair, Read(ioStatus) & pair, "both IOSTS bits mirror the high even channel");
                Expect(portB.IsDrivingHigh(2) && portB.IsDrivingHigh(3), "the first compare drives PB2 high");
                Equal(channel0Flag, Read(Status) & pair, "the first compare sets the even channel flag");
                Expect(timer.Connections[0].IsSet, "the even channel raises the paired IRQ");
                RunFor(4_000);
                Equal(pair, Read(ioStatus) & pair, "IOSTS keeps mirroring the even channel after the odd compare");
                Expect(portB.IsDrivingHigh(2) && !portB.IsDrivingHigh(3), "the odd compare toggles PB3 low");
                Equal(pair, Read(Status) & pair, "both flags latch after the odd compare");
                Expect(timer.Connections[0].IsSet, "the odd channel shares the paired IRQ");

                Write(Status, channel0Flag);
                Equal(channel1Flag, Read(Status) & pair, "acknowledging channel 0 keeps channel 1 pending");
                Expect(timer.Connections[0].IsSet, "the remaining channel flag keeps the IRQ high");
                Write(Status, channel1Flag);
                Equal(0, Read(Status) & pair, "acknowledging both channels clears their flags");
                Expect(!timer.Connections[0].IsSet, "the paired IRQ falls after both flags clear");

                Write(InterruptEnable, channel0Flag);
                Write(channel0, 0x40001002);
                Write(dmaDestination, sentinel);
                Write(dmaDestination + 4, sentinel);
                bus.WriteByte(dma + 0x40, 20);
                Write(descriptor, (uint)Counter);
                Write(descriptor + 4, 0x02020000);
                Write(descriptor + 8, 4);
                Write(descriptor + 0x10, (uint)dmaDestination);
                Write(descriptor + 0x14, 0x20004);
                Write(descriptor + 0x1c, 0x28000);
                Write(dma + 0x18, 1);

                RunFor(7_800);
                Equal(sentinel, Read(dmaDestination), "destination stays untouched before VAL1");
                Equal(0x20004, Read(descriptor + 0x14), "both DMA beats remain pending before VAL1");
                RunFor(200);
                Equal(0, Read(ioStatus) & channel0Flag, "VAL1 drives the output low");
                Equal(channel0Flag, Read(Status) & channel0Flag, "VAL1 sets the compare flag in DMA mode");
                Expect(!timer.Connections[0].IsSet, "DMA mode suppresses the compare IRQ");
                Equal(18, Read(dmaDestination), "VAL1 transfers the counter value to SRAM");
                Equal(sentinel, Read(dmaDestination + 4), "VAL1 writes exactly one DMA beat");
                Equal(0x10004, Read(descriptor + 0x14), "the second DMA beat remains pending after VAL1");
                Equal(0, Read(dmaDone), "DMA completion waits for VAL0");
                RunFor(20_000);
                Equal(channel0Flag, Read(ioStatus) & channel0Flag, "VAL0 drives the output high again");
                Equal(channel0Flag, Read(Status) & channel0Flag, "VAL0 keeps the compare flag set");
                Expect(!timer.Connections[0].IsSet, "the pending flag stays masked from IRQ in DMA mode");
                Equal(1, Read(dmaDone), "VAL0 completes the second DMA beat");
                Equal(1, Read(dmaComplete), "DMA completion status is set");
                Equal(0, Read(dma + 0x0c), "both DMA beats complete without an error");
                Equal(6, Read(dmaDestination + 4), "VAL0 transfers the counter value after wrap");
                Write(channel0, 0x1002);
                Expect(timer.Connections[0].IsSet, "restoring IRQ mode exposes the pending compare flag");
                Write(Status, channel0Flag);
                Expect(!timer.Connections[0].IsSet, "acknowledging the compare releases the IRQ");

                Write(timer3Clock, 1);
                Equal(uint.MaxValue, Read(timer3Modulus), "eTMR3 starts with its full 32-bit modulus");
                Equal(31, Read(Modulus), "starting eTMR3 leaves eTMR1 modulus unchanged");
                Write(timer3Initial, 0xfffffffc);
                Write(timer3Sync, 4);
                Write(timer3Channel0, 0x40001002);
                Write(timer3Channel0 + 4, 0xfffffffe);
                Write(timer3Channel1, 0x40008002);
                Write(timer3Channel1 + 8, 0xffffffff);
                Write(dmaComplete, 1);
                Write(dmaDone, 1);
                bus.WriteByte(dma + 0x40, 37);
                Write(descriptor, (uint)timer3Counter);
                Write(descriptor + 0x10, (uint)(dmaDestination + 8));
                Write(timer3Control, 0x2f01);
                RunFor(1_900);
                Equal(0xfffffffd, Read(timer3Counter), "32-bit counter advances before the first compare");
                Equal(0, Read(timer3) & timer3Flags, "both channel flags and overflow stay clear before the first compare");
                Equal(0x20004, Read(descriptor + 0x14), "neither eTMR3 compare has requested DMA yet");
                RunFor(120);
                Equal(0xfffffffe, Read(timer3Counter), "eTMR3 reaches the first compare");
                Equal(channel0Flag, Read(timer3) & timer3Flags, "the first eTMR3 compare sets only the even channel flag");
                Equal(channel0Flag, Read(timer3 + 4) & channel0Flag, "the first eTMR3 compare drives the even output high");
                Equal(0xfffffffe, Read(dmaDestination + 8), "eTMR3 CH0 transfers through the shared DMA source");
                Equal(0x10004, Read(descriptor + 0x14), "one eTMR3 DMA beat remains after CH0");
                RunFor(1_000);
                Equal(uint.MaxValue, Read(timer3Counter), "eTMR3 reaches its full-width modulus");
                Equal(pair, Read(timer3) & timer3Flags, "both eTMR3 channel flags are set at the modulus");
                Equal(pair, Read(timer3 + 4) & pair, "both eTMR3 IOSTS bits report high at the modulus");
                Equal(uint.MaxValue, Read(dmaDestination + 12), "eTMR3 CH1 transfers through the same source one tick later");
                Equal(1, Read(dmaDone), "the second eTMR3 compare completes DMA");
                RunFor(1_000);
                Equal(0xfffffffc, Read(timer3Counter), "32-bit modulus wraps to the programmed initial value");
                Equal(OverflowIRQ, Read(timer3) & OverflowIRQ, "32-bit modulus wrap sets overflow");
            }

            public void CheckCaptureFilterRearm()
            {
                const ulong channel0 = Status + 0x80, captureValue = channel0 + 0x14, ioStatus = Status + 4;
                const uint captureMode = 3, filter = (6u << 20) | (8u << 16), channelFlag = 1;
                const uint rising = 1u << 24, falling = 2u << 24;
                const uint fastBus = 48_000_000, filterCycles = 48;
                const ulong filterNanoseconds = 1_000;
                Write(TimerClock, 1);
                Write(Modulus, 200);
                Write(channel0, captureMode | filter | rising);
                Write(InterruptEnable, channelFlag);
                Write(Control, 1);

                // Register before the channel creates its filter, so this runs first on the shared deadline.
                var reconfigure = new LimitTimer(machine.ClockSource, fastBus, timer, "capture reconfiguration",
                    limit: filterCycles, workMode: WorkMode.OneShot, eventEnabled: true);
                reconfigure.LimitReached += () =>
                {
                    Write(channel0, captureMode | filter | falling);
                    timer.SetCaptureInput(0, false);
                };
                timer.SetCaptureInput(0, true);
                reconfigure.Enabled = true;

                RunFor(filterNanoseconds);
                Equal(channelFlag, Read(ioStatus) & channelFlag, "old expiry leaves the newly qualified high level unchanged");
                Equal(0, Read(Status) & channelFlag, "old expiry cannot capture the new falling edge");
                Expect(!timer.Connections[0].IsSet, "old expiry does not assert the capture IRQ");
                RunFor(filterNanoseconds - 1);
                Equal(0, Read(captureValue), "new falling edge still needs the last nanosecond to qualify");
                RunFor(1);
                Equal(0, Read(ioStatus) & channelFlag, "new falling edge updates the qualified input");
                Equal(channelFlag, Read(Status) & channelFlag, "the new interval latches the falling capture");
                Expect(timer.Connections[0].IsSet, "the new interval asserts the capture IRQ");
                Equal(Read(Counter), Read(captureValue), "CVAL records the counter when the new edge qualifies");
            }

            public void CheckCapture()
            {
                const ulong ioStatus = Status + 4, channel0 = Status + 0x80, captureValue = channel0 + 0x14;
                const ulong positivePeriods = channel0 + 0x18, negativePeriods = channel0 + 0x20;
                const ulong pinMuxB2 = 0x40013008, pinMuxA1 = 0x40012004, timerOptions = 0x4007b01c;
                const ulong acmp = 0x40043000, acmpClock = 0x4007d10c;
                const ulong dmaClock = 0x4007d020, dma = 0x40008000, descriptor = dma + 0x400;
                const ulong dmaDestination = 0x20000020;
                const ulong timer2 = 0x4004b000, timer2CaptureValue = timer2 + 0xd4;
                const uint channel0Flag = 1, positivePulseFlag = 1u << 16, negativePulseFlag = 1u << 24;
                const uint flagsAfterFalling = channel0Flag | positivePulseFlag, sentinel = uint.MaxValue;
                var portB = Port('b');
                var adc0 = (YuntuADC)machine["sysbus.adc0"];

                Write(dmaClock, 1);
                Write(TimerClock, 1);
                Write(Modulus, 31);
                Write(channel0, 0x03680003);
                Write(InterruptEnable, channel0Flag);
                Write(Control, 0x2f01);
                portB.OnGPIO(2, true);
                RunFor(3_000);
                Equal(0, Read(captureValue), "PB2 is disconnected before selecting ALT2");
                Equal(0, Read(ioStatus) & channel0Flag, "disconnected PB2 does not raise the capture input readback");
                Equal(0, Read(Status) & channel0Flag, "disconnected PB2 leaves the capture flag clear");
                portB.OnGPIO(2, false);
                Write(pinMuxB2, 0x200);
                portB.OnGPIO(2, true);
                RunFor(500);
                portB.OnGPIO(2, false);
                RunFor(6_520);
                Equal(10, Read(Counter), "counter advances while the filter rejects the glitch");
                Equal(0, Read(captureValue), "the 48-cycle filter rejects a half-microsecond glitch");
                Equal(0, Read(ioStatus) & channel0Flag, "rejected glitch leaves the qualified input low");
                Equal(0, Read(Status) & channel0Flag, "rejected glitch leaves the capture flag clear");
                portB.OnGPIO(2, true);
                RunFor(900);
                Equal(0, Read(captureValue), "new rising edge remains pending before the filter deadline");
                Expect(!timer.Connections[0].IsSet, "capture IRQ remains low before the filter deadline");
                RunFor(120);
                Equal(11, Read(captureValue), "stable rising edge captures CNT");
                Equal(11, Read(Counter), "captured value matches the live count");
                Equal(channel0Flag, Read(ioStatus) & channel0Flag, "qualified input reads high");
                Equal(channel0Flag, Read(Status) & channel0Flag, "rising capture sets the channel flag");
                Expect(timer.Connections[0].IsSet, "rising capture raises the paired IRQ");
                Write(captureValue, 0x5555);
                Write(Status, channel0Flag);
                Equal(11, Read(captureValue), "CVAL is read-only");
                Expect(!timer.Connections[0].IsSet, "acknowledging the capture releases the IRQ");

                RunFor(36_000);
                portB.OnGPIO(2, false);
                RunFor(1_020);
                Equal(16, Read(captureValue), "falling edge captures after the counter wraps");
                Equal(0, Read(ioStatus) & channel0Flag, "qualified input reads low");
                Equal(flagsAfterFalling, Read(Status) & flagsAfterFalling, "falling edge sets capture and high-pulse flags");
                Equal(1, Read(positivePeriods), "the 37-tick high pulse includes one MOD period");
                Equal(6, Read(positivePeriods + 4), "the high pulse includes six residual ticks");

                Write(Status, flagsAfterFalling);
                Write(channel0, 0x43680003);
                Write(timerOptions, 0x100);
                Write(acmpClock, 1);
                Write(acmp + 4, 0x8003);
                adc0.SetSample(0, 0x700);
                Write(acmp, 0x103);
                Write(dmaDestination, sentinel);
                Write(dmaDestination + 4, sentinel);
                bus.WriteByte(dma + 0x40, 20);
                Write(descriptor, (uint)captureValue);
                Write(descriptor + 4, 0x02020000);
                Write(descriptor + 8, 4);
                Write(descriptor + 0x10, (uint)dmaDestination);
                Write(descriptor + 0x14, 0x20004);
                Write(descriptor + 0x1c, 0x28000);
                Write(dma + 0x18, 1);
                portB.OnGPIO(2, true);
                RunFor(2_000);
                Equal(16, Read(captureValue), "CIM routes ACMP0 instead of the PB2 edge");
                Equal(0, Read(Status) & channel0Flag, "disconnected PB2 leaves the capture flag clear");
                Equal(sentinel, Read(dmaDestination), "disconnected PB2 cannot request capture DMA");

                adc0.SetSample(0, 0x900);
                RunFor(2_000);
                var risingCapture = Read(captureValue);
                Expect(risingCapture != 16, "ACMP rising edge updates CVAL");
                Equal(channel0Flag, Read(ioStatus) & channel0Flag, "qualified ACMP rising edge sets IOSTS");
                Equal(channel0Flag, Read(Status) & channel0Flag, "qualified ACMP rising edge sets the capture flag");
                Expect(!timer.Connections[0].IsSet, "capture DMA mode suppresses the paired IRQ");
                Equal(risingCapture, Read(dmaDestination), "CVAL updates before the rising edge requests DMA");
                Equal(0x10004, Read(descriptor + 0x14), "the rising capture uses one DMA beat");
                Equal(negativePulseFlag, Read(Status) & negativePulseFlag, "rising edge latches the low-pulse flag");
                Equal(0, Read(negativePeriods), "the low pulse stays within one MOD period");
                Equal(risingCapture - 16, Read(negativePeriods + 4), "low pulse measures ticks between the two captures");

                adc0.SetSample(0, 0x700);
                RunFor(2_000);
                var fallingCapture = Read(captureValue);
                Expect(fallingCapture != Read(dmaDestination), "ACMP falling edge captures a new count");
                Equal(fallingCapture, Read(dmaDestination + 4), "falling edge supplies the second DMA beat");
                Equal(1, Read(dma + 0x24), "second captured count completes DMA");
                Equal(flagsAfterFalling, Read(Status) & flagsAfterFalling, "falling edge latches capture and high-pulse flags again");

                Write(timerOptions, 0);
                Write(TimerClock, 0);
                RunFor(2_000);
                Write(TimerClock, 1);
                RunFor(2_000);
                Equal(Read(dmaDestination + 4), Read(captureValue), "clock stop cancels pending qualification before PB2 capture");
                Equal(channel0Flag, Read(ioStatus) & channel0Flag, "restarting the clock restores the high pad baseline");

                Write(Timer2Clock, 1);
                Write(timer2 + 0x34, 31);
                Write(timer2 + 0xc0, 0x01000003);
                Write(timer2 + 0x10, 0x2f01);
                Write(pinMuxA1, 0x200);
                Write(timerOptions, 0x1000);
                RunFor(5_020);
                portA.OnGPIO(1, true);
                Equal(5, Read(timer2CaptureValue), "eTMR2 CH1 captures the eTMR1 pad edge through the XOR route");
                Equal(2, Read(timer2) & 2, "rising capture sets the eTMR2 CH1 flag");
                Equal(2, Read(timer2 + 4) & 2, "positive XOR output is visible on eTMR2 CH1");
                portA.OnGPIO(1, false);
                Equal(5, Read(timer2CaptureValue), "falling edge preserves the rising-only capture value");
                Equal(0, Read(timer2 + 4) & 2, "negative XOR output is visible on eTMR2 CH1");
            }

            public void CheckFaultRecovery(string backlight)
            {
                const ulong ioStatus = Status + 4, channelMask = Status + 0x28, channelFaultValue = Status + 0x2c;
                const ulong tmuClock = 0x4007d120, tmuFaultSelect = 0x4004802c, cimTimerClockOptions = 0x4007b018;
                const ulong nvicEnable109 = 0xe000e10c, nvicPending109 = 0xe000e20c;
                const uint nvicFaultBit = 1u << 13, fault0 = 1u << 8, fault1 = 1u << 9, faultFlags = 0xf00;
                const uint faultInputs = 0xf0000, fault0Input = 1u << 16, fault1Input = 1u << 17;
                var portC = Port('c');

                ((YuntuBoardInputs)machine["sysbus.boardInputs"]).ConnectBacklight(backlight);
                Write(PinMuxA12, 0x200);
                Write(tmuClock, 1);
                Write(TimerClock, 1);
                Write(nvicEnable109, nvicFaultBit);
                Write(Modulus, 39);
                Write(Midpoint, 10);
                Write(Channel6, 1);
                Write(Channel6 + 8, 20);
                Write(Control, 0x2f01);
                Write(InterruptEnable, fault0);
                Write(Fault, 0x68040001);
                portC.OnGPIO(8, true);
                RunFor(2_000);
                Equal(128, timer.GetDuty(6), "unmuxed FLT0 leaves the PWM duty intact");
                Equal(0, Read(Status) & faultFlags, "PC8 cannot set a fault before selecting ALT3");
                portC.OnGPIO(8, false);
                Write(PinMuxC8, 0x300);
                portC.OnGPIO(8, true);
                RunFor(500);
                portC.OnGPIO(8, false);
                RunFor(1_520);
                Equal(4, Read(Counter), "counter advances while FLT0 rejects the short pulse");
                Equal(0, Read(Status) & faultFlags, "48-cycle FLT0 filter rejects a half-microsecond pulse");
                Equal(0, Read(ioStatus) & faultInputs, "rejected pulse leaves qualified fault inputs low");
                Equal(128, timer.GetDuty(6), "rejected pulse leaves the PWM duty intact");
                portC.OnGPIO(8, true);
                RunFor(900);
                Equal(0, Read(Status) & 0xff00, "stable FLT0 remains pending before the filter deadline");
                Equal(128, timer.GetDuty(6), "PWM remains active before the filter deadline");
                RunFor(120);
                Equal(5, Read(Counter), "FLT0 qualifies at the next counter tick");
                Equal(fault0, Read(Status) & faultFlags, "qualified FLT0 latches its flag");
                Equal(fault0Input, Read(ioStatus) & fault0Input, "FLT0 input readback is high after qualification");
                Expect(timer.FaultIRQ.IsSet && !timer.IRQ.IsSet, "qualified FLT0 raises the fault IRQ only");
                Equal(nvicFaultBit, Read(nvicPending109) & nvicFaultBit, "fault IRQ reaches NVIC line 109");
                Equal(0, Read(ioStatus) & Even, "qualified fault forces the backlight channel low");
                CheckFaultDuty(0, "qualified FLT0 turns the backlight off");

                portC.OnGPIO(8, false);
                RunFor(5_020);
                Equal(10, Read(Counter), "counter reaches MID after FLT0 returns low");
                Equal(0, Read(ioStatus) & fault0Input, "FLT0 readback falls after input qualification");
                Equal(fault0, Read(Status) & fault0, "FLT0 stays latched after the qualified input falls");
                Equal(0, timer.GetDuty(6), "latched FLT0 keeps PWM forced");
                Write(Status, fault0);
                Expect(!timer.FaultIRQ.IsSet, "acknowledging FLT0 releases the fault IRQ");
                Equal(0, timer.GetDuty(6), "acknowledgement leaves PWM waiting for the next MID");
                RunFor(39_800);
                Equal(9, Read(Counter), "counter is one tick before the recovery MID");
                Equal(0, timer.GetDuty(6), "PWM stays forced before MID recovery");
                RunFor(200);
                Equal(10, Read(Counter), "counter reaches the recovery MID");
                CheckFaultDuty(128, "PWM and the backlight recover at MID");

                Write(Status, OverflowIRQ);
                Write(channelMask, Even);
                Write(channelFaultValue, 0x1000);
                Write(Fault, 0xa0002);
                Write(tmuFaultSelect, 0x10000);
                Equal(0, Read(Status) & faultFlags, "TMU fault remains disconnected before the CIM route is selected");
                Equal(0, timer.GetDuty(6), "the active channel mask forces duty low");
                Write(cimTimerClockOptions, 0x200000);
                Equal(fault1Input, Read(ioStatus) & fault1Input, "CIM selects the TMU fault as the qualified input");
                Equal(fault1, Read(Status) & faultFlags, "selected TMU input latches FLT1");
                CheckFaultDuty(255, "FLT1 forces the backlight high despite the channel mask");

                Write(channelMask, 0);
                Write(tmuFaultSelect, 0);
                Equal(0, Read(Status) & fault1, "FAUTO clears FLT1 when the TMU input falls");
                Expect(!timer.FaultIRQ.IsSet, "FAUTO releases the fault IRQ");
                Equal(255, timer.GetDuty(6), "PWM stays forced until MOD recovery");
                RunFor(28_800);
                Equal(38, Read(Counter), "counter is one tick before the recovery MOD");
                Equal(255, timer.GetDuty(6), "PWM stays forced just before MOD");
                RunFor(200);
                Equal(39, Read(Counter), "counter reaches the recovery MOD");
                Equal(0, Read(Status) & OverflowIRQ, "MOD recovery precedes overflow");
                Equal(128, timer.GetDuty(6), "MOD recovery restores the PWM duty");

                Write(Fault, 0xd0002);
                Write(tmuFaultSelect, 0x10000);
                Write(tmuFaultSelect, 0);
                Equal(fault1, Read(Status) & fault1, "FAUTO mode 1 retains the FLT1 flag");
                Expect(timer.FaultIRQ.IsSet, "retained FLT1 keeps its IRQ high");
                Equal(128, timer.GetDuty(6), "FAUTO mode 1 restores PWM on input release");
                Write(Status, fault1);
                portC.OnGPIO(8, true);
                Write(Fault, 0x2e0101);
                portC.OnGPIO(8, false);
                portC.OnGPIO(8, true);
                RunFor(30);
                Equal(fault0, Read(Status) & fault0, "short active-low fault is still latched during the stretch");
                Equal(255, timer.GetDuty(6), "fault stretch keeps PWM forced high");
                RunFor(30);
                Equal(0, Read(Status) & fault0, "two bus cycles release the stretched fault");
                Equal(128, timer.GetDuty(6), "PWM recovers after the stretched fault");

                portC.OnGPIO(8, false);
                Write(Fault, 0x68120001);
                Write(TimerClock, 0);
                portC.OnGPIO(8, true);
                Equal(39, Read(Counter), "clock gate holds the counter at MOD");
                Equal(fault0, Read(Status) & fault0, "FCOMB asserts FLT0 while the timer clock is gated");
                Equal(255, timer.GetDuty(6), "FCOMB forces PWM high while gated");
                portC.OnGPIO(8, false);
                Equal(0, Read(Status) & fault0, "FLT0 flag clears when the FCOMB input falls");
                Equal(255, timer.GetDuty(6), "disabled recovery keeps the output forced after input release");
                Write(Fault, 0);
                CheckFaultDuty(0, "disabling faults with the timer gated switches the backlight off");

                Write(TimerClock, 1);
                Write(Fault, 0xe0003);
                portC.OnGPIO(8, true);
                Write(tmuFaultSelect, 0x10000);
                Equal(fault0 | fault1, Read(Status) & faultFlags, "both fault sources can remain active together");
                Equal(255, timer.GetDuty(6), "active faults force PWM high");
                Write(channelFaultValue, 0x2000);
                CheckFaultDuty(0, "tri-stating PA12 darkens the virtual panel");
                Write(channelFaultValue, 0x1000);
                Write(tmuFaultSelect, 0);
                Equal(fault0, Read(Status) & faultFlags, "FLT0 stays active after the TMU fault falls");
                Equal(255, timer.GetDuty(6), "remaining fault keeps PWM forced high");
                Expect(timer.FaultIRQ.IsSet, "remaining fault keeps the IRQ high");
                portC.OnGPIO(8, false);
                Equal(0, Read(Status) & faultFlags, "clearing both inputs releases the fault flags");
                Equal(128, timer.GetDuty(6), "clearing both faults restores PWM");
                Expect(!timer.FaultIRQ.IsSet, "clearing both faults releases the IRQ");

                void CheckFaultDuty(uint expected, string description)
                {
                    Equal(expected, timer.GetDuty(6), description);
                    CheckBrightness(expected, backlight, description);
                }
            }

            public void CheckQuadrature()
            {
                const ulong ioStatus = Status + 4, quadratureCount = Status + 0x0c;
                const ulong quadratureControl = Status + 0x40, quadratureInitial = Status + 0x44, quadratureModulus = Status + 0x48;
                const ulong timer0Clock = TimerClock - 4, timer0QuadratureControl = 0x40049040, timer0QuadratureModulus = 0x40049048;
                const ulong timer2 = 0x4004b000, timer2IoStatus = timer2 + 4, timer2QuadratureCount = timer2 + 0x0c;
                const ulong timer2InterruptEnable = timer2 + 0x1c, timer2QuadratureModulus = Timer2Quadrature + 8;
                const ulong nvicEnable = 0xe000e10c, nvicPending = 0xe000e20c;
                const ulong pinMuxB2 = 0x40013008, pinMuxB3 = 0x4001300c, pinMuxE4 = 0x40016010;
                const uint irq110 = 1u << 14, irq116 = 1u << 20;
                const uint quadratureOverflow = 1u << 14, quadratureDirection = 1u << 15;
                const uint quadratureFlags = quadratureOverflow | quadratureDirection;
                const uint phaseA = 1u << 24, phaseB = 1u << 25;
                var portB = Port('b');
                var portE = Port('e');
                var encoder = (YuntuEnhancedTimer)machine["sysbus.etmr2"];

                Write(timer0Clock, 1);
                Write(TimerClock, 1);
                Write(Timer2Clock, 1);
                Write(nvicEnable, irq110 | irq116);
                Write(timer0QuadratureControl, 1);
                Write(timer0QuadratureModulus, 5);
                Equal(0, Read(timer0QuadratureControl), "eTMR0 quadrature control is reserved");
                Equal(0, Read(timer0QuadratureModulus), "eTMR0 quadrature modulus is reserved");
                Equal(0xffff, Read(quadratureModulus), "eTMR1 has a 16-bit quadrature modulus");
                Equal(0xffff, Read(timer2QuadratureModulus), "eTMR2 has a 16-bit quadrature modulus");

                Write(Modulus, 15);
                Write(Channel6, 1);
                Write(Channel6 + 8, 8);
                Write(TriggerEnable, 0x610);
                Write(Control, 0x2f01);
                RunFor(1_020);
                Equal(1, Read(Counter), "ordinary CNT advances before enabling quadrature");
                Expect(timer.ExtTrigger.IsSet, "PWM drives EXT_TRIG before enabling quadrature");
                Equal(128, timer.GetDuty(6), "channel 6 starts with 50% PWM duty");

                Write(quadratureInitial, 2);
                Write(quadratureModulus, 5);
                Write(quadratureControl, 1);
                portB.OnGPIO(3, true);
                RunFor(3_000);
                Equal(1, Read(Counter), "QDEN holds the ordinary counter");
                Equal(2, Read(quadratureCount), "unmuxed PB3 leaves QDCNT at QDINIT");
                Equal(0, Read(ioStatus), "quadrature disables channel outputs with both phases low");
                Expect(!timer.ExtTrigger.IsSet, "quadrature disconnects the PWM trigger");
                Equal(0, timer.GetDuty(6), "quadrature suppresses PWM duty");
                portB.OnGPIO(3, false);
                Write(pinMuxB3, 0x400);
                Write(pinMuxB2, 0x400);
                portB.OnGPIO(3, true);
                Equal(3, Read(quadratureCount), "first A-leading edge increases QDCNT");
                Equal(phaseA, Read(ioStatus), "phase A readback is high");
                portB.OnGPIO(2, true);
                Equal(4, Read(quadratureCount), "second A-leading edge increases QDCNT");
                Equal(phaseA | phaseB, Read(ioStatus), "both phase readbacks are high");
                portB.OnGPIO(3, false);
                Equal(5, Read(quadratureCount), "third A-leading edge reaches QDMOD");
                Equal(phaseB, Read(ioStatus), "phase A falls while phase B stays high");
                portB.OnGPIO(2, false);
                Equal(2, Read(quadratureCount), "fourth A-leading edge wraps to QDINIT");
                Equal(quadratureOverflow, Read(Status) & (quadratureFlags | OverflowIRQ), "forward wrap sets QDTOF with QDDIR clear");
                Expect(!timer.IRQ.IsSet, "masked QDTOF leaves the IRQ low");
                Write(InterruptEnable, quadratureOverflow);
                Expect(timer.IRQ.IsSet, "unmasking QDTOF asserts the IRQ");
                Equal(irq110, Read(nvicPending) & irq110, "eTMR1 quadrature overflow pends NVIC IRQ 110");
                Write(Status, quadratureOverflow);
                Expect(!timer.IRQ.IsSet, "acknowledging QDTOF releases the IRQ");

                portB.OnGPIO(2, true);
                Equal(5, Read(quadratureCount), "B-leading underflow wraps to QDMOD");
                Equal(quadratureFlags, Read(Status) & (quadratureFlags | OverflowIRQ), "underflow sets QDTOF and QDDIR");
                Expect(timer.IRQ.IsSet, "underflow raises the quadrature IRQ");
                Write(quadratureCount, 0);
                Write(Status, quadratureFlags);
                Equal(5, Read(quadratureCount), "QDCNT is read-only");
                Equal(quadratureDirection, Read(Status) & quadratureFlags, "writing QDTOF clears its flag and preserves read-only QDDIR");
                Expect(!timer.IRQ.IsSet, "QDTOF acknowledgement releases the IRQ after underflow");
                Write(quadratureControl, 0);
                portB.OnGPIO(2, false);
                RunFor(1_020);
                Equal(2, Read(Counter), "ordinary CNT resumes after QDEN clears");
                Equal(5, Read(quadratureCount), "QDCNT retains its value with quadrature disabled");
                Expect(timer.ExtTrigger.IsSet, "ordinary PWM resumes after QDEN clears");

                Write(Control, 0);
                Write(quadratureControl, 0x11);
                portB.OnGPIO(3, true);
                Equal(5, Read(quadratureCount), "mode 1 reverses phase ordering and underflows on the A edge");
                Equal(quadratureFlags, Read(Status) & quadratureFlags, "reversed phase ordering sets the underflow direction");
                Write(quadratureControl, 0);
                portB.OnGPIO(3, false);
                Write(Status, quadratureOverflow);
                Write(quadratureControl, 0x11021);
                portB.OnGPIO(2, true);
                PulsePhaseA();
                Equal(2, Read(quadratureCount), "mode 2 divides the first inverted A pulse");
                PulsePhaseA();
                Equal(3, Read(quadratureCount), "mode 2 increments after the second pulse with B high");
                Equal(0, Read(Status) & quadratureFlags, "forward movement clears QDDIR");
                portB.OnGPIO(2, false);
                PulsePhaseA();
                PulsePhaseA();
                Equal(2, Read(quadratureCount), "mode 2 decrements after two pulses with B low");
                Equal(quadratureDirection, Read(Status) & quadratureFlags, "reverse movement sets QDDIR without wrapping");

                Write(PinMuxE5, 0x300);
                Write(pinMuxE4, 0x300);
                Write(Timer2Quadrature + 4, 10);
                Write(timer2QuadratureModulus, 11);
                Write(timer2InterruptEnable, quadratureOverflow);
                Write(Timer2Quadrature, 0x68000031);
                portE.OnGPIO(5, true);
                RunFor(1_020);
                Equal(10, Read(timer2QuadratureCount), "mode 3 does not count a direction input edge");
                Equal(phaseA, Read(timer2IoStatus), "qualified eTMR2 phase A is high");
                portE.OnGPIO(4, true);
                RunFor(500);
                portE.OnGPIO(4, false);
                RunFor(1_020);
                Equal(10, Read(timer2QuadratureCount), "48-cycle filter rejects the short eTMR2 phase B pulse");
                Equal(phaseA, Read(timer2IoStatus), "phase B readback stays low after the rejected pulse");
                Expect(!encoder.IRQ.IsSet, "the rejected pulse leaves the eTMR2 IRQ low");
                portE.OnGPIO(4, true);
                RunFor(900);
                Equal(10, Read(timer2QuadratureCount), "filter holds eTMR2 QDCNT before qualification");
                RunFor(120);
                Equal(11, Read(timer2QuadratureCount), "mode 3 counts the filtered B edge with direction selected by A");
                Equal(phaseA | phaseB, Read(timer2IoStatus), "both eTMR2 phase readbacks are high");
                Equal(2, Read(quadratureCount), "eTMR2 phase inputs leave the eTMR1 count independent");
                portE.OnGPIO(4, false);
                RunFor(1_020);
                portE.OnGPIO(4, true);
                RunFor(1_020);
                Equal(10, Read(timer2QuadratureCount), "eTMR2 wraps to its quadrature initial count");
                Equal(quadratureOverflow, Read(timer2) & quadratureFlags, "eTMR2 wrap sets QDTOF with forward direction");
                Expect(encoder.IRQ.IsSet && !timer.IRQ.IsSet, "only eTMR2 asserts the quadrature IRQ");
                Equal(irq116, Read(nvicPending) & irq116, "eTMR2 quadrature overflow pends NVIC IRQ 116");

                Write(timer2, quadratureOverflow);
                Write(Timer2Clock, 0);
                portE.OnGPIO(4, false);
                portE.OnGPIO(4, true);
                Write(Timer2Clock, 1);
                RunFor(2_000);
                Equal(10, Read(timer2QuadratureCount), "IPC gate discards phase edges while the clock is stopped");
                Equal(0, Read(timer2) & quadratureFlags, "discarded edges leave eTMR2 quadrature flags clear");
                Expect(!encoder.IRQ.IsSet, "discarded edges leave the eTMR2 IRQ low");

                CheckPhaseFilterRearmAtExpiry();

                void CheckPhaseFilterRearmAtExpiry()
                {
                    const uint filterControl = 0x68000001, freshModulus = 5;
                    const ulong filterDelay = 1_000; // 48 cycles of the 48 MHz fast bus.
                    Write(Timer2Quadrature, 0);
                    portE.OnGPIO(5, false);
                    portE.OnGPIO(4, false);
                    Write(Timer2Quadrature + 4, 0);
                    Write(timer2QuadratureModulus, 0);
                    Write(Timer2Quadrature, filterControl);

                    var rearmed = false;
                    encoder.IRQ.AddStateChangedHook(RearmOnOverflow);
                    try
                    {
                        portE.OnGPIO(5, true);
                        portE.OnGPIO(4, true);
                        RunFor(filterDelay);
                        Expect(rearmed, "Phase A overflow restarts eTMR2 at the shared phase filter deadline");
                        Equal(0, Read(timer2QuadratureCount), "The old phase B expiry cannot count the new edge");
                        Equal(phaseA | phaseB, Read(timer2IoStatus), "Reset seeds both phase levels before the new B edge qualifies");
                        RunFor(filterDelay - 1);
                        Equal(0, Read(timer2QuadratureCount), "The replacement phase B edge waits the full filter delay");
                        RunFor(1);
                        Equal(freshModulus, Read(timer2QuadratureCount), "The qualified falling B edge wraps QDCNT in the new session");
                        Equal(phaseA, Read(timer2IoStatus), "Only the qualified A phase remains high");
                    }
                    finally
                    {
                        encoder.IRQ.RemoveStateChangedHook(RearmOnOverflow);
                    }

                    void RearmOnOverflow(bool asserted)
                    {
                        if(!asserted || rearmed)
                        {
                            return;
                        }
                        rearmed = true;
                        Write(Timer2Clock, 3);
                        Write(Timer2Clock, 1);
                        Write(timer2QuadratureModulus, freshModulus);
                        Write(Timer2Quadrature, filterControl);
                        portE.OnGPIO(4, false);
                    }
                }

                void PulsePhaseA()
                {
                    portB.OnGPIO(3, true);
                    portB.OnGPIO(3, false);
                }
            }

            public void CheckPairedPWM(string backlight)
            {
                CheckPairedPWMDeadTimeRearm();
                SetUpPairedPWM(backlight);
                Equal(88, timer.GetDuty(6), "Complementary PWM even channel duty");
                Equal(147, timer.GetDuty(7), "Complementary PWM odd channel duty");
                CheckBrightness(88, backlight, "Backlight follows effective even channel duty");

                RunFor(3900);
                CheckPair(3, Odd, "Before the even compare", trigger: false);
                RunFor(120);
                CheckPair(4, 0, "Odd output falls at the even compare");
                RunFor(450);
                CheckPair(4, 0, "Even dead time is still pending", trigger: false);
                RunFor(70);
                CheckPair(4, Even, "Even output rises after 24 bus cycles", trigger: true);
                RunFor(5480);
                CheckPair(10, 0, "Even output falls at its second compare", trigger: false);
                RunFor(700);
                CheckPair(10, 0, "Odd dead time is still pending");
                RunFor(70);
                CheckPair(10, Odd, "Odd output rises after its own 36 bus cycles");

                Write(PinMuxC8, 0x300);
                Write(Fault, 0x0e0001);
                var portC = Port('c');
                portC.OnGPIO(8, true);
                Equal(0, PadOutputs, "Fault forces the complementary pair low");
                Equal(0, timer.GetDuty(6), "Fault suppresses the effective even duty");
                CheckBrightness(0, backlight, "Backlight turns off on fault");
                portC.OnGPIO(8, false);
                Equal(Odd, PadOutputs, "Fault release restores the active channel");
                Equal(88, timer.GetDuty(6), "Fault release restores duty");

                Write(Channel7, 0x21);
                Equal(0, PadOutputs, "Odd polarity is applied after dead time");
                Equal(108, timer.GetDuty(7), "Effective inverted odd duty");
                StopAndClearCounter();
                Write(Channel6 + 8, 12);
                Write(Channel7, 1);
                Write(Channel7 + 4, 8);
                Write(Channel7 + 8, 16);
                Write(Control, 0x08082f01);
                Equal(112, timer.GetDuty(6), "Double switch even duty accounts for both XOR windows");
                Equal(104, timer.GetDuty(7), "Double switch odd duty accounts for both XOR windows");
                RunFor(4550);
                CheckPair(4, Even, "First XOR window");
                RunFor(3470);
                CheckPair(8, 0, "Second generator starts alternating dead time", trigger: false);
                RunFor(800);
                CheckPair(8, Odd, "Second generator drives complementary output");
                RunFor(3740);
                CheckPair(12, Even, "First generator resumes the composite output", trigger: true);

                StopAndClearCounter();
                Write(Channel6 + 8, 5);
                Write(Channel6 + 0x10, 72);
                Write(Control, ComplementaryPWM);
                RunFor(5650);
                Equal(5, Read(Counter), "Short pulse reached its ending compare");
                Expect(!portA.IsDrivingHigh(12) && timer.GetDuty(6) == 0 && !timer.ExtTrigger.IsSet,
                    "A pulse shorter than dead time produces no output or trigger");

                StopAndClearCounter();
                Write(Modulus, 3);
                Write(Channel6 + 4, 1);
                Write(Channel6 + 8, 2);
                Write(Channel6 + 0x10, 24);
                Write(PinMuxB1, 0x400);
                Write(Control, 0x08000011);
                var portB = Port('b');
                portB.OnGPIO(1, true);
                portB.OnGPIO(1, false);
                CheckPair(1, 0, "Counter stopped after one external clock pulse", trigger: false);
                RunFor(550);
                CheckPair(1, Even, "Dead time elapses on the bus while external TCLK is idle", trigger: true);
                Equal(255, timer.GetDuty(6), "Idle TCLK holds the delayed high PWM level");
            }

            private void CheckPairedPWMDeadTimeRearm()
            {
                const uint fastBus = 48_000_000, deadTime = 48;
                const ulong delayNanoseconds = 1_000;
                Write(PinMuxA12, 0x200);
                Write(TimerClock, 3);

                // Register before the eTMR creates its dead-time timer to reset first at the shared deadline.
                var reset = new LimitTimer(machine.ClockSource, fastBus, timer, "PWM reset",
                    limit: deadTime, workMode: WorkMode.OneShot, eventEnabled: true);
                reset.LimitReached += () =>
                {
                    Write(TimerClock, 3);
                    StartPulse();
                };
                StartPulse();
                reset.Enabled = true;

                RunFor(delayNanoseconds);
                CheckPair(0, 0, "The old expiry cannot raise PA12 after reset and rearm", trigger: false);
                RunFor(delayNanoseconds - 1);
                CheckPair(0, 0, "The new pulse waits for the last nanosecond of dead time", trigger: false);
                RunFor(1);
                CheckPair(1, Even, "PA12 rises after the new dead time expires", trigger: true);
                Write(TimerClock, 3);

                void StartPulse()
                {
                    Write(TimerClock, 1);
                    Write(Modulus, 39);
                    Write(Channel6, 1);
                    Write(Channel6 + 8, 20);
                    Write(Channel6 + 0x10, deadTime);
                    Write(TriggerEnable, 0x610);
                    Write(Control, ComplementaryPWM);
                }
            }

            public void CheckPairedPWMClockPhase(string backlight)
            {
                SetUpPairedPWM(backlight);
                RunFor(4217);
                CheckPair(4, 0, "Paired output before frequency change");
                Write(ClockDividers, 0x10000);
                var clock = (YuntuSystemClock)machine["sysbus.scu"];
                Equal(48_000_000, clock.FastBusFrequency, "Dead-time clock after SCU change");
                Equal(48_000_000, clock.SlowBusFrequency, "Counter clock after SCU change");
                RunFor(282);
                Expect(PadOutputs == 0 && !timer.ExtTrigger.IsSet,
                    "No even edge one ns before the rescaled deadline");
                RunFor(1);
                Expect(PadOutputs == Even && timer.ExtTrigger.IsSet,
                    "Even edge and trigger preserve phase at the new frequency");
                RunFor(5717);
                CheckPair(10, 0, "Odd dead time starts at the compare");
                Write(TimerClock, 0);
                RunFor(10_000);
                CheckPair(10, 0, "Dead time remains pending while the clock is gated");
                Write(TimerClock, 1);
                RunFor(532);
                Expect(PadOutputs == 0, "Odd output is still low one ns before expiry");
                RunFor(1);
                Expect(PadOutputs == Odd, "Odd dead time resumed with its fractional cycles");

                CheckPairedDeadTimeBusDivision();
            }

            private void CheckPairedDeadTimeBusDivision()
            {
                void StartPair(uint prescaler, uint evenDelay, uint oddDelay)
                {
                    Write(TimerClock, 3);
                    Write(TimerClock, 1);
                    Write(Modulus, 9);
                    Write(Channel6, 1);
                    Write(Channel6 + 4, 1);
                    Write(Channel6 + 8, 7);
                    Write(Channel6 + 0x10, evenDelay);
                    Write(Channel7, 1);
                    Write(Channel7 + 0x10, oddDelay);
                    Write(TriggerEnable, 0x610); // Route the delayed even output as the PWM trigger.
                    Write(Control, 0x08000001 | ((prescaler - 1) << 8));
                }

                Write(SystemClock, 3); // SIRC, 12 MHz.
                Write(ClockDividers, 0x00060400); // CORE /7, FAST /5.
                StartPair(prescaler: 3, evenDelay: 3, oddDelay: 2);
                RunFor(8749);
                CheckPair(0, Odd, "PA13 is high before the first comparison");
                RunFor(1);
                CheckPair(1, 0, "Both outputs are low after the prescaled comparison", trigger: false);
                RunFor(8749);
                Expect(PadOutputs == 0, "PA12 stays low until three fast-bus cycles have elapsed");
                RunFor(1);
                CheckPair(2, Even, "The even channel rises after exactly three fast-bus cycles", trigger: true);

                StartPair(prescaler: 1, evenDelay: 2, oddDelay: 0);
                RunFor(2917);
                CheckPair(1, 0, "The fractional comparison starts dead time", trigger: false);
                RunFor(2000);
                Write(TimerClock, 0);
                RunFor(10_000);
                CheckPair(1, 0, "The gate holds the pending edge", trigger: false);
                Write(TimerClock, 1);
                RunFor(3832);
                Expect(PadOutputs == 0, "The paused edge is still pending after 8749 active ns");
                RunFor(1);
                CheckPair(3, Even, "The delayed edge preserves the phase of the comparison and the gate", trigger: true);

                RunFor(23_334); // The next comparison at count 1, 11 bus cycles from the start.
                CheckPair(1, 0, "The next period starts a new dead time", trigger: false);
                RunFor(3200); // One complete bus cycle and part of the next one.
                Write(TimerClock, 0);
                Write(ClockDividers, 0x00060200); // CORE /7, FAST /3.
                RunFor(10_000);
                Write(TimerClock, 1);
                RunFor(1749);
                Expect(PadOutputs == 0, "PA12 waits for the last cycle at the new ratio");
                RunFor(1);
                CheckPair(3, Even, "The new divider keeps the bus cycle already counted", trigger: true);

                Write(TimerClock, 3);
                Write(TimerClock, 0);
                Write(Modulus, 9);
                Write(Channel6, 1);
                Write(Channel6 + 8, 7);
                Write(Channel6 + 0x10, 2);
                Write(Channel7, 1);
                Write(Control, 0x08000001);
                RunFor(10_000);
                CheckPair(0, 0, "An output requested while gated waits for the bus clock");
                Write(TimerClock, 1);
                RunFor(3499);
                Expect(PadOutputs == 0, "PA12 is still low before the second bus cycle");
                RunFor(1);
                CheckPair(2, Even, "A request programmed while gated gets the full dead time");
            }

            public void CheckPWMPeriodPhase()
            {
                Write(ClockDividers, 0);
                Write(PLLControl, 0x0e0001);
                Write(SystemClock, 1);
                RunFor(820_000);
                Write(TimerClock, 1);
                Write(PinMuxA12, 0x200);
                Write(Modulus, 5999);
                Write(Channel6, 1);
                Write(Channel6 + 4, 5999);
                Write(Channel6 + 8, 3300);
                Write(InterruptEnable, OverflowIRQ);
                Write(Control, 1);
                RunFor(49_999);
                CheckBeforeWrap("First PWM wrap", highPad: true);
                RunFor(1);
                CheckWrap("First PWM wrap");
                RunFor(49_999_999);
                Write(Status, OverflowIRQ);
                CheckBeforeWrap("Wrap after a thousand periods", highPad: true);
                RunFor(1);
                CheckWrap("Wrap after a thousand periods");
                Write(Status, OverflowIRQ);

                RunFor(49_994);
                Write(TimerClock, 0);
                RunFor(10_000);
                CheckBeforeWrap("Gated timer holds its count");
                Write(TimerClock, 1);
                RunFor(5);
                CheckBeforeWrap("Resumed timer is still one ns before wrap");
                RunFor(1);
                CheckWrap("Resumed timer");
                Write(Status, OverflowIRQ);

                Write(ClockDividers, 0x100);
                RunFor(99_999);
                CheckBeforeWrap("60 MHz PWM wrap", highPad: true);
                RunFor(1);
                CheckWrap("60 MHz PWM wrap");

                CheckPrescaledPWM();
                CheckPrescaledIdleCounter();
            }

            private void CheckPrescaledPWM()
            {
                Write(TimerClock, 3);
                Write(SystemClock, 3); // SIRC, 12 MHz.
                Write(ClockDividers, 0x00060400); // CORE /7, FAST /5.
                Write(TimerClock, 1);
                Write(Modulus, 9);
                Write(Channel6, 1);
                Write(Channel6 + 4, 0);
                Write(Channel6 + 8, 3);
                Write(InterruptEnable, OverflowIRQ);
                Write(Control, 0x201); // Prescaler /3, 105 SIRC cycles per counter tick.

                RunFor(26_249);
                Equal(2, Read(Counter), "Prescaled count one ns before comparison");
                Expect(portA.IsDrivingHigh(12), "PWM is high one ns before comparison");
                RunFor(1);
                Equal(3, Read(Counter), "Prescaled count reaches comparison at 26250 ns");
                Expect(!portA.IsDrivingHigh(12), "PWM falls at the prescaled comparison");
                RunFor(61_249);
                Equal(9, Read(Counter), "Prescaled count one ns before wrap");
                Expect((Read(Status) & OverflowIRQ) == 0, "Overflow is clear before the prescaled wrap");
                RunFor(1);
                CheckWrap("Prescaled PWM after 87500 ns");
                Expect(portA.IsDrivingHigh(12), "The wrap drives PWM high");
                Write(Status, OverflowIRQ);

                RunFor(20_123);
                Write(Modulus, 9);
                Write(TimerClock, 0);
                RunFor(10_000);
                Equal(2, Read(Counter), "The clock gate holds the prescaled count");
                Write(TimerClock, 1);
                RunFor(6126);
                Expect(portA.IsDrivingHigh(12), "PWM holds until the last ns of active time");
                RunFor(1);
                Equal(3, Read(Counter), "Rescheduling and gating preserve the prescaler phase");
                Expect(!portA.IsDrivingHigh(12), "PWM falls after the remaining active source cycles");

                RunFor(61_250);
                RunFor(3500); // One complete fast-bus cycle and part of the next one.
                Write(ClockDividers, 0x00060200); // CORE /7, FAST /3.
                RunFor(13_999);
                Equal(2, Read(Counter), "Prescaled count one ns before the new comparison deadline");
                Expect(portA.IsDrivingHigh(12), "PWM is high before the new comparison deadline");
                RunFor(1);
                Equal(3, Read(Counter), "Changing FAST preserves the completed bus cycle in the prescaler");
                Expect(!portA.IsDrivingHigh(12), "PWM falls after eight fast-bus cycles with the new divider");
            }

            private void CheckPrescaledIdleCounter()
            {
                Write(TimerClock, 3);
                Write(ClockDividers, 0x00060400); // CORE /7, FAST /5.
                Write(TimerClock, 1);
                Write(Control, 0x201);
                RunFor(3500);
                Write(Modulus, ushort.MaxValue);
                RunFor(5250);
                Equal(1, Read(Counter), "Rescheduling the full counter range keeps the unfinished tick");

                Write(Modulus, 3);
                RunFor(26_250); // Finish the first period and set the sticky overflow flag.
                Expect((Read(Status) & OverflowIRQ) != 0, "The first wrap sets overflow before batching");
                RunFor(64 * 35_000 + 10_000);
                Equal(1, Read(Counter), "The prescaled count is visible inside a batch of idle wraps");
                Write(Status, OverflowIRQ);
                RunFor(24_999);
                Equal(3, Read(Counter), "Ending a batch preserves the phase before the next idle wrap");
                Expect((Read(Status) & OverflowIRQ) == 0, "Overflow stays clear one ns before the next idle wrap");
                RunFor(1);
                Equal(0, Read(Counter), "The next idle wrap reloads the count on time");
                Expect((Read(Status) & OverflowIRQ) != 0, "The next idle wrap sets the overflow flag on time");
            }

            public void CheckTriggerRoutes()
            {
                const ulong adc0Base = 0x40040000, adc1Base = 0x40041000;
                const ulong adc0Clock = 0x4007d100, adc1Clock = 0x4007d104;
                const ulong adcCommand = 8, adcConfig = 0x0c, adcSampleTime = 0x10, adcChannels = 0x2c;
                const long adcResult = 0x4c;
                const ulong tmuClock = 0x4007d120, tmu = 0x40048000, cimControl = 0x4007b000;
                const ulong channelSoftwareValue = Status + 0x24;
                const ulong timer0 = 0x40049000, timer5 = 0x4004e000;
                const ulong timer0Clock = TimerClock - 4, timer5Clock = 0x4007d138;
                const ulong timer0Compare = timer0 + 0x88;
                const uint reloaded = 1u << 12;
                var adc0 = (YuntuADC)machine["sysbus.adc0"];
                var adc1 = (YuntuADC)machine["sysbus.adc1"];

                Write(adc0Clock, 0x201);
                Write(adc1Clock, 0x201);
                Write(tmuClock, 1);
                Write(TimerClock, 1);
                Write(tmu + 0x0c, 25);
                Write(tmu + 0x10, 24);
                Write(cimControl, 0x50001);
                Write(adc0Base + adcSampleTime, 12);
                Write(adc1Base + adcSampleTime, 12);
                Write(adc0Base + adcConfig, 0x800);
                Write(adc1Base + adcConfig, 0x800);
                bus.WriteByte(adc0Base + adcChannels, 3);
                bus.WriteByte(adc1Base + adcChannels, 4);
                adc0.SetSample(3, 0x789);
                adc1.SetSample(4, 0x456);
                Write(adc0Base + adcCommand, 5);
                Write(adc1Base + adcCommand, 5);
                Write(Modulus, 15);
                Write(Midpoint, 6);
                Write(Channel6, 0x81);
                Write(Channel6 + 4, 2);
                Write(Channel6 + 8, 4);
                Write(TriggerEnable, 0x170007);
                Write(Control, 0x2f01);

                RunFor(3_990);
                Equal(3, Read(Counter), "counter is one tick before VAL1");
                Expect(!timer.ExtTrigger.IsSet && !timer.InitTrigger.IsSet, "both trigger outputs stay low before VAL1");
                Equal(5, Read(adc0Base + adcCommand), "ADC0 is armed before the trigger");
                RunFor(10);
                Equal(4, Read(Counter), "counter reaches VAL1");
                Expect(timer.ExtTrigger.IsSet && !timer.InitTrigger.IsSet && !timer.IRQ.IsSet,
                    "VAL1 drives TMU source 25 with the timer IRQ disabled");
                RunFor(490);
                Expect(timer.ExtTrigger.IsSet, "VAL1 pulse stays high before 24 fast-bus cycles");
                RunFor(20);
                Expect(!timer.ExtTrigger.IsSet, "VAL1 pulse ends after 24 fast-bus cycles despite the prescaler");
                RunFor(1_510);
                Equal(6, Read(Counter), "counter reaches MID");
                Expect(timer.ExtTrigger.IsSet, "MID emits its own trigger pulse");
                Equal(0x30789, adc0.ReadDoubleWord(adcResult), "VAL1 triggers sampling of ADC0 channel 3");
                RunFor(9_000);
                Equal(15, Read(Counter), "counter reaches MOD one tick before overflow");
                Expect(timer.ExtTrigger.IsSet && !timer.InitTrigger.IsSet, "MOD emits EXT_TRIG before INIT_TRIG");
                Equal(0, Read(Status) & OverflowIRQ, "overflow remains clear at MOD");
                RunFor(1_000);
                Equal(0, Read(Counter), "counter wraps to its initial value");
                Expect(!timer.ExtTrigger.IsSet && timer.InitTrigger.IsSet, "INIT drives TMU source 24 at the wrap");
                Equal(OverflowIRQ, Read(Status) & OverflowIRQ, "wrap latches overflow");
                RunFor(2_000);
                Equal(0x40456, adc1.ReadDoubleWord(adcResult), "INIT triggers sampling of ADC1 channel 4");
                Expect(!timer.InitTrigger.IsSet && !timer.IRQ.IsSet, "INIT pulse falls with the timer IRQ disabled");

                Write(TriggerEnable, 0x170610);
                Expect(timer.ExtTrigger.IsSet, "channel 6 PWM source follows VAL0");
                RunFor(2_000);
                Equal(4, Read(Counter), "counter reaches VAL1 in PWM mode");
                Expect(!timer.ExtTrigger.IsSet, "channel 6 PWM source falls at VAL1");
                Write(Channel6, 0x101);
                Expect(timer.ExtTrigger.IsSet, "inverted PWM source holds the opposite level");
                Write(Channel6, 0x201);
                Expect(!timer.ExtTrigger.IsSet, "software PWM starts at the current CHSWV level");
                Write(channelSoftwareValue, Even);
                Expect(timer.ExtTrigger.IsSet, "software PWM follows a high CHSWV");
                Write(TimerClock, 0);
                Expect(!timer.ExtTrigger.IsSet && !timer.InitTrigger.IsSet, "clock gate lowers both trigger outputs");
                Write(TimerClock, 1);
                Expect(timer.ExtTrigger.IsSet, "clock release restores the software PWM level");
                Equal(4, Read(Counter), "clock release retains the counter phase");

                Write(TriggerEnable, 0x171002);
                RunFor(2_000);
                Equal(6, Read(Counter), "the first selected MID match occurs");
                Expect(!timer.ExtTrigger.IsSet, "TFRQ skips the first selected match");
                RunFor(16_000);
                Equal(6, Read(Counter), "the second selected MID match occurs one period later");
                Expect(timer.ExtTrigger.IsSet, "TFRQ emits on the second selected match");

                Write(timer0Clock, 1);
                Write(timer5Clock, 1);
                Write(tmu + 0x28, 72);
                Write(timer0 + 0x34, 63);
                Write(timer0 + 0x80, 0x10000001);
                Write(timer0Compare, 32);
                Write(timer0 + 0x10, 0x2f01);
                Write(timer0 + 0x14, 0x200e1);
                Write(timer0Compare, 16);
                Write(timer5 + 0x34, 31);
                Write(timer5 + 0x18, 4);
                Write(timer5 + 0x10, 0x2f01);
                RunFor(30_000);
                Equal(32, Read(timer0Compare), "eTMR0 keeps the previous compare before the eTMR5 MOD trigger");
                Equal(30, Read(timer0 + 8), "eTMR0 counts independently before the trigger");
                RunFor(1_020);
                Equal(16, Read(timer0Compare), "eTMR5 MOD via TMU source 72 commits the eTMR0 compare");
                Equal(0, Read(timer0 + 8), "hardware trigger resets the receiving eTMR0 counter");
                Equal(reloaded, Read(timer0) & reloaded, "hardware trigger sets the eTMR0 reload flag");
            }

            public void CheckSimultaneousExpiry()
            {
                const ulong timer0Clock = TimerClock - 4, timer0 = 0x40049000;
                const uint reset = 3, enable = 1, external = 0x11, microsecondTick = 0x2f01;
                var source = (YuntuEnhancedTimer)machine["sysbus.etmr0"];
                uint edges = 0;
                // eTMR0 is registered first. Its MOD trigger can reconfigure eTMR1 before
                // the clock source delivers the other expiry already queued on that tick.
                source.ExtTrigger.AddStateChangedHook(Rearm);
                try
                {
                    Write(timer0Clock, enable);
                    Write(timer0 + 0x34, 1);
                    Write(timer0 + 0x18, 4);
                    Write(timer0 + 0x10, microsecondTick);
                    Write(TimerClock, enable);
                    Write(Modulus, 0);
                    Write(Control, microsecondTick);
                    RunFor(1_000);
                    Equal(1, edges, "the first eTMR0 MOD resets eTMR1");
                    Equal(0, Read(Status) & OverflowIRQ, "the queued old wrap cannot set overflow after reset");
                    Equal(0, Read(Counter), "the restarted count begins at zero");
                    RunFor(1_000);
                    Equal(1, Read(Counter), "the new counter ticks at its own deadline");
                    Write(TimerClock, reset);
                    Write(TimerClock, enable);
                    Write(Modulus, 2);
                    Write(Midpoint, 1);
                    Write(TriggerEnable, 0x2f0006); // MID and MOD, each 48 bus cycles wide.
                    Write(Control, external);
                    timer.ClockInputEdge();
                    Expect(timer.ExtTrigger.IsSet, "the external MID edge starts the first pulse");
                    RunFor(1_000);
                    Equal(2, edges, "the second eTMR0 MOD clocks eTMR1");
                    Equal(2, Read(Counter), "the new external edge reaches MOD");
                    Expect(timer.ExtTrigger.IsSet, "the old pulse expiry cannot truncate the new MOD pulse");
                    RunFor(999);
                    Expect(timer.ExtTrigger.IsSet, "the retriggered pulse lasts a full microsecond");
                    RunFor(1);
                    Expect(!timer.ExtTrigger.IsSet, "the retriggered pulse falls on its own deadline");
                }
                finally
                {
                    source.ExtTrigger.RemoveStateChangedHook(Rearm);
                    Write(timer0Clock, reset);
                    Write(TimerClock, reset);
                }

                void Rearm(bool high)
                {
                    if(!high) return;
                    if(++edges == 1)
                    {
                        Write(TimerClock, reset);
                        Write(TimerClock, enable);
                        Write(Modulus, 7);
                        Write(Control, microsecondTick);
                    }
                    else
                    {
                        Expect(timer.ExtTrigger.IsSet, "the first pulse is still high at the new edge");
                        timer.ClockInputEdge();
                    }
                }
            }

            public void CheckTriggerPulseTiming()
            {
                const ulong tmuClock = 0x4007d120, tmuSelection = 0x40048004;
                var tmu = (YuntuTriggerMux)machine["sysbus.tmu"];
                var init = tmu.Connections[4];
                var match = tmu.Connections[5];
                Write(tmuClock, 1);
                Write(tmuSelection, 24 | (25 << 8)); // Route eTMR1 INIT_TRIG and EXT_TRIG to TMU_OUT0 and 1.
                Write(SystemClock, 3); // SIRC, 12 MHz.
                Write(ClockDividers, 0x00060400); // CORE /7, FAST /5.
                Write(TimerClock, 1);
                Write(Modulus, 3);
                Write(Midpoint, 1); // MID match after one counter tick.
                Write(TriggerEnable, 0x20003); // Width of three bus cycles, INIT and MID matches.
                Write(Control, 0x201); // Counter prescaler /3.

                RunFor(8750);
                Expect(match.IsSet && !init.IsSet, "MID match drives EXT_TRIG through the TMU");
                RunFor(8749);
                Expect(match.IsSet, "EXT_TRIG stays high before the third fast-bus cycle");
                RunFor(1);
                Expect(!match.IsSet, "EXT_TRIG falls after exactly three fast-bus cycles");
                RunFor(17_500);
                Expect(init.IsSet, "Counter wrap drives INIT_TRIG through the TMU");
                RunFor(8749);
                Expect(init.IsSet, "INIT_TRIG stays high before the third fast-bus cycle");
                RunFor(1);
                Expect(!init.IsSet && match.IsSet, "INIT_TRIG falls as the next MID match drives EXT_TRIG");
                Write(TimerClock, 0);
                RunFor(9000);
                Write(TimerClock, 1);
                Expect(!init.IsSet && !match.IsSet, "The clock gate cancels the pulse in progress");

                Write(TimerClock, 3);
                Write(TimerClock, 1);
                Write(Modulus, 7);
                Write(Midpoint, 1);
                Write(TriggerEnable, 0x10002); // Width of two bus cycles.
                Write(Control, 1);

                RunFor(2917);
                Expect(match.IsSet, "EXT_TRIG asserts on the rounded deadline of the first bus cycle");
                RunFor(5832);
                Expect(match.IsSet, "EXT_TRIG stays high one ns before the third bus cycle");
                RunFor(1);
                Expect(!match.IsSet, "EXT_TRIG preserves the fraction left by the rising edge");

                RunFor(17_500); // The next MID match, after the ninth bus cycle.
                Expect(match.IsSet, "The next period has its own trigger pulse");
                RunFor(3200); // One completed bus cycle and part of the next cycle.
                Write(ClockDividers, 0x00060200); // CORE /7, FAST /3.
                RunFor(1749);
                Expect(match.IsSet, "The pulse is still high before the remaining bus cycle finishes");
                RunFor(1);
                Expect(!match.IsSet, "EXT_TRIG falls one bus cycle after the divider change");
            }

            public void CheckFractionalPLLTriggerPulse()
            {
                const ulong tmuClock = 0x4007d120, tmuSelection = 0x40048004;
                const ulong clockStatus = SystemClock + 8, pinMuxB6 = 0x40013018, gpioBInput = 0x40011110;
                const uint pllActiveAndLocked = 0x21, pllStatusMask = 0x23, pb6 = 1u << 6;
                const uint tmuOutputAlt = 7u << 8, midpointTrigger = 2;
                var tmu = (YuntuTriggerMux)machine["sysbus.tmu"];
                var match = tmu.Connections[5];

                Write(TimerClock, 3);
                Write(ClockDividers, 2); // CORE /1, FAST /1, SLOW /3.
                // FIRC 96 MHz * 25 / (2 * 11) gives 1,200,000,000/11 Hz at FAST_BUS_CLK.
                Write(PLLControl, 0x00180a11);
                Write(SystemClock, 1);
                RunFor(600_000);
                Equal(pllActiveAndLocked, Read(clockStatus) & pllStatusMask, "fractional PLL is locked and drives FAST_BUS_CLK");

                Write(tmuClock, 1);
                Write(tmuSelection, 25u << 8); // eTMR1 EXT_TRIG on TMU_OUT1, bonded to PB6 ALT7.
                Write(pinMuxB6, tmuOutputAlt);
                Write(TimerClock, 1);
                Write(Modulus, 7);
                Write(Midpoint, 1);
                Write(TriggerEnable, midpointTrigger); // A pulse one bus cycle wide.
                Write(Control, 1);

                RunFor(9);
                CheckLevel(false, "the midpoint trigger is pending at 9 ns");
                RunFor(1);
                CheckLevel(true, "the midpoint trigger rises at 10 ns");
                RunFor(8);
                CheckLevel(true, "the trigger remains asserted at 18 ns");
                RunFor(1);
                CheckLevel(false, "the trigger falls at 19 ns using the whole cycle already elapsed at the rising edge");

                void CheckLevel(bool high, string description)
                {
                    Expect(match.IsSet == high, description + " through the TMU");
                    Equal(high ? pb6 : 0, Read(gpioBInput) & pb6, description + " on PB6");
                }
            }

            private void CheckFaultRearm(YuntuGPIO portC)
            {
                const uint faultFlag = 1u << 8, faultInput = 1u << 16;
                const ulong ioStatus = Status + 4;
                // Register the competing callback before eTMR creates its two fault timers.
                var change = new LimitTimer(machine.ClockSource, 48_000_000, timer, "fault input change",
                    limit: 48, workMode: WorkMode.OneShot, eventEnabled: true);
                void Pulse()
                {
                    portC.OnGPIO(8, true);
                    portC.OnGPIO(8, false);
                }
                void Gate() => Write(TimerClock, 0);

                change.LimitReached += Gate;
                Write(Fault, 0x680e0001); // Synchronous FLT0, 48 bus cycles, automatic recovery.
                change.Enabled = true;
                portC.OnGPIO(8, true);
                RunFor(1_000);
                Expect(Read(TimerClock) == 0 && !timer.FaultIRQ.IsSet, "a queued filter cannot assert FLT0 with the bus stopped");
                Write(TimerClock, 1);
                RunFor(999);
                Equal(0, Read(ioStatus) & faultInput, "FLT0 waits for a full new filter window");
                Equal(0, Read(Status) & faultFlag, "no early FLT0 flag after restarting the clock");
                RunFor(1);
                Expect(timer.FaultIRQ.IsSet, "FLT0 asserts after 48 active cycles");
                portC.OnGPIO(8, false);
                Write(Fault, 0x2e0001); // Two-cycle stretch, no qualification delay.
                change.LimitReached -= Gate;
                change.LimitReached += Pulse;
                change.Limit = 2;
                change.ResetValue();
                change.Enabled = true;
                Pulse();
                RunFor(42);
                Expect(timer.FaultIRQ.IsSet, "a queued stretch expiry cannot clear the new pulse");
                RunFor(41);
                Expect(timer.FaultIRQ.IsSet, "the replacement pulse lasts two full bus cycles");
                RunFor(1);
                Expect(!timer.FaultIRQ.IsSet, "the replacement stretch expires at its own deadline");
                Write(Fault, 0);
            }

            public void CheckFilterClockPhase()
            {
                var quadrature = (YuntuEnhancedTimer)machine["sysbus.etmr2"];
                var portC = Port('c');
                var portE = Port('e');
                Write(TimerClock, 1);
                Write(Timer2Clock, 1);
                Write(PinMuxC8, 0x300);
                Write(PinMuxE5, 0x300);
                Write(InterruptEnable, 0x100);
                CheckFaultRearm(portC);
                Write(Fault, 0x680e0001);
                Write(Timer2Quadrature, 0x68000001);
                portC.OnGPIO(8, true);
                portE.OnGPIO(5, true);
                RunFor(217);
                Write(ClockDividers, 0x10000);
                RunFor(782);
                Equal(0, quadrature.ReadDoubleWord(0xc), "Quadrature input remains unqualified until its deadline");
                Expect(!timer.FaultIRQ.IsSet, "Fault is still unqualified one ns before the edge");
                RunFor(1);
                Equal(1, quadrature.ReadDoubleWord(0xc), "Quadrature input qualifies at the rescaled deadline");
                Expect(timer.FaultIRQ.IsSet, "Fault qualifies at the same deadline");

                portC.OnGPIO(8, false);
                Write(Fault, 0x2e0001);
                Expect(!timer.FaultIRQ.IsSet, "Reconfiguring clears the previous fault");
                portC.OnGPIO(8, true);
                portC.OnGPIO(8, false);
                RunFor(13);
                Expect(timer.FaultIRQ.IsSet, "Fault stretches after the input returns low");
                Write(TimerClock, 0);
                RunFor(10_000);
                Expect(timer.FaultIRQ.IsSet, "Gating preserves the stretched interval");
                Write(TimerClock, 1);
                RunFor(28);
                Expect(timer.FaultIRQ.IsSet, "Fault remains asserted one ns before stretched expiry");
                RunFor(1);
                Expect(!timer.FaultIRQ.IsSet, "Fault clears at its resumed fractional deadline");

                CheckQuadratureBusDivision(quadrature, portE);
                CheckCaptureBusDivision();
                CheckFaultBusDivision(portC);
                CheckInputPadPulls(quadrature, portC, portE);
            }

            private void CheckInputPadPulls(YuntuEnhancedTimer quadrature, YuntuGPIO portC, YuntuGPIO portE)
            {
                const uint timerFunction = 3 << 8, gpioFunction = 1 << 8, pullUp = 3;
                const long position = 0xc;
                Write(TimerClock, 3);
                Write(Timer2Clock, 3);
                Write(PinMuxC8, timerFunction);
                Write(PinMuxE5, timerFunction);
                portC.ReleaseExternalInput(8);
                portE.ReleaseExternalInput(5);
                portE.OnGPIO(4, false);
                Write(TimerClock, 1);
                Write(Timer2Clock, 1);
                Write(InterruptEnable, 0x100);
                Write(Fault, 0x0e0001); // Active-high fault input 0, without filtering.
                Write(Timer2Quadrature, 1); // Unfiltered A/B phases.

                Expect(!timer.FaultIRQ.IsSet, "PC8 has no fault before enabling the pull-up");
                Write(PinMuxC8, timerFunction | pullUp);
                Expect(timer.FaultIRQ.IsSet, "the PC8 pull-up asserts eTMR1 fault 0");
                portC.OnGPIO(8, false);
                Expect(!timer.FaultIRQ.IsSet, "an external low overrides the fault pull-up");
                portC.ReleaseExternalInput(8);
                Expect(timer.FaultIRQ.IsSet, "releasing PC8 restores the fault pull-up");
                Write(PinMuxC8, gpioFunction | pullUp);
                Expect(!timer.FaultIRQ.IsSet, "remuxing disconnects fault 0 while the pad stays high");

                Equal(0, quadrature.ReadDoubleWord(position), "PE5 has no phase A edge before enabling the pull-up");
                Write(PinMuxE5, timerFunction | pullUp);
                Equal(1, quadrature.ReadDoubleWord(position), "the PE5 pull-up advances eTMR2 quadrature with phase B low");
                portE.OnGPIO(5, false);
                Equal(0, quadrature.ReadDoubleWord(position), "an external low overrides the phase A pull-up");
                portE.ReleaseExternalInput(5);
                Equal(1, quadrature.ReadDoubleWord(position), "releasing PE5 restores the phase A pull-up");
                Write(PinMuxE5, gpioFunction | pullUp);
                Equal(0, quadrature.ReadDoubleWord(position), "remuxing disconnects phase A while the pad stays high");
            }

            private void CheckFaultBusDivision(YuntuGPIO portC)
            {
                Write(TimerClock, 3);
                portC.OnGPIO(8, false);
                Write(SystemClock, 3); // SIRC, 12 MHz.
                Write(ClockDividers, 0x00060400); // CORE /7, FAST /5.
                Write(TimerClock, 1);
                Write(PinMuxA12, 0x200);
                Write(Channel6, 1);
                Write(Channel6 + 8, ushort.MaxValue);
                Write(Control, 0x201); // Counter prescaler /3.
                Write(InterruptEnable, 0x100);
                Write(Fault, 0xff0e0001); // 225 fast-bus cycles, immediate recovery and flag clearing.

                portC.OnGPIO(8, true);
                RunFor(656_249);
                Expect(!timer.FaultIRQ.IsSet && portA.IsDrivingHigh(12), "The PWM stays high before fault qualification");
                RunFor(1);
                Expect(timer.FaultIRQ.IsSet && !portA.IsDrivingHigh(12), "The fault IRQ and PWM respond at the 225th bus cycle");

                portC.OnGPIO(8, false);
                RunFor(29_500); // Ten complete bus cycles before the divider changes.
                Write(ClockDividers, 0x00060200); // CORE /7, FAST /3.
                RunFor(376_249);
                Expect(timer.FaultIRQ.IsSet && !portA.IsDrivingHigh(12), "Recovery waits for the last cycle at the new divider");
                RunFor(1);
                Expect(!timer.FaultIRQ.IsSet && portA.IsDrivingHigh(12), "Recovery preserves the ten completed bus cycles");

                portC.OnGPIO(8, true);
                RunFor(20_000);
                Write(TimerClock, 0);
                RunFor(400_000);
                Write(TimerClock, 1);
                RunFor(393_749);
                Expect(!timer.FaultIRQ.IsSet, "A synchronous fault starts a new qualification window after gating");
                RunFor(1);
                Expect(timer.FaultIRQ.IsSet, "The full qualification window elapses after reopening the gate");

                portC.OnGPIO(8, false);
                Write(Fault, 0x112e0001); // One filter cycle and two cycles of minimum fault duration.
                Write(ClockDividers, 0x00060400);
                RunFor(2917);
                Expect(!timer.FaultIRQ.IsSet, "The previous fault has cleared");
                portC.OnGPIO(8, true);
                RunFor(2917);
                Expect(timer.FaultIRQ.IsSet, "The first rounded bus edge qualifies the assertion");
                portC.OnGPIO(8, false);
                RunFor(5832);
                Expect(timer.FaultIRQ.IsSet && !portA.IsDrivingHigh(12), "The minimum pulse is still active at 8749 ns");
                RunFor(1);
                Expect(!timer.FaultIRQ.IsSet && portA.IsDrivingHigh(12), "The stretch expires on the third bus cycle at 8750 ns");

                Write(Fault, 0x2e0001); // Stretch with no input filter.
                portC.OnGPIO(8, true);
                portC.OnGPIO(8, false);
                RunFor(3200); // One complete bus cycle and part of the next one.
                Write(TimerClock, 0);
                Write(ClockDividers, 0x00060200);
                RunFor(10_000);
                Expect(timer.FaultIRQ.IsSet, "A pending synchronous stretch holds the IRQ with the clock gated");
                Write(TimerClock, 1);
                RunFor(1749);
                Expect(timer.FaultIRQ.IsSet, "Stretch is pending until the last cycle at the new divider");
                RunFor(1);
                Expect(!timer.FaultIRQ.IsSet && portA.IsDrivingHigh(12), "Recovery resumes with the remaining bus cycle");
            }

            private void CheckQuadratureBusDivision(YuntuEnhancedTimer quadrature, YuntuGPIO portE)
            {
                const long position = 0xc, phaseStatus = 4;
                const uint phaseA = 1u << 24, phaseB = 1u << 25;
                Write(Timer2Clock, 3);
                portE.OnGPIO(5, false);
                portE.OnGPIO(4, false);
                Write(SystemClock, 3); // SIRC, 12 MHz.
                Write(ClockDividers, 0x00060400); // CORE /7, FAST /5.
                Write(Timer2Clock, 1);
                Write(PinMuxE5, 0x300);
                Write(0x40016010, 0x300); // PE4, eTMR2 phase B.
                Write(Timer2Quadrature, 0xff000001); // 15 samples separated by 15 fast-bus cycles.

                portE.OnGPIO(5, true);
                RunFor(656_249);
                Equal(0, quadrature.ReadDoubleWord(position), "A has not passed 225 bus cycles");
                RunFor(1);
                Equal(1, quadrature.ReadDoubleWord(position), "A qualifies after exactly 7875 SIRC cycles");
                Equal(phaseA, quadrature.ReadDoubleWord(phaseStatus) & (phaseA | phaseB), "the qualified A level is visible");

                portE.OnGPIO(4, true);
                RunFor(123_456);
                Write(Timer2Clock, 0);
                RunFor(1_000_000);
                Equal(phaseA, quadrature.ReadDoubleWord(phaseStatus) & (phaseA | phaseB), "the clock gate freezes the already qualified levels");
                Write(Timer2Clock, 1);
                RunFor(532_793);
                Equal(1, quadrature.ReadDoubleWord(position), "B is pending one ns before its resumed deadline");
                RunFor(1);
                Equal(2, quadrature.ReadDoubleWord(position), "B qualifies after the remaining active SIRC cycles");

                portE.OnGPIO(5, false);
                RunFor(29_500); // Ten fast-bus cycles plus part of the next one.
                Write(ClockDividers, 0x00060200); // CORE /7, FAST /3.
                RunFor(376_249);
                Equal(2, quadrature.ReadDoubleWord(position), "the change of divider preserves the ten completed bus cycles");
                RunFor(1);
                Equal(3, quadrature.ReadDoubleWord(position), "A qualifies after 215 bus cycles with the new divider");

                portE.OnGPIO(5, true);
                RunFor(2_000);
                Write(Timer2Clock, 0);
                portE.OnGPIO(5, false);
                Write(Timer2Clock, 1);
                RunFor(400_000);
                Equal(3, quadrature.ReadDoubleWord(position), "a candidate that returns low during the gate never counts");
            }

            private void CheckCaptureBusDivision()
            {
                const ulong captureValue = Status + 0x94, channelControl = Status + 0x80;
                const ulong pinMuxB2 = 0x40013008, timerExternalClockSelect = 0x4007b018;
                const uint bothEdgesWithFilter = 0x03ff0003, externalClockEnabled = 0x11;
                var portB = Port('b');
                Write(TimerClock, 3);
                Write(ClockDividers, 0x00060400); // CORE /7, FAST /5, with SIRC at 12 MHz.
                Write(TimerClock, 1);
                Write(timerExternalClockSelect, 0); // TCLK_IN0.
                Write(PinMuxB1, 0x400);
                Write(pinMuxB2, 0x200);
                Write(channelControl, bothEdgesWithFilter);
                Write(InterruptEnable, 1);
                Write(Control, externalClockEnabled);

                void Tick(uint count)
                {
                    for(var i = 0u; i < count; i++)
                    {
                        portB.OnGPIO(1, true);
                        portB.OnGPIO(1, false);
                    }
                }
                bool Interrupt() => timer.Connections[0].IsSet;

                Tick(3);
                portB.OnGPIO(2, true);
                RunFor(656_249);
                Expect(!Interrupt() && Read(captureValue) == 0, "capture stays pending before the 225th divided bus cycle");
                RunFor(1);
                Expect(Interrupt() && Read(captureValue) == 3, "the input latches the external count at exactly 656250 ns");

                Write(Status, 1);
                Tick(4);
                portB.OnGPIO(2, false);
                RunFor(29_500); // Ten complete bus cycles before the divider changes.
                Write(ClockDividers, 0x00060200); // CORE /7, FAST /3.
                RunFor(376_249);
                Expect(!Interrupt() && Read(captureValue) == 3, "the falling edge remains pending until 215 bus cycles at the new divider");
                RunFor(1);
                Expect(Interrupt() && Read(captureValue) == 7, "the falling edge latches the current external count at its new deadline");

                Write(Status, 1);
                Tick(2);
                portB.OnGPIO(2, true);
                RunFor(2000);
                Write(TimerClock, 0);
                RunFor(400_000);
                Write(TimerClock, 1);
                RunFor(400_000);
                Expect(!Interrupt() && Read(captureValue) == 7, "stopping the clock discards the capture filter's unfinished candidate");

                portB.OnGPIO(2, false);
                RunFor(393_749);
                Expect(!Interrupt(), "the first fresh capture after gating starts a complete filter window");
                RunFor(1);
                Expect(Interrupt() && Read(captureValue) == 9, "a fresh edge captures after reopening the gate");
            }

            public void CheckDithering(string backlight)
            {
                var portB = Port('b');
                void Pulse(int count = 1)
                {
                    for(var i = 0; i < count; i++)
                    {
                        portB.OnGPIO(1, true);
                        portB.OnGPIO(1, false);
                    }
                }

                void StartDitherMode(uint mode)
                {
                    StopAndClearCounter();
                    Write(Control, 0x11 | (mode << 2));
                }

                void CheckCycle(uint period, uint fallingEdge)
                {
                    Write(Status, OverflowIRQ);
                    uint observedEdge = 0;
                    for(var tick = Read(Counter) + 1; tick < 12; tick++)
                    {
                        var wasHigh = portA.IsDrivingHigh(12);
                        Pulse();
                        var high = portA.IsDrivingHigh(12);
                        Expect(timer.ExtTrigger.IsSet == high, "Dithered trigger follows the PWM level");
                        if(wasHigh && !high)
                        {
                            Equal(0, observedEdge, "One falling edge per dithered period");
                            observedEdge = tick;
                        }
                        if(Read(Counter) == 0)
                        {
                            Equal(OverflowIRQ, Read(Status) & OverflowIRQ, "Dithered overflow occurs on wrap");
                            Equal(period, tick, "Dithered period");
                            Equal(fallingEdge, observedEdge, "Dithered compare");
                            return;
                        }
                        Equal(0, Read(Status) & OverflowIRQ, "Dithered overflow is clear before wrap");
                    }
                    throw new RecoverableException("Dithered cycle did not wrap within the expected counter range");
                }

                Write(TimerClock, 1);
                Write(PinMuxB1, 0x400);
                Write(PinMuxA12, 0x200);
                Write(Modulus, 7);
                Write(ModulusDither, 0x200); // Two additional ticks in PWM period dither mode.
                foreach(var channelMode in new[] { 2u, 0x01000003u }) // Compare, then rising-edge capture.
                {
                    Write(Channel6, channelMode);
                    StartDitherMode(1);
                    Write(Status, OverflowIRQ);
                    Pulse(7);
                    Equal(7, Read(Counter), "Compare/capture reaches configured MOD without PWM dithering");
                    Equal(0, Read(Status) & OverflowIRQ, "Compare/capture has not wrapped at MOD");
                    Pulse();
                    Equal(0, Read(Counter), "Compare/capture wraps after configured MOD");
                    Equal(OverflowIRQ, Read(Status) & OverflowIRQ, "Compare/capture sets overflow on the eighth clock");
                }

                Write(Channel7, 2); // Compare shares the counter with channel 6 PWM.
                Write(Channel6, 1);
                StartDitherMode(1);
                Write(Status, OverflowIRQ);
                Pulse(9);
                Equal(9, Read(Counter), "PWM extends the shared period with compare also enabled");
                Equal(0, Read(Status) & OverflowIRQ, "The shared dithered period has not wrapped at its last count");
                Pulse();
                Equal(0, Read(Counter), "The shared dithered period wraps on the tenth clock");
                Equal(OverflowIRQ, Read(Status) & OverflowIRQ, "The shared dithered period sets overflow");
                Write(Channel7, 0);

                Write(ModulusDither, 0x110);
                Write(Channel6, 1);
                Write(Channel6 + 4, 1);
                Write(Channel6 + 8, 3);
                Write(CompareDither, 0x108);
                Write(TriggerEnable, 0x610);
                StartDitherMode(3);
                for(var i = 0u; i < 32; i++)
                {
                    CheckCycle(9 + i % 2, i % 4 == 3 ? 5u : 4u);
                }
                Equal(7, Read(Modulus), "Dithered periods preserve the configured modulus");
                Equal(3, Read(Channel6 + 8), "Dithered edges preserve the configured compare");

                StartDitherMode(1);
                for(var i = 0u; i < 4; i++)
                {
                    CheckCycle(9 + i % 2, 3);
                }
                StartDitherMode(2);
                for(var i = 0; i < 4; i++)
                {
                    CheckCycle(8, i == 3 ? 5u : 4u);
                }
                StartDitherMode(0);
                for(var i = 0; i < 4; i++)
                {
                    CheckCycle(8, 3);
                }

                Write(ModulusDither, 0x103);
                Write(CompareDither, 0x105);
                StartDitherMode(3);
                for(var i = 1; i <= 32; i++)
                {
                    var longerPeriod = i == 11 || i == 22 || i == 32;
                    var laterEdge = i == 7 || i == 13 || i == 20 || i == 26 || i == 32;
                    CheckCycle(longerPeriod ? 10u : 9u, laterEdge ? 5u : 4u);
                }
                CheckCycle(9, 4);

                Write(ModulusDither, 0x110);
                Write(CompareDither, 0x108);
                StartDitherMode(3);
                Pulse(2);
                Write(ModulusDither, 0xffff82e0);
                Write(CompareDither, 0xffff82e0);
                Equal(0x200, Read(ModulusDither), "Modulus dither masks reserved positions");
                Equal(0x200, Read(CompareDither), "Compare dither masks reserved positions");
                CheckCycle(9, 4);
                CheckCycle(10, 5);

                Write(TriggerEnable, 4);
                StartDitherMode(1);
                Write(ModulusDither, 0x110);
                Pulse(8);
                Equal(8, Read(Counter), "One tick before the initial modulus trigger");
                Expect(!timer.ExtTrigger.IsSet, "Counter has not reached the active modulus");
                Pulse();
                Equal(9, Read(Counter), "Initial dithered modulus");
                Expect(timer.ExtTrigger.IsSet, "Modulus trigger rises at the active modulus");
                RunFor(1000);
                Expect(!timer.ExtTrigger.IsSet, "Modulus trigger pulse expires without further input clocks");
                Pulse();
                Equal(0, Read(Counter), "Counter wraps after the dithered modulus");
                Pulse(7);
                Equal(7, Read(Counter), "One tick before the updated modulus trigger");
                Expect(!timer.ExtTrigger.IsSet, "Updated cycle trigger remains low before the modulus");
                Pulse();
                Equal(8, Read(Counter), "Updated dithered modulus");
                Expect(timer.ExtTrigger.IsSet, "Modulus trigger follows the updated dithered period");

                Write(Control, 0);
                Write(TriggerEnable, 0);
                Write(Modulus, 0xfffe);
                Write(ModulusDither, 0x7f00);
                Write(Counter, 0xfffe);
                Write(Control, 0x15);
                Pulse();
                Equal(0xffff, Read(Counter), "Dithered modulus saturates at the counter width");
                Pulse();
                Equal(0, Read(Counter), "Saturated modulus still wraps");

                ((YuntuBoardInputs)machine["sysbus.boardInputs"]).ConnectBacklight(backlight);
                Write(Control, 0);
                Write(Modulus, 7);
                Write(ModulusDither, 0x110);
                Write(CompareDither, 0x110);
                Write(Status, OverflowIRQ);
                Write(Control, 0x2f0d);
                Equal(85, timer.GetDuty(6), "Dithered duty in the first bus-clock period");
                CheckBrightness(85, backlight, "Initial dithered backlight value");
                RunFor(8900);
                Equal(8, Read(Counter), "First period before bus-clock wrap");
                Equal(0, Read(Status) & OverflowIRQ, "First bus-clock overflow is pending");
                RunFor(120);
                Equal(0, Read(Counter), "Bus-clock wrap starts the long period");
                Equal(OverflowIRQ, Read(Status) & OverflowIRQ, "First dithered bus-clock overflow");
                Equal(102, timer.GetDuty(6), "Dithered duty changes for the long period");
                CheckBrightness(102, backlight, "Long-period backlight value");
                Write(Status, OverflowIRQ);
                RunFor(9900);
                Equal(9, Read(Counter), "Long period before bus-clock wrap");
                Equal(0, Read(Status) & OverflowIRQ, "Second bus-clock overflow is pending");
                RunFor(120);
                Equal(0, Read(Counter), "Bus-clock wrap returns to the short period");
                Equal(OverflowIRQ, Read(Status) & OverflowIRQ, "Second dithered bus-clock overflow");
                Equal(85, timer.GetDuty(6), "Dithered duty returns to the short-period value");
                CheckBrightness(85, backlight, "Short-period backlight value");
            }

            public void CheckSoCPowerPin(string socketPath)
            {
                const ulong gpioClock = 0x4007d044, pinControlClock = 0x4007d048;
                const ulong pinMuxA11 = 0x4001202c, portAOutput = 0x40011000, portAOutputEnable = 0x40011014;
                const uint gpioMux = 1u << 8, powerPin = 1u << 11;
                using var receiver = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
                try
                {
                    receiver.Bind(new UnixDomainSocketEndPoint(socketPath));
                }
                catch(SocketException exception) when(exception.SocketErrorCode == SocketError.AccessDenied)
                {
                    throw new RecoverableException("PA11 power test cannot bind its Unix datagram socket: permission denied");
                }
                var payload = new byte[2];
                var boardInputs = (YuntuBoardInputs)machine["sysbus.boardInputs"];
                var rcu = (YuntuResetController)machine["sysbus.rcu"];
                DrivePowerHigh();
                boardInputs.ConnectSocPower(socketPath);
                ExpectEvent(1, "attaching the socket publishes the already high PA11 output");

                Write(portAOutput, powerPin);
                Expect(!receiver.Poll(0, SelectMode.SelectRead), "writing the same high level sends no duplicate event");
                Write(portAOutput, 0);
                ExpectEvent(0, "the first falling edge after attachment signals power off");

                Write(pinMuxA11, 0);
                Write(portAOutput, powerPin);
                Expect(!receiver.Poll(0, SelectMode.SelectRead), "the high GPIO latch sends no event while PA11 is outside GPIO mode");
                Write(pinMuxA11, gpioMux);
                ExpectEvent(1, "selecting GPIO exposes the retained high level");
                Write(pinMuxA11, 0);
                ExpectEvent(0, "deselecting GPIO removes the PA11 power signal");

                const uint powerOn = 1, resetPin = 1 << 1, software = 1 << 8;
                CheckReset("RESET_b", () => rcu.SetResetPin(false), resetPin);
                CheckReset("POR and RESET_b", () =>
                {
                    rcu.SetResetPin(false);
                    rcu.RequestPowerOnReset();
                }, powerOn | resetPin);
                CheckReset("POR", rcu.RequestPowerOnReset, powerOn);
                CheckReset("software reset", () => rcu.OnGPIO(0, true), software);

                void DrivePowerHigh()
                {
                    Write(gpioClock, 1);
                    Write(pinControlClock, 1);
                    Write(pinMuxA11, gpioMux);
                    Write(portAOutputEnable, powerPin);
                    Write(portAOutput, powerPin);
                }

                void CheckReset(string reason, Action request, uint expectedStatus)
                {
                    var pin = (expectedStatus & resetPin) != 0;
                    DrivePowerHigh();
                    ExpectEvent(1, $"PA11 rises before {reason}");
                    if((expectedStatus & powerOn) == 0) rcu.WriteDoubleWord(0, rcu.ReadDoubleWord(0));
                    request();
                    if(pin)
                    {
                        RunFor(100_000);
                        Expect(!receiver.Poll(0, SelectMode.SelectRead), $"No restart while {reason} holds RESET_b low");
                        rcu.SetResetPin(true);
                    }
                    RunFor(100_000);
                    Equal(expectedStatus, rcu.ReadDoubleWord(0), $"RSSR records {reason}");
                    Expect(!Port('a').IsDrivingHigh(11), $"{reason} releases PA11");
                    ExpectEvent(0, $"{reason} drops PA11 before restarting the SoC", more: true);
                    ExpectEvent(pin ? (byte)2 : (byte)3, $"{reason} restarts the SoC for the UCOM handshake");
                }

                void ExpectEvent(byte expected, string description, bool more = false)
                {
                    Expect(receiver.Poll(0, SelectMode.SelectRead), $"{description} and sends a datagram");
                    Equal(1, (ulong)receiver.Receive(payload), "the SoC power datagram contains one byte");
                    Equal(expected, payload[0], description);
                    if(!more) Expect(!receiver.Poll(0, SelectMode.SelectRead), $"{description} exactly once");
                }
            }

            private void SetUpPairedPWM(string backlight)
            {
                ((YuntuBoardInputs)machine["sysbus.boardInputs"]).ConnectBacklight(backlight);
                Write(PinMuxA12, 0x200);
                Write(PinMuxA13, 0x200);
                Write(TimerClock, 1);
                Write(Modulus, 15);
                Write(Channel6, 1);
                Write(Channel6 + 4, 4);
                Write(Channel6 + 8, 10);
                Write(Channel6 + 0x10, 24);
                Write(Channel7, 1);
                Write(Channel7 + 4, 6);
                Write(Channel7 + 8, 12);
                Write(Channel7 + 0x10, 36);
                Write(TriggerEnable, 0x610);
                Write(Control, ComplementaryPWM);
            }

            private void StopAndClearCounter()
            {
                Write(Control, 0);
                Write(Counter, 0);
            }

            private void CheckPair(uint counter, uint outputs, string description, bool? trigger = null)
            {
                Equal(counter, Read(Counter), $"{description} counter");
                Equal(outputs, PadOutputs, $"{description} PA12 and PA13");
                if(trigger.HasValue)
                {
                    Expect(trigger.Value == timer.ExtTrigger.IsSet, $"{description} trigger");
                }
            }

            private void CheckBeforeWrap(string description, bool highPad = false)
            {
                Equal(5999, Read(Counter), $"{description} counter");
                Expect(!timer.IRQ.IsSet, $"{description} IRQ is not yet asserted");
                if(highPad)
                {
                    Expect(portA.IsDrivingHigh(12), $"{description} PWM pad stays high");
                }
            }

            private void CheckWrap(string description)
            {
                Equal(0, Read(Counter), $"{description} counter reload");
                Expect(timer.IRQ.IsSet, $"{description} asserts IRQ");
            }

            private static void CheckBrightness(uint expected, string path, string description)
            {
                var brightness = File.ReadAllBytes(path);
                Equal(1, (uint)brightness.Length, $"{description} contains one byte");
                Equal(expected, brightness[0], description);
            }

            private YuntuGPIO Port(char letter) => (YuntuGPIO)machine[$"sysbus.gpio{letter}"];
            private uint PadOutputs => (portA.IsDrivingHigh(12) ? Even : 0) | (portA.IsDrivingHigh(13) ? Odd : 0);
            private uint Read(ulong address) => bus.ReadDoubleWord(address);
            private void Write(ulong address, uint value) => bus.WriteDoubleWord(address, value);

            private static void RunFor(ulong nanoseconds)
                => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(nanoseconds));

            private static void Equal(ulong expected, ulong actual, string description)
                => Expect(expected == actual, $"{description}: expected 0x{expected:x}, got 0x{actual:x}");

            private static void Expect(bool condition, string description)
            {
                if(!condition)
                {
                    throw new RecoverableException(description);
                }
            }

            private const ulong Status = 0x4004a000, Counter = Status + 8, Control = Status + 0x10;
            private const ulong TriggerEnable = Status + 0x18, InterruptEnable = Status + 0x1c;
            private const ulong Modulus = Status + 0x34, ModulusDither = Status + 0x38, Midpoint = Status + 0x3c;
            private const ulong Fault = Status + 0x4c;
            private const ulong Channel6 = Status + 0x200, Channel7 = Status + 0x240, Timer2Quadrature = 0x4004b040;
            private const ulong CompareDither = Channel6 + 0xc;
            private const ulong PinMuxA12 = 0x40012030, PinMuxA13 = 0x40012034, PinMuxB1 = 0x40013004;
            private const ulong PinMuxC8 = 0x40014020, PinMuxE5 = 0x40016014;
            private const ulong SystemClock = 0x4007c000, ClockDividers = 0x4007c004, PLLControl = 0x4007c020;
            private const ulong TimerClock = 0x4007d128, Timer2Clock = 0x4007d12c;
            private const uint Even = 1u << 6, Odd = 1u << 7, OverflowIRQ = 1u << 13, ComplementaryPWM = 0x08002f01;
            private readonly IMachine machine;
            private readonly IBusController bus;
            private readonly YuntuEnhancedTimer timer;
            private readonly YuntuGPIO portA;
        }
    }
}
