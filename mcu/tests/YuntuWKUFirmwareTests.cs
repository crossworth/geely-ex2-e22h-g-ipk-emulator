using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Peripherals.IRQControllers;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuWKUFirmwareTests
    {
        public static void CheckYuntuOriginalWKU(this IMachine machine, bool bankB)
        {
            var result = new YuntuFirmwareCheck(machine);
            var (wfi, wakeChannel, spi4Initialized) = bankB
                ? (0x49834u, 7, 0x1eb7cu)
                : (0x4aa98u, 3, 0x1f458u);
            const ulong efmControl = 0x40010000, efmStatus = 0x40010004;
            const ulong dmaControl = 0x40008000, dmaRequests = 0x40008018;
            const ulong linFlexD1Interrupts = 0x4001c004, linFlexD4Interrupts = 0x4001f004;
            const ulong spi4Control = 0x4002e000, spi4TxConfig = spi4Control + 0x4, spi4Status = spi4Control + 0xc;
            const ulong etmr1Control = 0x4004a010, etmr1Modulus = 0x4004a034, etmr1Channel6Control = 0x4004a200;
            const ulong etmr1Clock = 0x4007d128, pinControlA12 = 0x40012030;
            const ulong pinControlC = 0x40014000, pinControlD = 0x40015000;
            const ulong clockSelect = 0x4007c000, clockDividers = clockSelect + 4, clockStatus = clockSelect + 8;
            const ulong pllControl = clockSelect + 0x20, originalCoreFrequency = 120_000_000, resetCoreFrequency = 48_000_000;
            const uint rtcSecondFlag = 1u << 2;
            const uint sxoscEnabledInPowerDown = 1u | (1u << 3);
            const uint clockSourceMask = 3, fircClockSource = 0, pllClockSource = 1;
            const uint fircValid = 1u << 2, fxoscValid = 1u << 3, pllLocked = 1u << 5;
            const uint resetClockDividers = 0x00010001;
            const uint flashDeepPowerDown = 1u << 31, flashIdle = 1u << 7, dmaActive = 1u << 31;
            const uint spiEnable = 1, spiMaster = 1u << 2, spiBusy = 1u << 18;
            const uint spiMode3 = 3u << 30, spiFrameSize = 0xfff, spiEightBits = 7;
            const uint spiAlt = 5u << 8;
            const uint ipcClockEnable = 1, etmrEnable = 1, etmrChannelMode = 3, etmrPwmMode = 1, backlightAlt = 2u << 8;
            const uint backlightModulus = 599; // 20 kHz from the firmware's 12 MHz eTMR counter.
            const int backlightChannel = 6;
            const uint configuredDmaChannels = 3, uartInterrupts = 0x186, pinMux = 0x700;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var etmr1 = (YuntuEnhancedTimer)machine["sysbus.etmr1"];
            var portE = (YuntuGPIO)machine["sysbus.gpioe"];
            var wku = (YuntuWakeupUnit)machine["sysbus.wku"];
            var pcu = (YuntuPowerController)machine["sysbus.pcu"];
            var rcu = (YuntuResetController)machine["sysbus.rcu"];
            var scu = (YuntuSystemClock)machine["sysbus.scu"];
            var wakeFlag = 1u << wakeChannel;
            const int wakeCycles = 2;
            var reachedWfi = false;
            var shutdownPrepared = false;
            var entered = false;
            var scheduled = 0;
            var resetCount = 0;
            uint previousReset = 0, resetFlags = 0, resetStatus = 0;
            var wokeFromPowerDown = false;
            var resetClocksRestored = false;
            (uint Seconds, uint Enable, uint Flags, ulong Frequency)? rtcBeforeWake = null;
            var restarted = false;
            var restoredCycles = 0;

            bool RegisterMatches(ulong address, uint mask, uint expected, string name, string phase = "at WFI")
            {
                var value = bus.ReadDoubleWord(address);
                if((value & mask) == expected)
                {
                    return true;
                }
                result.Fail($"{phase} {name}=0x{value:x}, expected 0x{expected:x} under mask 0x{mask:x}");
                return false;
            }

            bool SpiPadsMatch(uint mux, string phase)
                => RegisterMatches(pinControlC + 2 * sizeof(uint), pinMux, mux, "PCTRLC.PCR2 (SPI4 SCK)", phase) &&
                    RegisterMatches(pinControlC + 3 * sizeof(uint), pinMux, mux, "PCTRLC.PCR3 (SPI4 PCS0)", phase) &&
                    RegisterMatches(pinControlD + 6 * sizeof(uint), pinMux, mux, "PCTRLD.PCR6 (SPI4 SOUT)", phase) &&
                    RegisterMatches(pinControlD + 7 * sizeof(uint), pinMux, mux, "PCTRLD.PCR7 (SPI4 SIN)", phase);

            bool BacklightStopped()
            {
                if(etmr1.GetPadOutput(backlightChannel) != null)
                {
                    result.Fail("at WFI eTMR1 channel 6 still drives its PWM output");
                    return false;
                }
                // A closed peripheral bus gate would make the remaining register reads fault.
                return (bus.ReadDoubleWord(etmr1Clock) & ipcClockEnable) == 0 ||
                    (RegisterMatches(etmr1Control, etmrEnable, 0, "eTMR1.CTRL.EN") &&
                     RegisterMatches(etmr1Channel6Control, etmrChannelMode, 0, "eTMR1.CH6_CTRL.MODE") &&
                     RegisterMatches(etmr1Modulus, uint.MaxValue, 0, "eTMR1.MOD"));
            }

            bool BacklightPwmConfigured(string phase)
                => RegisterMatches(pinControlA12, pinMux, backlightAlt, "PCTRLA.PCR12 (backlight PWM)", phase) &&
                    RegisterMatches(etmr1Clock, ipcClockEnable, ipcClockEnable, "IPC.CTRL74.CLKEN", phase) &&
                    RegisterMatches(etmr1Control, etmrEnable, etmrEnable, "eTMR1.CTRL.EN", phase) &&
                    RegisterMatches(etmr1Channel6Control, etmrChannelMode, etmrPwmMode, "eTMR1.CH6_CTRL.MODE", phase) &&
                    RegisterMatches(etmr1Modulus, uint.MaxValue, backlightModulus, "eTMR1.MOD", phase);

            bool CoreClockMatches(ulong expected, string phase)
            {
                var actual = scu.CoreClockFrequency;
                if(actual == expected)
                {
                    return true;
                }
                result.Fail($"{phase} core clock={actual} Hz, expected {expected} Hz");
                return false;
            }

            bool PllClockMatches(string phase)
                => RegisterMatches(clockSelect, clockSourceMask, pllClockSource, "SCU.CLKS", phase) &&
                    RegisterMatches(clockStatus, clockSourceMask | pllLocked, pllClockSource | pllLocked, "SCU.STS", phase) &&
                    CoreClockMatches(originalCoreFrequency, phase);

            cpu.AddHook(wfi, (_, _) =>
            {
                if(reachedWfi)
                {
                    return;
                }
                reachedWfi = true;
                shutdownPrepared = PllClockMatches("at WFI") &&
                    RegisterMatches(clockSelect + SXOSCControl, sxoscEnabledInPowerDown, sxoscEnabledInPowerDown, "SCU.SXOSC_CTRL") &&
                    RegisterMatches(efmControl, flashDeepPowerDown, flashDeepPowerDown, "EFM.CTRL") &&
                    RegisterMatches(efmStatus, flashIdle, flashIdle, "EFM.STS") &&
                    RegisterMatches(dmaControl, dmaActive, 0, "DMA0.CTRL") &&
                    RegisterMatches(dmaRequests, configuredDmaChannels, 0, "DMA0.REQEN") &&
                    RegisterMatches(linFlexD1Interrupts, uartInterrupts, 0, "LINFlexD1.LINIER") &&
                    RegisterMatches(linFlexD4Interrupts, uartInterrupts, 0, "LINFlexD4.LINIER") &&
                    RegisterMatches(spi4Control, spiEnable, 0, "SPI4.CTRL.EN") &&
                    RegisterMatches(spi4Status, spiBusy, 0, "SPI4.STS.BUSY") &&
                    SpiPadsMatch(0, "at WFI") &&
                    RegisterMatches(pinControlA12, pinMux, 0, "PCTRLA.PCR12 (backlight PWM)") &&
                    BacklightStopped() &&
                    RegisterMatches(pinControlC + 8 * sizeof(uint), pinMux, 0, "PCTRLC.PCR8") &&
                    RegisterMatches(pinControlC + 9 * sizeof(uint), pinMux, 0, "PCTRLC.PCR9") &&
                    RegisterMatches(pinControlC + 14 * sizeof(uint), pinMux, 0, "PCTRLC.PCR14") &&
                    RegisterMatches(pinControlC + 15 * sizeof(uint), pinMux, 0, "PCTRLC.PCR15");
            });

            void ObservePowerDown(bool active)
            {
                if(!active || entered)
                {
                    return;
                }
                entered = true;
                if(!shutdownPrepared)
                {
                    result.Fail($"PowerDown followed WFI={reachedWfi} with peripheral shutdown checks incomplete");
                    return;
                }
                if(scu.FastBusFrequency != 0 || scu.SlowBusFrequency != 0 || scu.SourceFrequency(5) != 0)
                {
                    result.Fail($"in PowerDown fast bus={scu.FastBusFrequency} Hz, slow bus={scu.SlowBusFrequency} Hz, PLL={scu.SourceFrequency(5)} Hz");
                    return;
                }
                if(wku.ReadByte(3) != 0x13 || wku.ReadByte(7) != 0x12)
                {
                    result.Fail("original firmware did not arm the expected WKU3 and WKU7 edges");
                    return;
                }
                previousReset = rcu.ReadDoubleWord(0);
                machine.ScheduleAction(TimeInterval.FromMilliseconds(10u), _ =>
                {
                    portE.OnGPIO(9, false);
                    wku.OnGPIO(7, true); // The original driver arms only the falling edge.
                });
                machine.ScheduleAction(TimeInterval.FromMilliseconds(20u), _ =>
                {
                    if(!pcu.IsPowerDown || wku.ReadDoubleWord(0x20) != 0)
                    {
                        result.Fail("rising WKU7 changed the original firmware's PowerDown state");
                        return;
                    }
                    var start = ObserveRTC(machine, $"WKU{wakeChannel} in PowerDown");
                    machine.ScheduleAction(TimeInterval.FromSeconds(1), _ =>
                    {
                        var end = ObserveRTC(machine, $"WKU{wakeChannel} before the wake edge");
                        if(!pcu.IsPowerDown || start.Enable != 1 || end.Enable != 1 ||
                            end.Seconds != start.Seconds + 1 || (end.Flags & rtcSecondFlag) == 0 ||
                            end.Frequency != 32_768)
                        {
                            result.Fail("the original RTC did not count one second in PowerDown with SXOSC retained");
                            return;
                        }
                        rtcBeforeWake = end;
                        wku.OnGPIO(wakeChannel, wakeChannel == 3);
                    });
                });
            }

            void ObserveReset(IMachine _)
            {
                resetCount++;
                resetFlags = wku.ReadDoubleWord(0x20);
                resetStatus = rcu.ReadDoubleWord(0);
                wokeFromPowerDown = rcu.WasPowerDownWake;
                if(wokeFromPowerDown)
                {
                    // MachineReset runs after the peripherals reset and before the next guest instruction.
                    const string phase = "at the wake reset";
                    var rtcAfterWake = ObserveRTC(machine, $"WKU{wakeChannel} {phase}");
                    if(rtcBeforeWake is not { } before || rtcAfterWake.Enable != before.Enable ||
                        rtcAfterWake.Flags != before.Flags || rtcAfterWake.Frequency != 32_768 ||
                        unchecked(rtcAfterWake.Seconds - before.Seconds) > 1)
                    {
                        result.Fail("the PowerDown wake reset did not retain RTC.SEC, EN and INTF");
                    }
                    resetClocksRestored = RegisterMatches(clockSelect, clockSourceMask, fircClockSource, "SCU.CLKS", phase) &&
                        RegisterMatches(clockSelect + SXOSCControl, sxoscEnabledInPowerDown, sxoscEnabledInPowerDown, "SCU.SXOSC_CTRL", phase) &&
                        RegisterMatches(clockDividers, uint.MaxValue, resetClockDividers, "SCU.DIV", phase) &&
                        RegisterMatches(pllControl, uint.MaxValue, 0, "SCU.PLL_CTRL", phase) &&
                        RegisterMatches(clockStatus, clockSourceMask | fircValid | fxoscValid | pllLocked, fircValid, "SCU.STS", phase) &&
                        CoreClockMatches(resetCoreFrequency, phase);
                }
            }

            cpu.AddHook(bankB ? SchedulerB : SchedulerA, (_, _) =>
            {
                scheduled++;
                var phase = $"at scheduler entry {scheduled}";
                if(!PllClockMatches(phase) || !BacklightPwmConfigured(phase) || scheduled == 1)
                {
                    return;
                }
                if(!entered || resetCount != scheduled - 1 || !wokeFromPowerDown || !resetClocksRestored ||
                    resetFlags != wakeFlag || resetStatus != previousReset)
                {
                    result.Fail($"entered={entered}, resets={resetCount}, wake={wokeFromPowerDown}, " +
                        $"clock reset={resetClocksRestored}, PFR=0x{resetFlags:x}, RSSR=0x{resetStatus:x}");
                    return;
                }
                restarted = true;
                var cycle = resetCount;
                Console.WriteLine("Original firmware released PA12 in PowerDown and restored eTMR1 PWM on startup");
                machine.ScheduleAction(TimeInterval.FromSeconds(1), _ =>
                {
                    if(restoredCycles < cycle)
                    {
                        result.Fail($"no SPI4 initialization after wake {cycle} (PC=0x{cpu.PC.RawValue:x})");
                    }
                });
            });
            cpu.AddHook(spi4Initialized, (_, _) =>
            {
                if(!restarted)
                {
                    return;
                }
                restarted = false;
                if(resetCount != restoredCycles + 1 || scheduled != resetCount + 1)
                {
                    result.Fail($"SPI4 initialized in an unexpected boot (resets={resetCount}, scheduler entries={scheduled})");
                    return;
                }
                const string phase = "after wake SPI4 initialization";
                var spiRestored = RegisterMatches(spi4Control, spiEnable | spiMaster, spiEnable, "SPI4.CTRL", phase) &&
                    RegisterMatches(spi4TxConfig, spiMode3 | spiFrameSize, spiMode3 | spiEightBits, "SPI4.TXCFG", phase) &&
                    SpiPadsMatch(spiAlt, phase);
                if(spiRestored)
                {
                    machine.ScheduleAction(TimeInterval.FromMicroseconds(1u), _ =>
                    {
                        var resumed = ObserveRTC(machine, $"WKU{wakeChannel} after firmware startup");
                        if(rtcBeforeWake is not { } before || resumed.Enable != 1 || resumed.Frequency != 32_768 ||
                            unchecked(resumed.Seconds - before.Seconds) > 1)
                        {
                            result.Fail("the original firmware lost the retained RTC value on restart");
                            return;
                        }
                        if(++restoredCycles == wakeCycles)
                        {
                            result.Pass($"Original firmware returned to FreeRTOS and restored SPI4 through WKU{wakeChannel} twice");
                            return;
                        }
                        reachedWfi = shutdownPrepared = entered = false;
                        rtcBeforeWake = null;
                        wku.OnGPIO(3, false);
                        wku.OnGPIO(7, false);
                        RequestPowerDown();
                    });
                }
            });
            void RequestPowerDown() => machine.ScheduleAction(TimeInterval.FromSeconds(1), _ => portE.OnGPIO(9, true));
            RequestPowerDown();
            pcu.PowerDown.AddStateChangedHook(ObservePowerDown);
            machine.MachineReset += ObserveReset;
            result.Run(expectedResets: wakeCycles);
        }

        public static void CheckYuntuOriginalPowerDownCancellation(this IMachine machine, bool bankB)
        {
            var result = new YuntuFirmwareCheck(machine);
            var (sampleInput, requestReset, decodeEntry, decodeReturn) = bankB
                ? (0x1cb44u, 0x1cb52u, 0x2cf4cu, 0x2d14au)
                : (0x1d420u, 0x1d42eu, 0x2dbe8u, 0x2dde6u);
            const int powerInput = 9;
            const long pinInput = 0x10, wakeFlags = 0x20, resetPinControl = 0x24;
            const uint resetPinWakeEnable = 1, softwareReset = 1u << 8;
            const uint diagnosticByte = 0x1ffffd20, softwareResetDiagnostic = 0x20;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var portE = (YuntuGPIO)machine["sysbus.gpioe"];
            var nvic = (YuntuNVIC)machine["sysbus.nvic"];
            var wku = (YuntuWakeupUnit)machine["sysbus.wku"];
            var pcu = (YuntuPowerController)machine["sysbus.pcu"];
            var rcu = (YuntuResetController)machine["sysbus.rcu"];
            var injected = false;
            var enteredLowPower = false;
            var clearedResetWake = false;
            var scheduled = 0;
            var resets = 0;
            uint resetStatus = 0, flagsAtReset = 0;
            uint? statusBeforeDecode = null;
            (uint Status, byte Code)? decodedReset = null;
            (uint Seconds, uint Enable, uint Flags, ulong Frequency)? rtcBeforeReset = null, rtcAtReset = null;

            void CheckCompleted()
            {
                if(scheduled < 2)
                {
                    return;
                }
                if(!injected || enteredLowPower || !clearedResetWake || scheduled != 2 || resets != 1 ||
                    resetStatus != softwareReset || flagsAtReset != 0)
                {
                    result.Fail($"injected={injected}, lowPower={enteredLowPower}, " +
                        $"clearedResetWake={clearedResetWake}, schedules={scheduled}, resets={resets}, " +
                        $"RSSR=0x{resetStatus:x}, PFR=0x{flagsAtReset:x}");
                    return;
                }
                if(!decodedReset.HasValue)
                {
                    return;
                }
                var decoded = decodedReset.Value;
                if(statusBeforeDecode != softwareReset || decoded.Status != 0 || decoded.Code != softwareResetDiagnostic)
                {
                    result.Fail($"RSSR before decode=0x{statusBeforeDecode:x}, " +
                        $"RSSR after decode=0x{decoded.Status:x}, diagnostic=0x{decoded.Code:x}");
                    return;
                }
                result.Pass("Original firmware canceled PowerDown, restarted FreeRTOS and decoded SYSRESETREQ");
            }

            cpu.AddHook(sampleInput, (_, _) =>
            {
                if(injected)
                {
                    return;
                }
                if((portE.ReadDoubleWord(pinInput) & (1u << powerInput)) == 0 ||
                    (wku.ReadDoubleWord(resetPinControl) & resetPinWakeEnable) == 0 ||
                    wku.ReadByte(3) != 0x13 || wku.ReadByte(7) != 0x12)
                {
                    result.Fail("PE9 or wake inputs were unarmed before the final power check");
                    return;
                }
                injected = true;
                portE.OnGPIO(powerInput, false);
            });
            cpu.AddHook(requestReset, (_, _) =>
            {
                if(injected)
                {
                    clearedResetWake = (wku.ReadDoubleWord(resetPinControl) & resetPinWakeEnable) == 0;
                    rtcBeforeReset = ObserveRTC(machine, "PE9 before SYSRESETREQ");
                }
            });
            nvic.InDeepSleep.AddStateChangedHook(active => enteredLowPower |= injected && active);
            pcu.PowerDown.AddStateChangedHook(active => enteredLowPower |= injected && active);
            machine.MachineReset += _ =>
            {
                resets++;
                resetStatus = rcu.ReadDoubleWord(0);
                flagsAtReset = wku.ReadDoubleWord(wakeFlags);
                if(portE.IsExternalHigh(powerInput))
                {
                    result.Fail("software reset raised the external PE9 input");
                    return;
                }
                var retained = ObserveRTC(machine, "PE9 at software reset");
                if(rtcBeforeReset is not { } before || before.Enable != 1 || before.Frequency != 32_768 ||
                    retained.Enable != before.Enable || retained.Frequency != before.Frequency ||
                    retained.Flags != before.Flags || unchecked(retained.Seconds - before.Seconds) > 1)
                {
                    result.Fail("SYSRESETREQ after PE9 fell did not retain RTC and SXOSC");
                    return;
                }
                rtcAtReset = retained;
            };
            cpu.AddHook(bankB ? SchedulerB : SchedulerA, (_, _) =>
            {
                scheduled++;
                if(scheduled == 2)
                {
                    if((portE.ReadDoubleWord(pinInput) & (1u << powerInput)) != 0)
                    {
                        result.Fail("PE9 did not stay low through firmware startup");
                        return;
                    }
                    var resumed = ObserveRTC(machine, "PE9 at second scheduler entry");
                    if(rtcAtReset is not { } retained || resumed.Enable != retained.Enable ||
                        resumed.Frequency != retained.Frequency || unchecked(resumed.Seconds - retained.Seconds) > 1)
                    {
                        result.Fail("firmware lost the retained RTC after canceling PowerDown");
                        return;
                    }
                }
                CheckCompleted();
            });
            cpu.AddHook(decodeEntry, (_, _) =>
            {
                if(injected && resets == 1 && !statusBeforeDecode.HasValue)
                {
                    statusBeforeDecode = rcu.ReadDoubleWord(0);
                }
            });
            // Both original decoders encode SW as 0x20 and clear the sampled RSSR bits by writing them back.
            cpu.AddHook(decodeReturn, (_, _) =>
            {
                if(statusBeforeDecode.HasValue && !decodedReset.HasValue)
                {
                    decodedReset = (rcu.ReadDoubleWord(0), bus.ReadByte(diagnosticByte));
                    CheckCompleted();
                }
            });
            machine.ScheduleAction(TimeInterval.FromSeconds(1), _ => portE.OnGPIO(powerInput, true));
            result.Run();
        }

        private static (uint Seconds, uint Enable, uint Flags, ulong Frequency) ObserveRTC(IMachine machine, string phase)
        {
            // Sample from host callbacks so the RTC bus gate can stay in its firmware-selected state.
            const int rtcSeconds = 0, rtcEnable = 0x10, rtcFlags = 0x18;
            const int rtcClockControl = 96 * sizeof(uint), sxoscSource = 4;
            var rtc = (YuntuRTC)machine["sysbus.rtc"];
            var ipc = (YuntuIPC)machine["sysbus.ipc"];
            var scu = (YuntuSystemClock)machine["sysbus.scu"];
            var seconds = rtc.ReadDoubleWord(rtcSeconds);
            var enable = rtc.ReadDoubleWord(rtcEnable);
            var flags = rtc.ReadDoubleWord(rtcFlags);
            var frequency = scu.SourceFrequency(sxoscSource);
            Console.WriteLine($"Original RTC through {phase} at {machine.ClockSource.CurrentValue.Ticks} ns " +
                $"SEC={seconds}, EN={enable}, INTF=0x{flags:x}, IPC.CTRL96=0x{ipc.ReadDoubleWord(rtcClockControl):x}, " +
                $"SCU.SXOSC_CTRL=0x{scu.ReadDoubleWord(SXOSCControl):x}, SXOSC={frequency} Hz");
            return (seconds, enable, flags, frequency);
        }

        private const int SXOSCControl = 0x1c;
        private const uint SchedulerA = 0x52484, SchedulerB = 0x51220;
    }
}
