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
    public static class YuntuSCUTests
    {
        public static void CheckYuntuSysTickClockChanges(this IMachine machine)
            => Check(machine, fixture =>
            {
                fixture.CheckPLLLock();
                fixture.CheckClockChanges();
                fixture.CheckUnavailableFXOSC();
            }, "SysTick follows the SCU core clock");

        public static void CheckYuntuSysTickReload(this IMachine machine)
            => Check(machine, fixture => fixture.CheckReload(), "SysTick reload and pending exception verified");

        public static void CheckYuntuSysTickDebuggerCountFlag(this IMachine machine)
            => Check(machine, fixture => fixture.CheckDebuggerCountFlag(), "SysTick debugger reads preserve COUNTFLAG");

        public static void CheckYuntuPLLLockFromCPU(this IMachine machine)
            => Check(machine, fixture => fixture.CheckPLLLockFromCPU(), "PLL lock deadline follows the guest SCU write");

        public static void CheckYuntuSCUPLLLockStatusFromCPU(this IMachine machine)
            => Check(machine, fixture => fixture.CheckPLLLockStatusFromCPU(), "guest SCU STS reads follow the PLL lock deadline");

        public static void CheckYuntuSCUStatusMirror(this IMachine machine)
            => Check(machine, fixture =>
            {
                fixture.CheckStatusMirror();
                fixture.CheckControlRegisterMirrors();
            }, "SCU STS and DIVSTS share their live values with the mirror");

        public static void CheckYuntuIPCStoreMultiple(this IMachine machine)
            => Check(machine, fixture => fixture.CheckIPCStoreMultiple(), "guest STMIA changes two IPC clocks once and preserves the SPI4 gate fault");

        public static void CheckYuntuSCUStoreMultiple(this IMachine machine)
            => Check(machine, fixture => fixture.CheckPLLLockFromCPU(storeMultiple: true), "SCU CLKS and DIV share one guest instruction boundary");

        public static void CheckYuntuSysTickInterruptSwitch(this IMachine machine)
            => Check(machine, fixture => fixture.CheckInterruptSwitch(), "SysTick TICKINT and pending state verified by Thumb guest");

        public static void CheckYuntuSysTickGuestFirstInterrupt(this IMachine machine)
            => Check(machine, fixture => fixture.CheckGuestFirstInterrupt(), "SysTick first interrupt follows the guest enable store");

        public static void CheckYuntuSCUClockOutput(this IMachine machine)
            => Check(machine, fixture => fixture.CheckClockOutput(), "SCU clock output follows divider and pad mux");

        public static void CheckYuntuSCUFractionalPLLClockOutput(this IMachine machine)
            => Check(machine, fixture => fixture.CheckFractionalPLLClockOutput(), "SCU clock output preserves the fractional PLL rate");

        public static void CheckYuntuSysTickFractionalPeriods(this IMachine machine)
            => Check(machine, fixture => fixture.CheckFractionalPeriods(), "SysTick preserves its fractional clock phase");

        public static void CheckYuntuLowPowerClocks(this IMachine machine)
            => Check(machine, fixture => fixture.CheckLowPowerClocks(), "SCU retains the selected clocks in DeepSleep and Standby");

        public static void CheckYuntuSXOSCStartup(this IMachine machine)
            => Check(machine, fixture => fixture.CheckSXOSCStartup(), "SXOSC crystal startup and retention verified");

        public static void CheckYuntuFIRCStartup(this IMachine machine)
            => Check(machine, fixture => fixture.CheckFIRCStartup(), "FIRC startup, cancellation and retention verified");

        public static void CheckYuntuSIRCStartup(this IMachine machine)
            => Check(machine, fixture => fixture.CheckSIRCStartup(), "SIRC low-power startup and retention verified");

        public static void CheckYuntuFXOSCBypass(this IMachine machine)
            => Check(machine, fixture => fixture.CheckFXOSCBypass(), "FXOSC bypass uses the supplied external clock");

        public static void CheckYuntuFXOSCBypassInputChanges(this IMachine machine)
            => Check(machine, fixture =>
            {
                fixture.CheckFXOSCBypassInputChanges();
                fixture.CheckPLLRelockOnFXOSCBypassRateChange();
            }, "FXOSC bypass follows external clock loss and recovery");

        public static void CheckYuntuFXOSCGain(this IMachine machine)
            => Check(machine, fixture => fixture.CheckFXOSCGain(), "FXOSC crystal requires startup gain");

        public static void CheckYuntuFXOSCStartup(this IMachine machine)
            => Check(machine, fixture => fixture.CheckFXOSCStartup(), "FXOSC crystal startup, source selection and cancellation verified");

        public static void CheckYuntuCMUDividedClock(this IMachine machine)
            => Check(machine, fixture => fixture.CheckCMUDividedClock(), "CMU preserves slow bus and PLL dividers in cycle comparisons");

        public static void CheckYuntuCMUClockLoss(this IMachine machine)
            => Check(machine, fixture => fixture.CheckCMUClockLoss(), "CMU qualifies missing FXOSC edges over a reference window");

        public static void CheckYuntuCMUReferenceClockLoss(this IMachine machine)
            => Check(machine, fixture => fixture.CheckCMUReferenceClockLoss(), "CMU1 detects loss of its FXOSC reference while FIRC runs");

        private static void Check(IMachine machine, Action<ClockFixture> checks, string successMessage)
        {
            Environment.ExitCode = 1;
            checks(new ClockFixture(machine));
            Console.WriteLine(successMessage);
            Environment.ExitCode = 0;
        }

        private sealed class ClockFixture
        {
            public ClockFixture(IMachine machine)
            {
                this.machine = machine;
                bus = machine.SystemBus;
                cpu = (CortexM)machine["sysbus.cpu"];
                nvic = (YuntuNVIC)machine["sysbus.nvic"];
                systick = (YuntuSysTick)machine["sysbus.systick"];
                scu = (YuntuSystemClock)machine["sysbus.scu"];
                pcu = (YuntuPowerController)machine["sysbus.pcu"];
                gpiob = (YuntuGPIO)machine["sysbus.gpiob"];
                gpioe = (YuntuGPIO)machine["sysbus.gpioe"];
            }

            public void CheckIPCStoreMultiple()
            {
                const uint vectors = 0x20000000, entry = 0x20000100, handler = 0x20000300, observations = 0x20001000;
                const uint ipcBase = 0x4007d000, spi4 = 0x4002e000, spi5 = 0x4002f000;
                const int spi4Clock = 46, spi5Clock = 47;
                const uint spi4Gate = ipcBase + 4 * spi4Clock, spi5Gate = ipcBase + 4 * spi5Clock;
                const uint sircClockEnabled = 0x201, faultStatus = 0xe000ed28, unread = 0xa5;
                var ipc = (YuntuIPC)machine["sysbus.ipc"];
                Write(spi4Gate, sircClockEnabled);
                Write(spi5Gate, 0);
                Write(vectors, 0x20003000);
                Write(vectors + 4, entry | 1);
                Write(vectors + 12, handler | 1);
                for(var offset = 0u; offset < 28; offset += 4)
                {
                    Write(observations + offset, uint.MaxValue);
                }
                Write(observations + 28, 0);
                cpu.VectorTableOffset = vectors;
                cpu.PerformanceInMips = 100;
                cpu.AssembleBlock(entry, $@"
cpsid i
ldr r0, ={spi4Gate}
movs r1, #0
ldr r2, ={sircClockEnabled}
ldr r3, ={observations}
ldr r4, ={spi4}
ldr r6, ={spi5}
.rept 100
nop
.endr
stmia.w r0!, {{r1-r2}}
str r0, [r3]
movs r5, #1
str r5, [r6]
ldr r5, [r6]
str r5, [r3, #4]
movs r5, #{unread}
ldr.n r5, [r4]
str r5, [r3, #8]
mrs r5, ipsr
str r5, [r3, #12]
b .
");
                cpu.AssembleBlock(handler, $@"
ldr r0, ={observations}
mrs r1, ipsr
str r1, [r0, #16]
ldr r2, ={faultStatus}
ldr r1, [r2]
str r1, [r0, #20]
ldr r1, [r2, #16]
str r1, [r0, #24]
ldr r1, [r0, #28]
adds r1, #1
str r1, [r0, #28]
ldr r1, [sp, #24]
adds r1, #2
str r1, [sp, #24]
bx lr
");

                var writes = new List<(long Offset, uint Value)>();
                var updates = new List<(int Clock, uint Control, ulong Time)>();
                ulong? start = null;
                void RecordEntry(ICpuSupportingGdb _, ulong address)
                {
                    cpu.SyncTime();
                    start = machine.ClockSource.CurrentValue.Ticks;
                }
                uint RecordWrite(uint value, long offset)
                {
                    writes.Add((offset, value));
                    return value;
                }
                void RecordUpdate(int clock) => updates.Add((clock, ipc.ReadDoubleWord(4 * clock), machine.ClockSource.CurrentValue.Ticks));
                ipc.Connect(spi4Clock, () => RecordUpdate(spi4Clock));
                ipc.Connect(spi5Clock, () => RecordUpdate(spi5Clock));
                // This wrapper observes each dispatch without adding another CPU watchpoint.
                bus.SetHookBeforePeripheralWrite<uint>(ipc, RecordWrite);
                cpu.AddHook(entry, RecordEntry);
                cpu.IsHalted = false;
                try
                {
                    cpu.TimeHandle.Enabled = true;
                    RunFor(20_000);
                }
                finally
                {
                    cpu.IsHalted = true;
                    cpu.RemoveHook(entry, RecordEntry);
                    bus.SetHookBeforePeripheralWrite<uint>(ipc, null);
                }

                if(writes.Count != 2 || writes[0] != (4L * spi4Clock, 0u) || writes[1] != (4L * spi5Clock, sircClockEnabled))
                {
                    throw new RecoverableException($"STMIA dispatches each IPC write once in order, got [{string.Join(", ", writes)}]");
                }
                Equal(2, (ulong)updates.Count, "STMIA applies exactly two IPC clock updates");
                if(updates[0].Clock != spi4Clock || updates[0].Control != 0 || updates[1].Clock != spi5Clock
                    || updates[1].Control != sircClockEnabled)
                {
                    throw new RecoverableException($"the SPI4 clock closes before SPI5 opens, got [{string.Join(", ", updates)}]");
                }
                var firstDelay = updates[0].Time - start;
                if(firstDelay is not (>= 1_070 and <= 1_080))
                {
                    throw new RecoverableException($"the clock changes at the guest STMIA after 107 instructions, got {firstDelay} ns from entry");
                }
                Equal(updates[0].Time, updates[1].Time, "both clock updates belong to the same guest STMIA");
                Equal(spi5Gate + 4, Read(observations), "STMIA writes back the address after both IPC registers");
                Equal(1, Read(observations + 4), "SPI5 accepts a guest register write and read after opening its gate");
                Equal(unread, Read(observations + 8), "the faulting SPI4 read leaves its destination unchanged");
                Equal(0, Read(observations + 12), "the guest continues in thread mode after the fault handler");
                Equal(3, Read(observations + 16), "the gated SPI4 register access escalates to HardFault");
                Equal(0x8200, Read(observations + 20) & 0xff00, "the gated SPI4 register access reports PRECISERR and BFARVALID");
                Equal(spi4, Read(observations + 24), "the fault address is the gated SPI4 control register");
                Equal(1, Read(observations + 28), "SPI4 produces exactly one fault");
                Equal(0, Read(spi4Gate), "the fault handler leaves SPI4 clock gated");
                Equal(sircClockEnabled, Read(spi5Gate), "the fault handler leaves SPI5 clock enabled");
            }

            public void CheckStatusMirror()
            {
                const ulong dividerStatus = 0x4007c00c, mirrorOffset = 0x800;
                const uint fircValid = 1 << 2, sircSource = 3;
                const uint resetDividers = 0x00010001, updatedDividers = 0x00010203;
                const uint mirroredDividers = 0x00030203, coreClockDividedBySix = 0x607;

                CheckStatus(fircValid, resetDividers, "at reset");
                Write(Dividers, updatedDividers);
                CheckStatus(fircValid, updatedDividers, "after changing dividers");
                Write(ClockSource, sircSource);
                CheckStatus(sircSource, updatedDividers, "after selecting SIRC");
                Equal(sircSource, Read(ClockSource + mirrorOffset), "mirrored CLKS reports the requested SIRC source");
                Write(Dividers + mirrorOffset, mirroredDividers);
                CheckStatus(sircSource, mirroredDividers, "after writing dividers through the mirror");
                Equal(3_000_000, nvic.Frequency, "mirrored DIV retimes the core clock");
                Write(ClockOutput + mirrorOffset, coreClockDividedBySix);
                Equal(coreClockDividedBySix, Read(ClockOutput), "mirrored CLKO updates the primary register");
                var (frequency, divider) = scu.ClockOutput;
                Equal(500_000, frequency / divider, "mirrored CLKO selects and divides the live core clock");

                void CheckStatus(uint expectedStatus, uint expectedDividerStatus, string phase)
                {
                    Equal(expectedStatus, Read(ClockStatus), $"normal STS {phase}");
                    Equal(expectedStatus, Read(ClockStatus + mirrorOffset), $"mirrored STS {phase}");
                    Equal(expectedDividerStatus, Read(dividerStatus), $"normal DIVSTS {phase}");
                    Equal(expectedDividerStatus, Read(dividerStatus + mirrorOffset), $"mirrored DIVSTS {phase}");
                }
            }

            public void CheckControlRegisterMirrors()
            {
                const ulong mirrorOffset = 0x800;
                const ulong resetStatus = 0x4007f000, resetPinFilter = resetStatus + 4;
                const uint powerOnReset = 1, pinFilterDefaults = 0x2ff00, pinFilter = 0x27701;
                Equal(powerOnReset, Read(resetStatus + mirrorOffset), "the RCU mirror reports the current reset cause");
                Write(resetStatus + mirrorOffset, powerOnReset);
                Equal(0, Read(resetStatus), "W1C in the RCU mirror acknowledges the primary RSSR flag");
                Write(resetPinFilter, pinFilter);
                Equal(pinFilter, Read(resetPinFilter + mirrorOffset), "the RCU mirror reports the configured pin filter");
                Write(resetPinFilter + mirrorOffset, pinFilterDefaults);
                Equal(pinFilterDefaults, Read(resetPinFilter), "writing the RCU mirror updates the pin filter");

                const int spi4Clock = 46;
                const ulong spi4Control = 0x4007d000 + 4 * spi4Clock;
                const uint sircDividedByFour = 0x00030201, softwareReset = 2;
                var ipc = (YuntuIPC)machine["sysbus.ipc"];
                Write(spi4Control, sircDividedByFour);
                Equal(sircDividedByFour, Read(spi4Control + mirrorOffset), "the IPC mirror reports source, divisor and gate");
                Equal(3_000_000, ipc.FunctionalFrequency(spi4Clock), "the primary IPC register enables the divided clock");
                Write(spi4Control + mirrorOffset, sircDividedByFour | softwareReset);
                Equal(sircDividedByFour | softwareReset, Read(spi4Control), "writing the IPC mirror asserts the same reset bit");
                Equal(0, ipc.FunctionalFrequency(spi4Clock), "the mirrored reset stops the peripheral clock");
                Write(spi4Control, sircDividedByFour);
                Equal(sircDividedByFour, Read(spi4Control + mirrorOffset), "the IPC mirror sees the primary register release reset");
                Equal(3_000_000, ipc.FunctionalFrequency(spi4Clock), "releasing reset restores the same divided clock");
            }

            public void CheckPLLLock()
            {
                const uint pllLock = 1 << 5, sourceMask = 3;
                Write(ClockSource, 3);
                Write(PllControl, 0x000e0000); // Configure the PLL before selecting it as the system clock.
                Write(ClockSource, 1);
                Equal(1, Read(ClockSource), "PLL clock request reads back immediately");
                Equal(3, Read(ClockStatus) & (pllLock | sourceMask), "system remains on SIRC while PLL acquires lock");
                Equal(0, scu.SourceFrequency(5), "unlocked PLL does not feed peripheral clocks");
                RunFor(FXOSCStartupNs);
                RunFor(319_999);
                Equal(3, Read(ClockStatus) & (pllLock | sourceMask), "last nanosecond before 5120 FXOSC cycles");
                RunFor(1);
                Equal(pllLock | 1, Read(ClockStatus) & (pllLock | sourceMask), "PLL locks and becomes the selected source");

                Write(ClockSource, 3);
                Write(PllControl, 0x00140811); // FIRC reference, Npre=9 and Ndiv=21.
                RunFor(240_000);
                Write(PllControl, 0);
                RunFor(240_000);
                Equal(3, Read(ClockStatus) & (pllLock | sourceMask), "disable cancels an in-flight PLL lock");
                Write(PllControl, 0x00140811);
                RunFor(482_999);
                Equal(3, Read(ClockStatus) & (pllLock | sourceMask), "re-enable needs FIRC startup and 5120 divided reference cycles");
                RunFor(1);
                Equal(pllLock | 3, Read(ClockStatus) & (pllLock | sourceMask), "PLL can lock independently of clock selection");
                Equal(112_000_000, scu.SourceFrequency(5), "PLL delivers the correct output after locking");
                machine.Reset();
                cpu.IsHalted = true;
                Equal(0, Read(ClockStatus) & (pllLock | sourceMask), "machine reset clears lock and selects FIRC");
            }

            public void CheckUnavailableFXOSC()
            {
                const ulong clockBase = 0x60000000;
                const ulong source = clockBase, status = clockBase + 0x8;
                const ulong fxoscControl = clockBase + 0x18, pllControl = clockBase + 0x20;
                const uint pllSource = 1, fxoscSource = 2, sircSource = 3, sourceMask = 3;
                const uint fxoscValid = 1 << 3, pllLock = 1 << 5;
                var clock = new YuntuSystemClock(machine, 0, nvic);
                bus.Register(clock, new BusRangeRegistration(clockBase, (ulong)clock.Size));

                Write(source, sircSource);
                Write(fxoscControl, 0x1811);
                Write(source, fxoscSource);
                Equal(fxoscSource, Read(source), "SCU reads back a request to select the absent FXOSC");
                Equal(sircSource, Read(status) & (sourceMask | fxoscValid), "absent FXOSC remains invalid and SIRC stays selected");
                Equal(6_000_000, nvic.Frequency, "the clock remains available at the previous frequency");

                Write(source, pllSource);
                RunFor(400_000);
                Equal(sircSource, Read(status) & (sourceMask | pllLock | fxoscValid), "PLL cannot lock using the absent FXOSC");
                Write(pllControl, 0x00090310); // FIRC reference, PLL_EN clear.
                RunFor(216_334);
                Equal(pllSource | pllLock, Read(status) & (sourceMask | pllLock), "PLL locks with an available FIRC reference");
                Write(source, fxoscSource);
                Equal(pllSource | pllLock, Read(status) & (sourceMask | pllLock | fxoscValid),
                    "the selected PLL stays locked while the FXOSC request cannot complete");
                Equal(60_000_000, nvic.Frequency, "an unsuccessful switch does not interrupt the PLL clock");
                Write(source, sircSource);
                Equal(sircSource, Read(status) & (sourceMask | pllLock), "PLL_EN clear disables the PLL after a successful switch");
            }

            public void CheckFXOSCBypass()
            {
                const uint pllSource = 1, fxoscSource = 2, sircSource = 3, sourceMask = 3;
                const uint fxoscValid = 1 << 3, pllLock = 1 << 5, bypassEnable = 1;
                const uint statusMask = sourceMask | fxoscValid | pllLock;
                Write(ClockSource, sircSource);
                Write(ExternalOscillatorControl, bypassEnable);
                Write(ClockSource, fxoscSource);
                Equal(sircSource, Read(ClockStatus) & statusMask, "the board crystal cannot supply bypass mode");
                Write(PllControl, 0x000e0000);
                Write(ClockSource, pllSource);
                RunFor(400_000);
                Equal(sircSource, Read(ClockStatus) & statusMask, "PLL cannot lock without a driven bypass clock");

                const ulong clockBase = 0x60000000;
                const ulong source = clockBase, status = clockBase + 0x8;
                const ulong fxoscControl = clockBase + 0x18, pllControl = clockBase + 0x20;
                var clock = new YuntuSystemClock(machine, 0, nvic, bypassClockFrequency: 24_000_000);
                bus.Register(clock, new BusRangeRegistration(clockBase, (ulong)clock.Size));
                Write(fxoscControl, 0x1811); // Crystal mode with only an external clock supplied.
                Equal(0, clock.SourceFrequency(3), "crystal mode does not use the configured bypass clock");

                Write(fxoscControl, 0x1810);
                Write(fxoscControl, bypassEnable);
                Write(source, fxoscSource);
                Equal(fxoscSource | fxoscValid, Read(status) & statusMask, "the driven 24 MHz clock is selected in bypass mode");
                Equal(12_000_000, nvic.Frequency, "the core receives the divided external clock");
                Write(pllControl, 0x00090000); // 24 MHz * 10 / 2 gives a 120 MHz PLL.
                Write(source, pllSource);
                RunFor(213_333);
                Equal(fxoscSource | fxoscValid, Read(status) & statusMask, "the PLL still needs its last reference cycle");
                RunFor(1);
                Equal(pllSource | fxoscValid | pllLock, Read(status) & statusMask, "the PLL locks using the bypass clock");
                Equal(120_000_000, clock.SourceFrequency(5), "the PLL output uses the bypass frequency");
            }

            public void CheckFXOSCBypassInputChanges()
            {
                const ulong monitorControl = 0x4007c040, monitorStatus = 0x4007c044;
                const uint sourceMask = 3, fircSource = 0, fxoscSource = 2, sircSource = 3;
                const uint fxoscValid = 1 << 3, fxoscMonitorEnable = 1 << 3, fxoscLoss = 1 << 19;
                const uint statusMask = sourceMask | fxoscValid;

                Write(ClockSource, sircSource);
                Write(ExternalOscillatorControl, 1);
                Write(ClockSource, fxoscSource);
                Equal(sircSource, Read(ClockStatus) & statusMask, "an undriven bypass input leaves the requested switch pending");

                scu.SetFxoscBypassClockFrequency(24_000_000);
                Equal(fxoscSource | fxoscValid, Read(ClockStatus) & statusMask, "attaching the bypass clock completes the switch");
                Equal(12_000_000, nvic.Frequency, "the core receives the 24 MHz input through its reset divider");
                Write(monitorControl, fxoscMonitorEnable);

                scu.SetFxoscBypassClockFrequency(0);
                Equal(fircSource, Read(ClockStatus) & statusMask, "loss of the bypass input clears validity and returns to FIRC");
                Equal(fxoscSource, Read(ClockSource), "the FXOSC request remains pending during the loss");
                RunFor(10_000);
                Equal(0, Read(monitorStatus), "an incomplete reference window does not yet latch clock loss");
                RunFor(1_000);
                Equal(fxoscLoss, Read(monitorStatus), "CMU3 latches the missing bypass input");
                Equal(1, scu.ClockMonitorIRQ.IsSet ? 1u : 0u, "the qualified loss raises the SCU interrupt");

                scu.SetFxoscBypassClockFrequency(16_000_000);
                Equal(fxoscSource | fxoscValid, Read(ClockStatus) & statusMask, "a restored bypass clock supplies the pending source");
                Equal(8_000_000, nvic.Frequency, "the core divider applies to the restored input frequency");
                Equal(fxoscLoss, Read(monitorStatus), "restoring the input preserves the latched loss");
                Write(monitorStatus, fxoscLoss);
                RunFor(11_000);
                Equal(0, Read(monitorStatus), "W1C clears the flag once the input has recovered");
                Equal(0, scu.ClockMonitorIRQ.IsSet ? 1u : 0u, "clearing the last flag releases the SCU interrupt");

                Write(monitorControl, 0);
                Write(ClockSource, sircSource);
                Write(ExternalOscillatorControl, 0);
                Write(ExternalOscillatorControl, 0x1911); // Crystal mode, gain for the 16 MHz board crystal.
                RunFor(FXOSCStartupNs);
                scu.SetFxoscBypassClockFrequency(24_000_000);
                Equal(sircSource | fxoscValid, Read(ClockStatus) & statusMask, "the crystal remains valid when the bypass input changes");
                Equal(16_000_000, scu.SourceFrequency(3), "crystal mode uses the board crystal frequency");
            }

            public void CheckPLLRelockOnFXOSCBypassRateChange()
            {
                const ulong clockBase = 0x60000000, status = clockBase + 0x8;
                const ulong fxoscControl = clockBase + 0x18, pllControl = clockBase + 0x20;
                const uint pllSource = 1, sircSource = 3, pllLock = 1 << 5, statusMask = 3 | pllLock;
                const ulong originalRate = 16_000_000, newRate = 24_000_000, lockCycles = 5120;
                const ulong originalLockNs = 320_000, newLockNs = 213_334;

                // Queue the input change before the SCU receives the expiry at the same tick.
                var changeInput = new LimitTimer(machine.ClockSource, originalRate, scu, "FXOSC rate change",
                    limit: lockCycles, workMode: WorkMode.OneShot, eventEnabled: true);
                var clock = new YuntuSystemClock(machine, 0, nvic, bypassClockFrequency: originalRate);
                bus.Register(clock, new BusRangeRegistration(clockBase, (ulong)clock.Size));
                changeInput.LimitReached += () => clock.SetFxoscBypassClockFrequency(newRate);
                Write(clockBase, sircSource);
                Write(fxoscControl, 1); // Select bypass and enable the external reference.
                Write(pllControl, 0x00090000); // FXOSC reference, Npre=1, Ndiv=10.
                Equal(originalRate, clock.SourceFrequency(3), "the PLL starts with the supplied bypass clock");
                changeInput.Enabled = true;
                Write(clockBase, pllSource);

                RunFor(originalLockNs - 1);
                Equal(sircSource, Read(status) & statusMask, "PLL is still acquiring lock at the initial rate");
                RunFor(1);
                Equal(newRate, clock.SourceFrequency(3), "the bypass clock changes at the initial lock deadline");
                Equal(sircSource, Read(status) & statusMask, "the queued expiry cannot lock the newly configured PLL interval");
                RunFor(newLockNs - 1);
                Equal(sircSource, Read(status) & statusMask, "the PLL remains unlocked until the full new reference interval");
                RunFor(1);
                Equal(pllSource | pllLock, Read(status) & statusMask, "the PLL locks on the new reference deadline");
                Equal(120_000_000, clock.SourceFrequency(5), "the locked PLL feeds peripheral clocks at the new rate");
            }

            public void CheckFXOSCGain()
            {
                const uint pllSource = 1, fxoscSource = 2, sircSource = 3, sourceMask = 3;
                const uint fxoscValid = 1 << 3, pllLock = 1 << 5, statusMask = sourceMask | fxoscValid | pllLock;
                const uint crystalEnable = 0x1011, gainFor16MHz = 9 << 8;
                Write(ClockSource, sircSource);
                Write(ExternalOscillatorControl, crystalEnable);
                Equal(crystalEnable, Read(ExternalOscillatorControl), "GMSEL zero reads back in crystal mode");
                Write(ClockSource, fxoscSource);
                Equal(sircSource, Read(ClockStatus) & statusMask, "a zero-gain crystal cannot become the system clock");
                Write(PllControl, 0x000e0000);
                Write(ClockSource, pllSource);
                RunFor(400_000);
                Equal(sircSource, Read(ClockStatus) & statusMask, "a zero-gain crystal cannot lock the PLL");

                Write(ExternalOscillatorControl, crystalEnable | gainFor16MHz);
                RunFor(FXOSCStartupNs - 1);
                Equal(sircSource, Read(ClockStatus) & statusMask, "the crystal and PLL are unavailable before crystal startup completes");
                RunFor(1);
                Equal(sircSource | fxoscValid, Read(ClockStatus) & statusMask, "startup gain makes the crystal available to the PLL");
                RunFor(319_999);
                Equal(sircSource | fxoscValid, Read(ClockStatus) & statusMask, "the PLL waits through the reference window");
                RunFor(1);
                Equal(pllSource | fxoscValid | pllLock, Read(ClockStatus) & statusMask, "the PLL locks using the recovered crystal");
            }

            public void CheckFXOSCStartup()
            {
                const uint fxoscSource = 2, sircSource = 3, sourceMask = 3, fxoscValid = 1 << 3;
                const uint crystalDisabled = 0x1810, crystalEnabled = crystalDisabled | 1;
                const uint statusMask = sourceMask | fxoscValid;
                Write(ClockSource, sircSource);
                Write(ExternalOscillatorControl, crystalEnabled);
                Write(ClockSource, fxoscSource);
                Equal(fxoscSource, Read(ClockSource), "FXOSC selection request reads back during startup");
                Equal(sircSource, Read(ClockStatus) & statusMask, "SIRC remains selected at the start of crystal startup");
                Equal(0, scu.SourceFrequency(3), "startup does not supply a clock to peripherals");

                RunFor(200_000);
                Write(ClockSource, sircSource);
                Write(ExternalOscillatorControl, crystalDisabled);
                RunFor(FXOSCStartupNs - 200_000);
                Equal(sircSource, Read(ClockStatus) & statusMask, "disabling FXOSC cancels its pending validity deadline");

                Write(ExternalOscillatorControl, crystalEnabled);
                Write(ClockSource, fxoscSource);
                RunFor(FXOSCStartupNs - 1);
                Equal(sircSource, Read(ClockStatus) & statusMask, "restart needs a full crystal startup interval");
                Equal(6_000_000, nvic.Frequency, "the core still uses the divided SIRC clock one ns before FXOSC validity");
                RunFor(1);
                Equal(fxoscSource | fxoscValid, Read(ClockStatus) & statusMask, "FXOSC validity commits the pending system source");
                Equal(16_000_000, scu.SourceFrequency(3), "the ready crystal drives peripheral clocks");
                Equal(8_000_000, nvic.Frequency, "the core switches to the divided crystal clock at the same deadline");
            }

            public void CheckCMUDividedClock()
            {
                const ulong clockBase = 0x60000000;
                const ulong source = clockBase, dividers = clockBase + 0x4, clockStatus = clockBase + 0x8;
                const ulong pllControl = clockBase + 0x20, control = clockBase + 0x40, status = clockBase + 0x44;
                const ulong slowBusLowLimit = clockBase + 0x4c, pllLowLimit = clockBase + 0x5c;
                const uint slowBusEnable = 1, pllEnable = 1 << 2;
                const uint slowBusFxoscReference = 1 << 16, pllFxoscReference = 1 << 18;
                const uint pllSource = 1, pllLock = 1 << 5, sourceMask = 3;
                var clock = new YuntuSystemClock(machine, 16_000_001, nvic);
                bus.Register(clock, new BusRangeRegistration(clockBase, (ulong)clock.Size));

                Write(source, 2); // Use FXOSC for both the slow bus and the CMU reference.
                RunFor(FXOSCStartupNs);
                Write(dividers, 1); // Divide the slow bus by two.
                Write(slowBusLowLimit, 64);
                Write(control, slowBusFxoscReference | slowBusEnable);
                RunFor(12_000);
                Equal(0, Read(status), "FXOSC / 2 gives 64 slow bus edges in 128 reference cycles");

                Write(slowBusLowLimit, 65);
                RunFor(12_000);
                Equal(slowBusEnable, Read(status), "raising the limit above 64 detects a range fault");

                Write(control, 0);
                Write(status, slowBusEnable);
                Write(pllControl, 0x000e0001); // FXOSC * 15 / 2, as configured by the IPK firmware.
                Write(source, pllSource);
                RunFor(400_000);
                Equal(pllSource | pllLock, Read(clockStatus) & (sourceMask | pllLock), "PLL is locked and selected");

                Write(slowBusLowLimit, 480);
                Write(pllLowLimit, 960);
                Write(control, slowBusFxoscReference | pllFxoscReference | slowBusEnable | pllEnable);
                RunFor(12_000);
                Equal(0, Read(status), "FXOSC * 15 / 2 gives 960 PLL edges and 480 slow bus edges");

                Write(slowBusLowLimit, 481);
                Write(pllLowLimit, 961);
                RunFor(12_000);
                Equal(slowBusEnable | pllEnable, Read(status), "raising both limits detects both range faults");
            }

            public void CheckCMUClockLoss()
            {
                const ulong clockBase = 0x60000000, oscillator = clockBase + 0x18;
                const ulong control = clockBase + 0x40, status = clockBase + 0x44;
                const uint fxoscEnable = 1 << 3, fxoscLoss = 1 << 19;
                var clock = new YuntuSystemClock(machine, 0, nvic, bypassClockFrequency: 16_000_000);
                bus.Register(clock, new BusRangeRegistration(clockBase, (ulong)clock.Size));
                Write(control, fxoscEnable); // CMU3 uses SIRC as its reference.
                RunFor(10_000);
                Equal(0, Read(status), "CMU3 needs all 128 reference cycles");
                Write(oscillator, 1); // Reconnect an already running external clock within the reference window.
                RunFor(1_000);
                Equal(0, Read(status), "FXOSC returns before the missing-clock window expires");

                Write(oscillator, 0);
                RunFor(10_000);
                Equal(0, Read(status), "FXOSC must be absent for a full reference window");
                RunFor(1_000);
                Equal(fxoscLoss, Read(status), "a full window without FXOSC edges latches CMU3_LOSC");
                Equal(1, clock.ClockMonitorIRQ.IsSet ? 1u : 0u, "clock loss asserts the SCU interrupt");

                Write(oscillator, 1);
                Equal(fxoscLoss, Read(status), "recovery preserves the loss flag");
                Write(status, fxoscLoss);
                RunFor(11_000);
                Equal(0, Read(status), "W1C clears the recovered clock's loss flag");
                Equal(0, clock.ClockMonitorIRQ.IsSet ? 1u : 0u, "clearing the last status flag releases the SCU interrupt");
            }

            public void CheckCMUReferenceClockLoss()
            {
                const ulong control = 0x4007c040, status = 0x4007c044;
                const uint cmu1Enable = 1 << 1, cmu1FxoscReference = 1 << 17, cmu1ReferenceLoss = 1 << 9;
                const ulong fxoscHz = 16_000_000, fircHz = 96_000_000;
                const ulong observationNs = 1_000_000; // A coarse observation window, independent of the hardware timeout.

                scu.SetFxoscBypassClockFrequency(fxoscHz);
                Write(ExternalOscillatorControl, 1); // FXOSC enabled in bypass mode.
                Write(control, cmu1FxoscReference | cmu1Enable); // CMU1 measures FIRC.
                RunFor(observationNs);
                Equal(fxoscHz, scu.SourceFrequency(3), "CMU1 has a live FXOSC reference");
                Equal(fircHz, scu.SourceFrequency(1), "CMU1 is monitoring the running FIRC");
                Equal(0, Read(status), "both clocks begin healthy");
                Equal(0, scu.ClockMonitorIRQ.IsSet ? 1u : 0u, "a healthy CMU1 leaves the IRQ low");

                scu.SetFxoscBypassClockFrequency(0);
                scu.SetFxoscBypassClockFrequency(fxoscHz);
                RunFor(observationNs);
                Equal(0, Read(status), "restoring FXOSC before time advances cancels reference-loss qualification");

                scu.SetFxoscBypassClockFrequency(0);
                RunFor(observationNs);
                Equal(0, scu.SourceFrequency(3), "external FXOSC reference is absent");
                Equal(fircHz, scu.SourceFrequency(1), "the measured FIRC continues running");
                Equal(cmu1ReferenceLoss, Read(status), "missing FXOSC sets only CMU1_LOSR");
                Equal(1, scu.ClockMonitorIRQ.IsSet ? 1u : 0u, "CMU1 reference loss raises the IRQ");

                scu.SetFxoscBypassClockFrequency(fxoscHz);
                Equal(cmu1ReferenceLoss, Read(status), "restoring FXOSC preserves the latched CMU1_LOSR flag");
                Equal(1, scu.ClockMonitorIRQ.IsSet ? 1u : 0u, "the latched reference loss holds the IRQ high");
                Write(status, cmu1ReferenceLoss);
                RunFor(observationNs);
                Equal(0, Read(status), "W1C clears the reference loss after recovery");
                Equal(0, scu.ClockMonitorIRQ.IsSet ? 1u : 0u, "clearing CMU1_LOSR releases the IRQ");
            }

            public void CheckPLLLockFromCPU(bool storeMultiple = false)
            {
                const uint vectors = 0x20000000, code = 0x20000100, observations = 0x20000500;
                const uint pllLock = 1 << 5, sourceMask = 3, pllSource = 1, sircSource = 3;
                const uint dividerConfig = 0x00010103;
                Write(ClockSource, sircSource);
                Write(PllControl, 0x00090310); // FIRC /4 gives a 24 MHz PLL input and a 120 MHz output.
                Equal(0, scu.SourceFrequency(5), "the PLL is initially disabled");

                cpu.PerformanceInMips = 1;
                // The first status read is inside the lock interval, the second is after it.
                var prepareDividers = storeMultiple ? $"movw r3, #{dividerConfig & 0xffff}\nmovt r3, #{dividerConfig >> 16}" : "";
                var storeClocks = storeMultiple ? "stmia.w r0!, {r2-r3}\nstr r0, [r1, #8]\nsub.w r0, r0, #8" : "str r2, [r0]";
                cpu.AssembleBlock(code, $@"
movw r0, #0xc000
movt r0, #0x4007
movw r1, #0x0500
movt r1, #0x2000
movs r2, #1
{prepareDividers}
.rept {(storeMultiple ? 228 : 230)}
nop
.endr
{storeClocks}
.rept {(storeMultiple ? 177 : 179)}
nop
.endr
ldr r3, [r0, #8]
str r3, [r1]
.rept 59
nop
.endr
ldr r3, [r0, #8]
str r3, [r1, #4]
b .
");
                Write(observations, uint.MaxValue);
                Write(observations + 4, uint.MaxValue);
                Write(vectors, 0x20003000);
                Write(vectors + 4, code | 1);
                cpu.VectorTableOffset = vectors;

                ulong? start = null, request = null, dividerApplied = null, lockTime = null;
                var writes = new List<(long Offset, uint Value)>();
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
                void RecordClockChange()
                {
                    var now = machine.ClockSource.CurrentValue.Ticks;
                    if(scu.SourceFrequency(5) == 0)
                    {
                        request ??= now;
                        if(storeMultiple && Read(Dividers) == dividerConfig)
                        {
                            dividerApplied ??= now;
                        }
                    }
                    else
                    {
                        lockTime ??= now;
                    }
                }

                if(storeMultiple)
                {
                    bus.SetHookBeforePeripheralWrite<uint>(scu, RecordWrite);
                }
                cpu.AddHook(code, RecordStart);
                scu.ClockChanged += RecordClockChange;
                cpu.IsHalted = false;
                try
                {
                    RunFor(1_000_000);
                }
                finally
                {
                    cpu.IsHalted = true;
                    cpu.RemoveHook(code, RecordStart);
                    scu.ClockChanged -= RecordClockChange;
                    if(storeMultiple)
                    {
                        bus.SetHookBeforePeripheralWrite<uint>(scu, null);
                    }
                }

                if(storeMultiple)
                {
                    Equal(2, (uint)writes.Count, "STMIA dispatches CLKS and DIV exactly once each");
                    Equal(0, (ulong)writes[0].Offset, "CLKS is written first");
                    Equal(pllSource, writes[0].Value, "CLKS requests the PLL");
                    Equal(4, (ulong)writes[1].Offset, "DIV is written second");
                    Equal(dividerConfig, writes[1].Value, "DIV receives the guest divider configuration");
                    Equal(request ?? ulong.MaxValue, dividerApplied ?? 0, "both clock writes apply at the same guest instruction boundary");
                    Equal(ClockSource + 8, Read(observations + 8), "STMIA writes back the address after DIV");
                    Equal(60_000_000, nvic.Frequency, "SysTick uses the selected PLL and divided core clock");
                }
                if(!start.HasValue || !request.HasValue || !lockTime.HasValue)
                {
                    throw new RecoverableException("the guest must request PLL and the PLL must lock");
                }
                var requestDelay = request.Value - start.Value;
                if(requestDelay < TimeInterval.FromMicroseconds(235).Ticks || requestDelay > TimeInterval.FromMicroseconds(236).Ticks)
                {
                    throw new RecoverableException($"PLL startup follows the source select after 235 instructions, got {requestDelay} ticks from CPU start");
                }
                Equal(TimeInterval.FromNanoseconds(216_334).Ticks, lockTime.Value - request.Value,
                    "PLL locks after FIRC startup and 5120 divided reference cycles");
                Equal(sircSource, Read(observations) & (pllLock | sourceMask), "SIRC remains selected during the guest's first status read");
                Equal(pllLock | pllSource, Read(observations + 4) & (pllLock | sourceMask), "the guest sees PLL selected after lock");
            }

            public void CheckPLLLockStatusFromCPU()
            {
                const uint observations = 0x20000800, complete = 0x5a, pllLocked = 1 << 5;
                const uint pllWithFircReference = 0x00090311; // FIRC /4, feedback /2 × 10.
                const ulong modeledLockNs = 213_334, remainingLockNs = 5_000;

                CheckStatusReads(splitBlocks: true);
                if(((YuntuCortexM)cpu).GetRuntimeCapabilities().Contains(" mmio_prefix_sync=1", StringComparison.Ordinal))
                {
                    CheckStatusReads(splitBlocks: false);
                }

                void CheckStatusReads(bool splitBlocks)
                {
                    var entry = splitBlocks ? 0x20000100u : 0x20000200u;
                    // Each branch ends a translated block while occupying the same instruction slot as its NOP.
                    var firstBoundary = splitBlocks ? "b.n before_lock" : "nop";
                    var secondBoundary = splitBlocks ? "b.n after_lock" : "nop";
                    Write(PllControl, 0);
                    Write(observations, uint.MaxValue);
                    Write(observations + 4, uint.MaxValue);
                    Write(observations + 8, 0);
                    cpu.AssembleBlock(entry, $@"
movw r0, #0x{ClockStatus & 0xffff:x}
movt r0, #0x{ClockStatus >> 16:x}
movw r1, #0x{observations & 0xffff:x}
movt r1, #0x{observations >> 16:x}
.rept 28
nop
.endr
{firstBoundary}
before_lock:
ldr.n r2, [r0]
str r2, [r1]
.rept 28
nop
.endr
{secondBoundary}
after_lock:
ldr.n r2, [r0]
str r2, [r1, #4]
movs r2, #{complete}
str r2, [r1, #8]
wait_for_monitor:
nop
b.n wait_for_monitor");

                    cpu.PerformanceInMips = 10;
                    cpu.SP = 0x20003000;
                    cpu.PC = entry | 1;
                    Write(PllControl, pllWithFircReference);
                    RunFor(modeledLockNs - remainingLockNs);
                    Equal(0, Read(ClockStatus) & pllLocked, "PLL is still acquiring lock before the guest starts");

                    // The first load follows 33 instructions and the second follows 64 at 10 MIPS.
                    cpu.IsHalted = false;
                    cpu.TimeHandle.Enabled = true;
                    try
                    {
                        RunFor(12_000);
                    }
                    finally
                    {
                        cpu.IsHalted = true;
                    }

                    Equal(complete, Read(observations + 8), $"guest finished both SCU status loads, split blocks={splitBlocks}");
                    Equal(0, Read(observations) & pllLocked, $"PLL is still acquiring lock at the guest's first SCU status read, split blocks={splitBlocks}");
                    Equal(pllLocked, Read(observations + 4) & pllLocked, $"PLL has locked at the guest's second SCU status read, split blocks={splitBlocks}");
                }
            }

            public void CheckClockChanges()
            {
                Write(PllControl, 0x000e0001);
                Equal(48_000_000, nvic.Frequency, "SysTick reset clock");
                Write(TickReload, 47_999);
                Write(TickValue, 0);
                Write(TickControl, 5);
                RunFor(250_000);
                Equal(36_000, Read(TickValue), "initial SysTick countdown");
                Write(ClockSource, 3);
                Equal(6_000_000, nvic.Frequency, "SIRC clock with core divider");
                Equal(36_000, Read(TickValue), "clock change preserves counter");
                RunFor(1_000_000);
                Equal(30_000, Read(TickValue), "SysTick after 1 ms at 6 MHz");
                Write(Dividers, 0x00010103);
                RunFor(1_000_000);
                Equal(6_000_000, nvic.Frequency, "bus divisors do not change the core clock");
                Equal(24_000, Read(TickValue), "SysTick after changing bus divisors");
                Write(Dividers, 0x00000103);
                RunFor(1_000_000);
                Equal(12_000_000, nvic.Frequency, "SIRC without core divide-by-two");
                Equal(12_000, Read(TickValue), "SysTick after 1 ms at 12 MHz");
                Equal(12_000_000, nvic.Frequency, "PLL configuration leaves the selected clock intact");
                Write(ClockSource, 1);
                RunFor(60_000);
                Equal(120_000_000, nvic.Frequency, "PLL selected as core clock");
                Equal(4800, Read(TickValue), "SysTick after 60 us at 120 MHz");
                RunFor(39_000);
                Equal(0, Read(TickControl) & CountFlag, "COUNTFLAG before expiration");
                RunFor(2000);
                Equal(CountFlag, Read(TickControl) & CountFlag, "COUNTFLAG after expiration");
                CheckPending(false, "SysTick interrupt disabled");

                Write(ClockSource, 3);
                Write(PllControl, 0);
                Write(PllControl, 0x00140811); // FIRC reference, Npre=9 and Ndiv=21.
                RunFor(483_000);
                Equal(112_000_000, scu.SourceFrequency(5), "PLL math preserves the reference fraction until the final division");
                Write(ClockSource, 1);
                Equal(112_000_000, nvic.Frequency, "NVIC receives the 112 MHz PLL core clock");
                Equal(56_000_000, scu.FastBusFrequency, "fast bus divides the 112 MHz PLL output by two");
                Equal(14_000_000, scu.SlowBusFrequency, "slow bus divides the 56 MHz fast bus by four");
                machine.Reset();
                Equal(48_000_000, nvic.Frequency, "core clock after reset");
                Equal(4, Read(TickControl), "SysTick control after reset");
                CheckOscillatorControls();
            }

            private void CheckOscillatorControls()
            {
                const uint reservedBits = 0xa5000080;
                Write(FircControl, reservedBits | 3);
                Equal(3, Read(FircControl), "FIRC_CTRL keeps only active and DeepSleep enables");
                Write(SircControl, reservedBits | 7);
                Equal(7, Read(SircControl), "SIRC_CTRL ignores high reserved bits");
                Write(ExternalOscillatorControl, reservedBits | 0x1813);
                Equal(0x1813, Read(ExternalOscillatorControl), "FXOSC_CTRL retains oscillator settings");
                Write(OscillatorControl, reservedBits | 0x119);
                Equal(0x119, Read(OscillatorControl), "SXOSC_CTRL retains gain, mode and enables");
                Write(PllControl, reservedBits | 0x000e0003);
                RunFor(FXOSCStartupNs + 320_000);
                Equal(0x000e0003, Read(PllControl), "PLL_CTRL retains configuration and enables");
                Equal(0x2c, Read(ClockStatus), "FXOSC, FIRC and PLL are ready while the slow crystal starts");
                Equal(120_000_000, scu.SourceFrequency(5), "reserved writes do not change PLL output");
            }

            public void CheckSXOSCStartup()
            {
                const uint valid = 1 << 4, crystal = 1 << 4, enable = 1, keepInStandby = 1 << 1;
                var resetController = (YuntuResetController)machine["sysbus.rcu"];

                Write(OscillatorControl, enable | crystal | keepInStandby);
                RunFor(400_000_000);
                Write(PowerControl, Standby);
                pcu.OnGPIO(0, true);
                RunFor(599_999_999);
                Equal(0, Read(ClockStatus) & valid, "a retained crystal is still starting one ns before the deadline");
                Equal(0, scu.SourceFrequency(4), "the startup interval supplies no peripheral clock");
                RunFor(1);
                Equal(valid, Read(ClockStatus) & valid, "Standby retention preserves the startup deadline");
                Equal(32_768, scu.SourceFrequency(4), "the stable crystal supplies the retained clock");
                pcu.OnGPIO(0, false);

                void HaltAfterReset(IMachine _) => cpu.IsHalted = true;
                machine.MachineReset += HaltAfterReset;
                try
                {
                    resetController.RequestDebugReset();
                    RunFor(10_000);
                }
                finally
                {
                    machine.MachineReset -= HaltAfterReset;
                }
                Equal(0, resetController.WasPowerOnReset ? 1u : 0, "the running crystal underwent a warm reset");
                Equal(32_768, scu.SourceFrequency(4), "warm reset does not restart the running crystal");

                Write(OscillatorControl, 0);
                Write(OscillatorControl, enable | crystal);
                RunFor(300_000_000);
                Write(PowerControl, Standby);
                pcu.OnGPIO(0, true);
                RunFor(700_000_000);
                Equal(0, Read(ClockStatus) & valid, "Standby without retention cancels the pending startup");
                pcu.OnGPIO(0, false);
                Write(PinControlB5, 0x500);
                Write(ClockOutput, 4);
                RunFor(999_999_999);
                Equal(0, Read(ClockStatus) & valid, "wake restarts the full crystal startup interval");
                CheckPins(false, false, "starting crystal keeps the output pad undriven");
                RunFor(1);
                Equal(valid, Read(ClockStatus) & valid, "status changes at the new deadline");
                RunFor(15_259);
                CheckPins(true, false, "the mux receives the newly stable clock");

                Write(OscillatorControl, 0);
                Write(OscillatorControl, enable);
                Equal(0, Read(ClockStatus) & valid, "bypass remains invalid without a driven clock");
                Equal(0, scu.SourceFrequency(4), "the board crystal does not supply bypass mode");
                scu.SetSxoscBypassClockFrequency(32_000);
                Equal(valid, Read(ClockStatus) & valid, "bypass accepts the supplied clock without crystal startup");
                Equal(32_000, scu.SourceFrequency(4), "bypass reports the supplied frequency");
                RunFor(15_624);
                CheckPins(false, false, "the driven 32 kHz clock still needs its first half period");
                RunFor(1);
                CheckPins(true, false, "the bypass clock drives the selected CLKO pad");
                scu.SetSxoscBypassClockFrequency(0);
                Equal(0, Read(ClockStatus) & valid, "removing the bypass signal clears oscillator validity");
                CheckPins(false, false, "removing the bypass signal releases the CLKO pad");
            }

            public void CheckFIRCStartup()
            {
                const uint fircValid = 1 << 2, sourceMask = 3, fircSource = 0, sircSource = 3;
                const uint enable = 1, keepInDeepSleep = 1 << 1;
                Equal(fircValid | fircSource, Read(ClockStatus) & (fircValid | sourceMask), "FIRC is valid at reset");

                Write(ClockSource, sircSource);
                Equal(sircSource, Read(ClockStatus) & (fircValid | sourceMask), "unused FIRC stops");
                Write(FircControl, enable);
                RunFor(1_500);
                Equal(0, scu.SourceFrequency(1), "starting FIRC has no peripheral clock");
                Write(FircControl, 0);
                RunFor(3_000);
                Equal(sircSource, Read(ClockStatus) & (fircValid | sourceMask), "disabling FIRC cancels startup");

                Write(FircControl, enable | keepInDeepSleep);
                RunFor(1_500);
                pcu.OnGPIO(0, true);
                RunFor(1_499);
                Equal(sircSource, Read(ClockStatus) & (fircValid | sourceMask), "retained FIRC is still starting");
                RunFor(1);
                Equal(fircValid | sircSource, Read(ClockStatus) & (fircValid | sourceMask), "retention preserves the startup deadline");
                pcu.OnGPIO(0, false);
                Equal(96_000_000, scu.SourceFrequency(1), "retained FIRC is already running after wake");

                Write(ClockSource, fircSource);
                Equal(fircValid | fircSource, Read(ClockStatus) & (fircValid | sourceMask), "a running FIRC can be selected immediately");
                Write(FircControl, 0);
                Equal(96_000_000, scu.SourceFrequency(1), "FIRC remains valid while selected as system clock");
                Write(ClockSource, sircSource);
                Write(ClockSource, fircSource);
                Equal(fircSource, Read(ClockSource), "the FIRC request reads back immediately");
                RunFor(2_999);
                Equal(sircSource, Read(ClockStatus) & (fircValid | sourceMask), "the system stays on SIRC until FIRC is valid");
                RunFor(1);
                Equal(fircValid | fircSource, Read(ClockStatus) & (fircValid | sourceMask), "the SCU selects FIRC when it becomes valid");
            }

            public void CheckSIRCStartup()
            {
                const uint retainInStandby = 1 << 2, retainInPowerDown = 1 << 3;
                const uint sourceMask = 3, fircSource = 0, sircSource = 3;
                Write(PowerControl, PowerDown);
                Write(SircControl, retainInPowerDown);
                pcu.OnGPIO(0, true);
                Equal(1, pcu.IsPowerDown ? 1u : 0u, "the test enters PowerDown");
                Equal(12_000_000, scu.SourceFrequency(2), "retained SIRC continues in PowerDown");

                Write(SircControl, 0);
                Write(SircControl, retainInPowerDown);
                RunFor(5_000);
                Equal(0, scu.SourceFrequency(2), "starting SIRC supplies no PowerDown clock");
                Write(SircControl, 0);
                RunFor(10_000);
                Equal(0, scu.SourceFrequency(2), "removing retention cancels startup");
                pcu.OnGPIO(0, false);
                Equal(12_000_000, scu.SourceFrequency(2), "Active resumes with SIRC available");

                Write(PowerControl, Standby);
                Write(SircControl, retainInPowerDown);
                pcu.OnGPIO(0, true);
                Equal(0, scu.SlowBusFrequency, "the slow bus clock is gated in Standby");
                Equal(0, scu.SourceFrequency(2), "PowerDown retention alone does not supply SIRC in Standby");
                Write(SircControl, retainInStandby);
                Write(ClockSource, sircSource);
                RunFor(9_999);
                Equal(0, scu.SourceFrequency(2), "SIRC is still starting one ns before the deadline");
                Equal(fircSource, Read(ClockStatus) & sourceMask, "SIRC selection waits for startup");
                RunFor(1);
                Equal(12_000_000, scu.SourceFrequency(2), "the startup deadline restores the SIRC clock in Standby");
                Equal(sircSource, Read(ClockStatus) & sourceMask, "SIRC startup completes the pending selection");
                Equal(0, scu.SlowBusFrequency, "selecting SIRC keeps the Standby bus gated");
                pcu.OnGPIO(0, false);
                Equal(sircSource, Read(ClockStatus) & sourceMask, "wake preserves the selected SIRC");
            }

            public void CheckReload()
            {
                Write(Dividers, 0x000b0001);
                Write(ClockSource, 3);
                Write(TickReload, 3);
                Write(TickValue, uint.MaxValue);
                Write(TickControl, 3);
                CheckCounter(0, 7, "SysTick enabled with VAL cleared");
                RunFor(1000);
                CheckCounter(3, 7, "first reload tick");
                RunFor(2000);
                CheckCounter(1, 7, "before the transition to zero");
                CheckPending(false, "before the transition to zero");
                RunFor(1000);
                CheckCounter(0, CountFlag | 7, "transition to zero");
                Equal(CountFlag | 7, Read(TickControl), "host CTRL reads keep COUNTFLAG set");
                Write(TickValue, 0);
                Equal(7, Read(TickControl), "writing VAL clears COUNTFLAG");
                CheckPending(true, "transition to zero makes SysTick pending");
                Write(InterruptState, ClearPending);
                RunFor(1000);
                Equal(3, Read(TickValue), "reload on the clock after reaching zero");
                CheckPending(false, "reload does not assert the exception again");

                Write(TickReload, 5);
                Write(TickControl, 2);
                RunFor(10_000);
                CheckCounter(3, 6, "disabled counter retains VAL");
                Write(TickControl, 3);
                RunFor(3000);
                CheckCounter(0, CountFlag | 7, "existing period reaches zero before the new reload applies");
                Write(TickValue, 0);
                Write(InterruptState, ClearPending);
                RunFor(1000);
                CheckCounter(5, 7, "new LOAD after expiration");
                Write(TickReload, 0);
                RunFor(5000);
                CheckCounter(0, CountFlag | 7, "last nonzero interval completes");
                CheckPending(true, "last nonzero interval raises an exception");
                Write(TickValue, 42);
                CheckPending(true, "VAL write leaves the exception pending");
                Write(InterruptState, ClearPending);
                RunFor(10_000);
                CheckCounter(0, 7, "LOAD zero does not schedule an interval");
                CheckPending(false, "LOAD zero does not raise an exception");

                Write(TickReload, 0x00ffffff);
                RunFor(2000);
                Equal(0x00fffffe, Read(TickValue), "reloading the full 24-bit range");
                cpu.Clocked = false;
                RunFor(10_000);
                Equal(0x00fffffe, Read(TickValue), "stopping the CPU clock freezes SysTick");
                systick.OnGPIO(0, true);
                cpu.Clocked = true;
                RunFor(10_000);
                Equal(0x00fffffe, Read(TickValue), "deep-sleep input keeps SysTick frozen");
                systick.OnGPIO(0, false);
                RunFor(1000);
                CheckCounter(0x00fffffd, 7, "countdown after clearing deep-sleep input");
                cpu.HaltedByDebugger = true;
                RunFor(10_000);
                Equal(0x00fffffd, Read(TickValue), "debug halt freezes SysTick");
                cpu.HaltedByDebugger = false;
                RunFor(1000);
                Equal(0x00fffffc, Read(TickValue), "countdown resumes after debug halt");
            }

            public void CheckDebuggerCountFlag()
            {
                const uint vectorTable = 0x20000000, code = 0x20000100, results = 0x20000400;
                cpu.IsHalted = true;
                Write(Dividers, 0x000b0001);
                Write(ClockSource, 3);
                Write(TickReload, 3);
                Write(TickValue, 0);
                Write(TickControl, 5);
                RunFor(4000);
                Write(TickControl, 4);

                Equal(CountFlag | 4, Read(TickControl), "the first host read sees COUNTFLAG");
                Equal(CountFlag | 4, bus.ReadDoubleWord(TickControl, context: cpu), "a debugger read through the CPU context sees COUNTFLAG");
                Equal(CountFlag | 4, bus.ReadDoubleWord(TickControl, context: cpu), "another debugger read still sees COUNTFLAG");

                Write(vectorTable, 0x20005000);
                Write(vectorTable + 4, code | 1);
                cpu.VectorTableOffset = vectorTable;
                cpu.AssembleBlock(code, $@"
                    ldr r0, =0x{TickControl:x}
                    ldr r1, =0x{results:x}
                    ldr r2, [r0]
                    str r2, [r1]
                    ldr r2, [r0]
                    str r2, [r1, #4]
                    movs r2, #1
                    str r2, [r1, #8]
                    b .");
                cpu.IsHalted = false;
                // Resume the CPU's time sink before requesting a short run from a paused machine.
                cpu.TimeHandle.Enabled = true;
                RunFor(20_000);
                cpu.IsHalted = true;

                Equal(1, Read(results + 8), "the guest completed the two SysTick reads");
                Equal(CountFlag | 4, Read(results), "the first guest read sees and consumes COUNTFLAG");
                Equal(4, Read(results + 4), "the second guest read sees COUNTFLAG cleared");
                Equal(4, Read(TickControl), "the debugger now sees COUNTFLAG cleared");
            }

            public void CheckInterruptSwitch()
            {
                const uint vectorTable = 0x20000000, code = 0x20000100, handler = 0x20000300, results = 0x20000400;
                cpu.IsHalted = true;
                Write(PllControl, 0x000e0001);
                Write(Dividers, 1);
                Write(ClockSource, 1);
                RunFor(FXOSCStartupNs + 320_000);
                Equal(120_000_000, nvic.Frequency, "the IPK firmware's SysTick clock");

                Write(vectorTable, 0x20005000);
                Write(vectorTable + 15 * 4, handler | 1);
                Write(vectorTable + 4, code | 1);
                cpu.VectorTableOffset = vectorTable;
                cpu.AssembleBlock(handler, "bx lr");
                cpu.AssembleBlock(code, $@"
cpsid i
ldr r0, =0x{TickControl:x}
ldr r1, =0x{InterruptState:x}
ldr r2, =0x{results:x}
ldr r3, =119999
str r3, [r0, #4]
movs r3, #0
str r3, [r0, #8]
movs r3, #5
str r3, [r0]
bl wait_for_wrap
str r3, [r2]
ldr r3, [r0]
str r3, [r2, #4]
ldr r3, [r1]
str r3, [r2, #8]
movs r3, #7
str r3, [r0]
ldr r3, [r1]
str r3, [r2, #12]
bl wait_for_wrap
ldr r3, [r1]
str r3, [r2, #16]
movs r3, #5
str r3, [r0]
ldr r3, [r1]
str r3, [r2, #20]
ldr r3, =0x{ClearPending:x}
str r3, [r1]
ldr r3, [r1]
str r3, [r2, #24]
b .
wait_for_wrap:
ldr r3, [r0]
tst r3, #0x{CountFlag:x}
bne wrapped
movs r4, #64
poll_delay:
subs r4, #1
bne poll_delay
b wait_for_wrap
wrapped:
bx lr
");
                Write(results + 24, uint.MaxValue);
                cpu.IsHalted = false;
                RunFor(2_300_000);
                Equal(CountFlag | 5, Read(results), "COUNTFLAG rises with TICKINT clear");
                Equal(5, Read(results + 4), "reading CTRL consumes COUNTFLAG");
                Equal(0, Read(results + 8) & TickPending, "the polling wrap leaves SysTick unpended");
                Equal(0, Read(results + 12) & TickPending, "enabling TICKINT does not pend the polling wrap");
                Equal(TickPending, Read(results + 16) & TickPending, "the next wrap pends SysTick");
                Equal(TickPending, Read(results + 20) & TickPending, "disabling TICKINT retains an existing pend");
                Equal(0, Read(results + 24) & TickPending, "ICSR clears the retained SysTick pend");
            }

            public void CheckGuestFirstInterrupt()
            {
                const uint vectorTable = 0x20000000, code = 0x20000100, handler = 0x20000300, results = 0x20000400;
                cpu.IsHalted = true;
                Write(Dividers, 0x000b0001);
                Write(ClockSource, 3);
                Equal(1_000_000, nvic.Frequency, "SysTick runs at one MHz in the guest deadline test");
                cpu.PerformanceInMips = 1;
                Write(vectorTable, 0x20005000);
                Write(vectorTable + 4, code | 1);
                Write(vectorTable + 15 * 4, handler | 1);
                cpu.VectorTableOffset = vectorTable;
                for(var offset = 0u; offset <= 32; offset += 4)
                {
                    Write(results + offset, 0);
                }

                // A second period without TICKINT keeps three consecutive VAL loads around the wrap.
                cpu.AssembleBlock(code, $@"
ldr r4, =0x{TickControl:x}
ldr r6, =0x{results:x}
movs r5, #0
movs r1, #11
movs r2, #7
.rept 48
nop
.endr
str r1, [r4, #4]
str r5, [r4, #8]
str r2, [r4]
movs r0, #1
str r0, [r6]
.rept 5
nop
.endr
movs r0, #2
str r0, [r6]
.rept 5
nop
.endr
movs r0, #3
str r0, [r6, #4]

str r5, [r4, #8]
movs r2, #5
str r2, [r4]
.rept 10
nop
.endr
ldr r1, [r4, #8]
ldr r2, [r4, #8]
ldr r3, [r4, #8]
str r5, [r4]
str r1, [r6, #24]
str r2, [r6, #28]
str r3, [r6, #32]
b .");
                cpu.AssembleBlock(handler, @"
str r5, [r4]
ldr r0, [r6]
str r0, [r6, #8]
ldr r0, [r6, #4]
str r0, [r6, #12]
ldr r0, [r6, #16]
adds r0, #1
str r0, [r6, #16]
ldr r0, [r4]
str r0, [r6, #20]
bx lr");
                cpu.IsHalted = false;
                cpu.TimeHandle.Enabled = true;
                RunFor(120_000);
                cpu.IsHalted = true;

                Equal(3, Read(results + 4), "Thread resumes and commits the store after the deadline");
                Equal(2, Read(results + 8), "The first SysTick IRQ observes the store before the deadline");
                Equal(0, Read(results + 12), "The first SysTick IRQ precedes the store after the deadline");
                Equal(1, Read(results + 16), "The handler disables SysTick after one interrupt");
                Equal(CountFlag | 4, Read(results + 20), "The handler sees the first wrap's COUNTFLAG after disabling SysTick");
                Equal(1, Read(results + 24), "VAL one instruction before the deadline");
                Equal(0, Read(results + 28), "VAL at the deadline");
                Equal(11, Read(results + 32), "VAL reloads on the next instruction");
            }

            public void CheckClockOutput()
            {
                CheckClockOutputOnPLLSwitch();
                scu.SetSxoscBypassClockFrequency(32_768);
                Equal(0, Read(ClockOutput), "CLKO reset value");
                Write(ClockOutput, uint.MaxValue);
                Equal(0xff07, Read(ClockOutput), "CLKO masks reserved bits");
                Write(ClockOutput, 0x404);
                Write(PinControlB5, 0x500);
                RunFor(100_000);
                CheckPins(false, false, "disabled SXOSC");
                Write(OscillatorControl, 1);
                RunFor(61_035);
                CheckPins(false, false, "one ns before the first divided SXOSC edge");
                RunFor(1);
                CheckPins(true, false, "first divided SXOSC edge");
                Write(PinControlE10, 0x200);
                CheckPins(true, true, "selecting the second pad picks up the current output level");
                RunFor(1_892_088);
                CheckPins(true, true, "one ns before divided SXOSC edge 32");
                RunFor(1);
                CheckPins(false, false, "divided SXOSC edge 32");
                Write(PinControlB5, 0x100);
                RunFor(61_036);
                CheckPins(false, true, "disconnecting PB5 leaves PE10 driven");

                Write(ClockOutput, 0x104);
                CheckPins(false, false, "divider one restarts the output low");
                RunFor(15_258);
                CheckPins(false, false, "one ns before the first undivided SXOSC edge");
                RunFor(1);
                CheckPins(false, true, "first undivided SXOSC edge");
                Write(ClockOutput, 0);
                CheckPins(false, false, "disabling CLKO releases the output");
                Write(ClockOutput, 0x207);
                RunFor(20);
                CheckPins(false, false, "before the first half period of the divided core clock");
                RunFor(1);
                CheckPins(false, true, "divided core clock first edge");
                Write(Dividers, 0x00060000);
                RunFor(1749);
                CheckPins(false, true, "one ns before core clock output edge 24 with divide-by-7 and divide-by-2");
                RunFor(1);
                CheckPins(false, false, "combined core and output divisors reach edge 24 exactly at 1750 ns");
                Write(Dividers, 0);
                RunFor(10);
                CheckPins(false, false, "before the first edge after changing the core divider");
                RunFor(1);
                CheckPins(false, true, "first edge at the new core clock");

                Write(ExternalOscillatorControl, 0x1811);
                Write(ClockOutput, 0x203);
                RunFor(FXOSCStartupNs);
                RunFor(62);
                CheckPins(false, false, "before first divided FXOSC edge");
                RunFor(1);
                CheckPins(false, true, "first divided FXOSC edge");
                Write(ClockOutput, 0x303);
                CheckPins(false, true, "odd divider bit keeps the effective divisor and output phase");
                Equal(0x303, Read(ClockOutput), "odd divider bit remains readable");
                RunFor(61);
                CheckPins(false, true, "before next divided FXOSC edge");
                RunFor(1);
                CheckPins(false, false, "next divided FXOSC edge");
                Write(ClockOutput, 0x207);
                RunFor(11);
                CheckPins(false, true, "core clock output after switching from FXOSC");
                Write(PowerControl, PowerDown);
                pcu.OnGPIO(0, true);
                CheckPins(false, false, "power-down releases the core clock output");
                Write(ClockOutput, 0x204);
                Write(OscillatorControl, 9);
                RunFor(30_518);
                CheckPins(false, true, "retained SXOSC drives PE10 during power-down");
                pcu.OnGPIO(0, false);

                machine.Reset();
                cpu.IsHalted = true;
                Equal(0, Read(ClockOutput), "CLKO register reset");
                CheckPins(false, false, "reset releases the output pads");
                CheckLoopback();
                CheckPinControlReset();
            }

            private void CheckClockOutputOnPLLSwitch()
            {
                const uint pllSource = 1, pllLock = 1 << 5;
                const uint dividedCoreClock = (192u << 8) | 7;
                Write(PinControlB5, 0x500);
                Write(ClockOutput, dividedCoreClock);
                Write(PllControl, 0x000e0000); // FXOSC 16 MHz * 15 / 2, with the reset core divider of two.
                Write(ClockSource, pllSource);

                // The old core clock gives a 2 µs half period, so its 410th edge and PLL lock coincide.
                RunFor(FXOSCStartupNs + 319_999);
                Equal(0, Read(ClockStatus) & (pllLock | 3u), "FIRC still drives the core one ns before PLL lock");
                CheckPins(true, false, "the last FIRC clock output pulse is high before the lock boundary");
                RunFor(1);
                Equal(pllLock | pllSource, Read(ClockStatus) & (pllLock | 3u), "PLL lock switches the core clock");
                CheckPins(false, false, "the pending FIRC edge leaves CLKOUT low at the PLL switch");
                RunFor(1599);
                CheckPins(false, false, "the divided PLL output stays low through its first half period");
                RunFor(1);
                CheckPins(true, false, "the first divided PLL edge arrives 1600 ns after lock");

                machine.Reset();
                cpu.IsHalted = true;
            }

            public void CheckFractionalPLLClockOutput()
            {
                const uint pllSource = 1, pllLock = 1 << 5;
                Write(Dividers, 1 << 16); // Core clock divides the PLL by two.
                Write(PllControl, 0x000f0610); // FIRC 96 MHz * 16 / (2 * 7).
                Write(ClockSource, pllSource);
                RunFor(373_334);
                Equal(pllLock | pllSource, Read(ClockStatus) & (pllLock | 3u), "the FIRC-derived PLL drives the system clock");
                Write(PinControlB5, 0x500);
                Write(PinControlE10, 0x200);

                CheckOutput(0x1005, "PLL divided by 16");
                CheckOutput(0x0807, "core clock divided by 8");

                void CheckOutput(uint output, string route)
                {
                    Write(ClockOutput, output);
                    RunFor(72);
                    CheckPins(false, false, $"{route}, one ns before the first edge");
                    RunFor(1);
                    CheckPins(true, true, $"{route}, first edge at 73 ns");
                    RunFor(801);
                    CheckPins(true, true, $"{route}, one ns before the twelfth edge");
                    RunFor(1);
                    CheckPins(false, false, $"{route}, twelfth edge at 875 ns");
                    Write(ClockOutput, 0);
                }
            }

            public void CheckLowPowerClocks()
            {
                scu.SetSxoscBypassClockFrequency(32_768);
                EnterLowPowerMode(0, 0x2, 0x5);
                CheckWakeup(() =>
                {
                    Equal(96_000_000, scu.SourceFrequency(1), "FIRC_DS_EN retains FIRC in DeepSleep");
                    Equal(12_000_000, scu.SourceFrequency(2), "SIRC_DS_EN retains SIRC in DeepSleep");
                    Equal(16_000_000, scu.SourceFrequency(3), "FXOSC_DS_EN retains FXOSC in DeepSleep");
                    Equal(32_768, scu.SourceFrequency(4), "SXOSC_DS_EN retains SXOSC in DeepSleep");
                    Equal(120_000_000, scu.SourceFrequency(5), "PLL_DS_EN allows lock in DeepSleep with its crystal reference");
                    Write(ExternalOscillatorControl, 0x1811);
                    Equal(0, scu.SourceFrequency(3), "active FXOSC enable does not retain it in DeepSleep");
                    Equal(0, scu.SourceFrequency(5), "PLL stops when its reference stops");
                    Equal(0x14, Read(ClockStatus), "SCU reports the oscillator validity in DeepSleep");
                });

                machine.Reset();
                EnterLowPowerMode(Standby, 0xa, 0x3);
                CheckWakeup(() =>
                {
                    Equal(0, scu.SourceFrequency(1), "FIRC stops in Standby");
                    Equal(0, scu.SourceFrequency(2), "SIRC retention for other modes does not enable it in Standby");
                    Equal(0, scu.SourceFrequency(3), "FXOSC stops in Standby");
                    Equal(32_768, scu.SourceFrequency(4), "SXOSC_STB_EN retains SXOSC in Standby");
                    Equal(0, scu.SourceFrequency(5), "PLL stops in Standby");
                    Equal(0x10, Read(ClockStatus), "SCU reports the retained SXOSC in Standby");
                    Write(SircControl, 0xe);
                    Equal(0, scu.SourceFrequency(2), "SIRC_STB_EN begins SIRC startup in Standby");
                });
            }

            private void EnterLowPowerMode(uint mode, uint sirc, uint sxosc)
            {
                Write(FircControl, 3);
                Write(SircControl, sirc);
                Write(ExternalOscillatorControl, 0x1813);
                Write(OscillatorControl, sxosc);
                Write(PllControl, 0x000e0003);
                Write(PowerControl, mode);
                Write(0x20000000, 0x20003000);
                Write(0x20000004, 0x20000101);
                Write(0x20000008, 0x20000121);
                // Stock TLib translates a branch to itself as WFI, which would re-enter DeepSleep.
                cpu.AssembleBlock(0x20000100, $@"
ldr r2, =0x{SystemControl:x}
movs r3, #4
str r3, [r2]
wfi
movs r0, #0x55
ldr r1, =0x{ResumeMarker:x}
str r0, [r1]
awake:
nop
b awake");
                bus.WriteWord(0x20000120, 0x4770); // NMI: bx lr
                Write(ResumeMarker, 0x1234);
                cpu.VectorTableOffset = 0x20000000;
            }

            private void CheckWakeup(Action checkOscillators)
            {
                RecoverableException failure = null;
                // Complete the initial WFI time grant before observing the NVIC sleep signal.
                machine.ScheduleAction(TimeInterval.FromMicroseconds(20u), _ => { });
                // Allow a retained FXOSC and PLL to complete startup after WFI.
                var observeTime = FXOSCStartupNs + 420_000;
                machine.ScheduleAction(TimeInterval.FromNanoseconds(observeTime), _ =>
                {
                    try
                    {
                        Equal(1, nvic.InDeepSleep.IsSet ? 1u : 0,
                            $"firmware reaches low-power WFI (PC {cpu.PC}, SCR 0x{Read(SystemControl):x})");
                        Equal(0, pcu.IsPowerDown ? 1u : 0, "selected mode retains the CPU and SRAM");
                        Equal(0, scu.FastBusFrequency, "fast bus clock stops in low power");
                        Equal(0, scu.SlowBusFrequency, "slow bus clock stops in low power");
                        Equal(0x1234, Read(ResumeMarker), "firmware stays in WFI");
                        checkOscillators();
                        nvic.SetPendingIRQ(2);
                    }
                    catch(RecoverableException error)
                    {
                        failure = error;
                    }
                });
                RunFor(observeTime + 100_000);
                if(failure != null)
                {
                    throw failure;
                }
                Equal(0, nvic.InDeepSleep.IsSet ? 1u : 0, "NMI leaves the low-power state");
                Equal(0x55, Read(ResumeMarker), "firmware continues after WFI");
                Equal(48_000_000, scu.FastBusFrequency, "active fast bus restored without reset");
                Equal(24_000_000, scu.SlowBusFrequency, "active slow bus restored without reset");
                Equal(0x14, Read(ClockStatus), "FIRC and retained SXOSC are ready while the stopped FXOSC restarts");
                RunFor(FXOSCStartupNs + 240_000);
                Equal(0x3c, Read(ClockStatus), "PLL locks again after wakeup without reset");
            }

            private void CheckLoopback()
            {
                // Adapt the Yuntu MCAL loopback to a bonded SCU_CLKOUT pad on the LQFP64.
                Write(0x4007d124, 1);
                Write(0x4007b018, 1);
                Write(0x40049010, 0x8011); // TCLK_IN1 drives the counter even in debug.
                Write(0x40016000, 0x300);
                Write(PinControlB5, 0x500);
                Action<uint> loopback = outputs => gpioe.OnGPIO(0, (outputs & (1u << 5)) != 0);
                gpiob.OutputsChanged += loopback;
                Equal(0, Read(0x40049008), "no timer ticks before clock output");
                Write(ExternalOscillatorControl, 0x1811);
                Write(ClockOutput, 0x203);
                RunFor(FXOSCStartupNs);
                RunFor(312);
                Equal(2, Read(0x40049008), "external timer ticks before the third rising edge");
                RunFor(1);
                Equal(3, Read(0x40049008), "third rising edge through PB5-to-PE0 loopback");
                gpiob.OutputsChanged -= loopback;
            }

            private void CheckPinControlReset()
            {
                const ulong firstPinControl = 0x40012000;
                const ulong firstIPCPinControl = 0x4007d048;
                const uint pinConfiguration = 0x103;
                Write(PinControlE10, 0x200);
                CheckPins(true, true, "both pads route the clock before PCTRL reset");
                Write(firstIPCPinControl + 4, 2);
                Equal(0, Read(PinControlB5), "PCTRLB SWREN clears the active mux");
                CheckPins(false, true, "PCTRLB SWREN disconnects only PB5");
                Write(PinControlB5, 0x500);
                Equal(0, Read(PinControlB5), "PCTRLB PCR writes are held in reset");
                Write(firstIPCPinControl + 4, 0);
                Write(PinControlB5, 0x500);
                CheckPins(true, true, "PB5 can rejoin the running output after PCTRL reset");

                for(var bank = 0; bank < 5; bank++)
                {
                    Write(firstPinControl + (ulong)bank * 0x1000 + 0x7c, pinConfiguration);
                }
                for(var bank = 0; bank < 5; bank++)
                {
                    var reset = firstIPCPinControl + (ulong)bank * 4;
                    var lastPin = firstPinControl + (ulong)bank * 0x1000 + 0x7c;
                    Equal(pinConfiguration, Read(lastPin), $"bank {bank} retains PCR31 until its own reset");
                    Write(reset, 2);
                    Equal(0, Read(lastPin), $"bank {bank} resets PCR31");
                    Write(reset, 0);
                }
            }

            public void CheckFractionalPeriods()
            {
                Write(Dividers, 0);
                Write(PllControl, 0x000e0001);
                Write(ClockSource, 1);
                RunFor(FXOSCStartupNs + 320_000);
                Write(TickReload, 3);
                Write(TickValue, 0);
                Write(TickControl, 5);
                RunFor(33);
                CheckCounter(1, 5, "one ns before first fractional expiration");
                RunFor(1);
                CheckCounter(0, CountFlag | 5, "first fractional expiration");
                Write(TickValue, 0);
                RunFor(32);
                CheckCounter(1, 5, "one ns before second fractional expiration");
                RunFor(1);
                CheckCounter(0, CountFlag | 5, "second fractional expiration");
                Write(TickValue, 0);
                RunFor(32);
                CheckCounter(1, 5, "one ns before third fractional expiration");
                RunFor(1);
                CheckCounter(0, CountFlag | 5, "third fractional expiration");
                Write(TickValue, 0);
                RunFor(3900);
                CheckCounter(0, CountFlag | 5, "fractional periods keep their phase over 3900 ns");
                Write(TickValue, 0);
                RunFor(24);
                Equal(2, Read(TickValue), "partially elapsed period before clock switch");
                Write(ClockSource, 3);
                RunFor(93);
                CheckCounter(1, 5, "one ns before expiration after clock switch");
                RunFor(1);
                CheckCounter(0, CountFlag | 5, "clock switch preserves fractional phase");
                Write(TickValue, 0);
                RunFor(83);
                Equal(3, Read(TickValue), "reload tick at the new clock");
                cpu.Clocked = false;
                RunFor(30);
                CheckCounter(3, 5, "gate freezes counter and fractional phase");
                cpu.Clocked = true;
                RunFor(249);
                CheckCounter(1, 5, "one ns before expiration after reopening the gate");
                RunFor(1);
                CheckCounter(0, CountFlag | 5, "clock gate preserves fractional phase");

                systick.Reset();
                Write(Dividers, 0x00060000); // SIRC 12 MHz divided by seven.
                Write(TickReload, 11);
                Write(TickValue, 0);
                Write(TickControl, 7);
                RunFor(6999);
                CheckPending(false, "the first divided-SIRC period has one ns left");
                RunFor(1);
                CheckPending(true, "twelve clocks at 12 MHz divided by seven take exactly 7000 ns");
                Write(InterruptState, ClearPending);

                // 100 ns at full SIRC replaces 700 ns at /7 without rounding the partial cycle.
                Write(TickValue, 0);
                RunFor(100);
                Write(Dividers, 0);
                RunFor(100);
                Write(Dividers, 0x00060000);
                RunFor(6199);
                CheckCounter(1, 7, "one ns before the /7 to /1 to /7 deadline");
                CheckPending(false, "the divider round trip cannot pend SysTick early");
                RunFor(1);
                CheckCounter(0, CountFlag | 7, "the divider round trip expires at exactly 6400 ns");
                CheckPending(true, "SysTick pends on the same tick as COUNTFLAG");
                Write(InterruptState, ClearPending);

                RunFor(3500);
                Equal(6, Read(TickValue), "half the next divided-SIRC period elapses");
                Write(Dividers, 0x00010000); // Keep the six remaining clocks and switch to SIRC divided by two.
                RunFor(999);
                CheckPending(false, "the reprogrammed divider preserves the remaining clocks until their deadline");
                RunFor(1);
                CheckPending(true, "the remaining six clocks take 1000 ns at the new rate");
            }

            private void CheckCounter(uint value, uint control, string description)
            {
                Equal(value, Read(TickValue), $"{description}, VAL");
                Equal(control, Read(TickControl), $"{description}, CTRL");
            }

            private void CheckPending(bool pending, string description)
                => Equal(pending ? TickPending : 0, Read(InterruptState) & TickPending, description);

            private void CheckPins(bool pb5, bool pe10, string description)
            {
                var actualPb5 = gpiob.IsDrivingHigh(5);
                var actualPe10 = gpioe.IsDrivingHigh(10);
                if(pb5 != actualPb5 || pe10 != actualPe10)
                {
                    throw new RecoverableException($"{description}: PB5/PE10 expected {pb5}/{pe10}, got {actualPb5}/{actualPe10}");
                }
            }

            private uint Read(ulong address) => bus.ReadDoubleWord(address);

            private void Write(ulong address, uint value) => bus.WriteDoubleWord(address, value);

            private static void RunFor(ulong nanoseconds)
                => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(nanoseconds));

            private static void Equal(ulong expected, ulong actual, string description)
            {
                if(expected != actual)
                {
                    throw new RecoverableException($"{description}: expected 0x{expected:x}, got 0x{actual:x}");
                }
            }

            private const ulong ClockSource = 0x4007c000, Dividers = 0x4007c004, ClockStatus = 0x4007c008;
            private const ulong FXOSCStartupNs = 500_000;
            private const ulong FircControl = 0x4007c010, SircControl = 0x4007c014, PowerControl = 0x4007e00c;
            private const ulong ExternalOscillatorControl = 0x4007c018, OscillatorControl = 0x4007c01c;
            private const ulong ClockOutput = 0x4007c02c, PllControl = 0x4007c020;
            private const ulong PinControlB5 = 0x40013014, PinControlE10 = 0x40016028;
            private const ulong TickControl = 0xe000e010, TickReload = 0xe000e014, TickValue = 0xe000e018;
            private const ulong InterruptState = 0xe000ed04, SystemControl = 0xe000ed10;
            private const ulong ResumeMarker = 0x1fff0000;
            private const uint CountFlag = 0x10000, TickPending = 0x04000000, ClearPending = 0x02000000;
            private const uint PowerDown = 1, Standby = 3;
            private readonly IMachine machine;
            private readonly IBusController bus;
            private readonly CortexM cpu;
            private readonly YuntuNVIC nvic;
            private readonly YuntuSysTick systick;
            private readonly YuntuSystemClock scu;
            private readonly YuntuPowerController pcu;
            private readonly YuntuGPIO gpiob, gpioe;
        }
    }
}
