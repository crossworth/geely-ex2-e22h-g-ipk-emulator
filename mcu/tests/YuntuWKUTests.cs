using System;
using System.Collections.Generic;
using System.Linq;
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
    public static class YuntuWKUTests
    {
        public static void CheckYuntuWKU(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var test = new WakeupFixture(machine);
            test.CheckResetPinRegister();
            test.CheckStaticMode();
            test.CheckPulledUpPackagePad();
            Console.WriteLine("WKU4 latches the first falling edge from an undriven PE3 pull-up");
            test.SetPowerDownDetection(true);
            test.CheckFilterRearmAtDeadline();
            test.CheckFilterDeadlineWithOtherClockStopping();
            test.CheckFilterClocksAndFlags();
            test.CheckFilterBypassWithoutClocks();
            Console.WriteLine("WKU filter and pin flag checks passed");
            test.CheckPackagePad();
            Console.WriteLine("PE3 reached WKU4 through the package pad");
            test.CheckFilterCancellationOnExit();
            test.CheckResetValue();
            Console.WriteLine("WKU RPCR checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuWKUFlagLoadMultiple(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new WakeupFixture(machine).CheckFlagLoadMultiple();
            Console.WriteLine("WKU LDMIA and STMIA access PCR28-31 and PFR once each and acknowledge only WKU31");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuWKUPowerDown(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new WakeupFixture(machine).CheckPowerDownWake();
            Console.WriteLine("WKU qualified pin wake preserves the retained SRAM and registers");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuWKUResetPinWake(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new WakeupFixture(machine).CheckQualifiedResetPinWake();
            Console.WriteLine("WKU WURPE gates the qualified RESET_b wake event");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuWKUPackageResetPinWake(this IMachine machine, bool enabled)
        {
            Environment.ExitCode = 1;
            var test = new WakeupFixture(machine);
            test.CheckPackageResetPinWake(enabled);
            Console.WriteLine($"PA5 at reset-default mux: WKU.WURPE={enabled} controls wake and reset-vector execution");
            if(enabled)
            {
                machine.Reset();
                test.CheckPackageResetPinWake(enabled, filtered: true);
                Console.WriteLine("WKU RESET_b filter rejects a short pulse and qualifies a stable release");
                Console.WriteLine("WKU RESET_b qualifies on time when the other filter clock stops");
            }
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuWKUGuestAcknowledgement(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new WakeupFixture(machine).CheckGuestAcknowledgement();
            Console.WriteLine("Guest acknowledges only its retained WKU wake flag after reset");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuWKUGuestGateFault(this IMachine machine)
        {
            Environment.ExitCode = 1;
            new WakeupFixture(machine).CheckGuestGateFault();
            Console.WriteLine("WKU guest PCR write faults with a closed IPC98 gate and succeeds after reopening");
            Environment.ExitCode = 0;
        }

        private sealed class WakeupFixture
        {
            public WakeupFixture(IMachine machine)
            {
                ((YuntuSystemClock)machine["sysbus.scu"]).SetSxoscBypassClockFrequency(32_768);
                this.machine = machine;
                bus = machine.SystemBus;
                wku = (YuntuWakeupUnit)machine["sysbus.wku"];
                gpioe = (YuntuGPIO)machine["sysbus.gpioe"];
            }

            public void CheckResetPinRegister()
            {
                Expect(bus.ReadDoubleWord(Rpcr) == RpcrReset, "RPCR power-on value");
                bus.WriteDoubleWord(Rpcr, uint.MaxValue);
                Expect(bus.ReadDoubleWord(Rpcr) == RpcrMask, "RPCR masks reserved bits on word write");
                Expect(bus.ReadByte(Rpcr) == RpcrMask, "RPCR byte read");
                bus.WriteByte(Rpcr, 0xf8);
                Expect(bus.ReadDoubleWord(Rpcr) == 8, "RPCR masks reserved bits on byte write");
                Expect(Pending == 0 && !wku.IRQ.IsSet, "RPCR writes keep PFR and IRQ clear");
                bus.WriteDoubleWord(Rpcr, RpcrReset);
            }

            public void CheckStaticMode()
            {
                wku.WriteByte(5, 0x11);
                wku.WriteByte(6, 0x15);
                wku.OnGPIO(5, true);
                wku.OnGPIO(6, true);
                RunFor(1000);
                Expect(Pending == 0 && !wku.IRQ.IsSet, "active-mode edges do not set PFR or IRQ");
                Expect(wku.ReadByte(5) == 0x11 && wku.ReadByte(6) == 0x15,
                    "PCR configuration remains readable in static mode");
                wku.WriteByte(5, 0);
                wku.WriteByte(6, 0);
            }

            public void SetPowerDownDetection(bool enabled) => wku.OnGPIO(PowerStateInput, enabled);

            public void CheckPulledUpPackagePad()
            {
                const int pad = 3, channel = 4;
                const ulong portEInput = 0x40011410;
                const uint gpioWithPullUp = 0x103;
                const byte fallingInterrupt = 0x12, flag = 1 << channel;
                bus.WriteDoubleWord(PinControlE3, gpioWithPullUp);
                Expect((bus.ReadDoubleWord(portEInput) & (1u << pad)) != 0, "the internal pull-up holds undriven PE3 high");
                wku.WriteByte(channel, fallingInterrupt);
                SetPowerDownDetection(true);
                Expect(Pending == 0 && !wku.IRQ.IsSet, "entering PowerDown with PE3 already high leaves WKU4 idle");

                gpioe.OnGPIO(pad, false);
                Expect(Pending == flag && wku.IRQ.IsSet, "the first external low on the pulled-up pad sets WKU4 PFR and IRQ");

                SetPowerDownDetection(false);
                wku.WriteByte(PinFlags, flag);
                wku.WriteByte(channel, 0);
                gpioe.ReleaseExternalInput(pad);
                bus.WriteDoubleWord(PinControlE3, 0);
            }

            public void CheckFilterRearmAtDeadline()
            {
                const int pin = 29;
                const ulong sircFrequency = 12_000_000, filterCycles = 2, filterWindow = 167;
                const uint flag = 1u << pin;
                const byte risingFilteredInterrupt = 0x15;
                // Register the input callback before the WKU timer so it can rearm the filter at the old deadline.
                var inputChange = new LimitTimer(machine.ClockSource, sircFrequency, wku, "WKU input rearm",
                    limit: filterCycles, workMode: WorkMode.OneShot, eventEnabled: true);
                var rearmed = false;
                inputChange.LimitReached += () =>
                {
                    wku.OnGPIO(pin, false);
                    wku.OnGPIO(pin, true);
                    rearmed = true;
                };
                wku.WriteByte(pin, risingFilteredInterrupt);
                inputChange.Enabled = true;
                wku.OnGPIO(pin, true);
                try
                {
                    RunFor(filterWindow);
                    Expect(rearmed, "the input callback rearms qualification at the old deadline");
                    Expect(Pending == 0 && !wku.IRQ.IsSet, "the queued expiry cannot qualify the newly rearmed edge");
                    RunFor(filterWindow - 1);
                    Expect(Pending == 0, "the rearmed candidate waits a full new window");
                    RunFor(1);
                    Expect(Pending == flag && wku.IRQ.IsSet, "the rearmed rising edge sets PFR and IRQ at the new deadline");
                }
                finally
                {
                    inputChange.Enabled = false;
                    wku.WriteByte(pin, 0);
                    wku.OnGPIO(pin, false);
                    wku.WriteDoubleWord(PinFlags, flag);
                }
            }

            public void CheckFilterDeadlineWithOtherClockStopping()
            {
                const int pin = 28;
                const uint flag = 1u << pin;
                const byte risingFilteredInterrupt = 0x15;
                const ulong sircFrequency = 12_000_000, sxoscFrequency = 32_768, filterWindow = 167;
                var scu = (YuntuSystemClock)machine["sysbus.scu"];
                bus.WriteDoubleWord(OscillatorControl, 9);
                Expect(scu.SourceFrequency(4) == sxoscFrequency, "SXOSC is running before the SIRC filter test");

                // Queue the clock change before the filter's callback at the same deadline.
                var clockChange = new LimitTimer(machine.ClockSource, sircFrequency, wku, "WKU concurrent clock stop",
                    limit: 2, workMode: WorkMode.OneShot, eventEnabled: true);
                clockChange.LimitReached += () => scu.SetSxoscBypassClockFrequency(0);
                wku.WriteByte(pin, risingFilteredInterrupt);
                clockChange.Enabled = true;
                wku.OnGPIO(pin, true);
                try
                {
                    RunFor(filterWindow - 1);
                    Expect(Pending == 0, "the SIRC filter waits until its second cycle");
                    RunFor(1);
                    Expect(scu.SourceFrequency(4) == 0, "the unrelated SXOSC clock stops at the deadline");
                    Expect(Pending == flag && wku.IRQ.IsSet, "stopping SXOSC does not rearm an expiring SIRC filter");
                }
                finally
                {
                    clockChange.Enabled = false;
                    wku.WriteByte(pin, 0);
                    wku.OnGPIO(pin, false);
                    wku.WriteDoubleWord(PinFlags, flag);
                    scu.SetSxoscBypassClockFrequency(sxoscFrequency);
                }
            }

            public void CheckFilterClocksAndFlags()
            {
                bus.WriteDoubleWord(OscillatorControl, 9);
                bus.WriteDoubleWord(WkuBase, 0x000d1f15);
                wku.OnGPIO(0, true);
                RunFor(100);
                wku.OnGPIO(0, false);
                RunFor(1000);
                Expect(Pending == 0 && !wku.IRQ.IsSet, "SIRC rejects a short input pulse");

                wku.OnGPIO(0, true);
                wku.OnGPIO(1, true);
                wku.OnGPIO(2, true);
                RunFor(160);
                Expect(Pending == 0, "before first SIRC qualification");
                RunFor(20);
                Expect(Pending == 1 && wku.IRQ.IsSet, "SIRC qualifies before SXOSC");
                bus.WriteDoubleWord(Rpcr, RpcrMask);
                Expect(Pending == 1 && wku.IRQ.IsSet, "RPCR writes preserve a pending pin flag and IRQ");
                bus.WriteByte(WkuBase, 0x10); // Disable WUPE while preserving WUPIE.
                Expect(Pending == 1 && wku.IRQ.IsSet, "disarming a pin does not clear its pending wake flag");
                bus.WriteByte(WkuBase, 0);
                Expect(Pending == 1 && !wku.IRQ.IsSet, "masking the wake interrupt leaves the pending flag intact");
                wku.WriteByte(PinFlags, 1);
                Expect(Pending == 0 && !wku.IRQ.IsSet, "PFR byte write clears the SIRC pin flag");
                Expect(bus.ReadDoubleWord(Rpcr) == RpcrMask, "PFR write preserves RPCR");
                bus.WriteDoubleWord(Rpcr, RpcrReset);

                RunFor(60_000);
                Expect(Pending == 0, "before SXOSC qualification");
                RunFor(1000);
                Expect(Pending == 6 && wku.IRQ.IsSet, "SXOSC qualifies both inputs");
                wku.WriteByte(PinFlags, 2);
                Expect(Pending == 4 && !wku.IRQ.IsSet, "WUPIE gates the interrupt independently of the pin flag");
                wku.OnGPIO(1, false);
                RunFor(32_000);
                bus.WriteDoubleWord(OscillatorControl, 0);
                RunFor(200_000);
                Expect(Pending == 4 && !wku.IRQ.IsSet, "stopped SXOSC suspends qualification");
                bus.WriteDoubleWord(OscillatorControl, 9);
                RunFor(29_035);
                Expect(Pending == 4, "one nanosecond before the remaining SXOSC qualification time");
                RunFor(1);
                Expect(Pending == 6 && wku.IRQ.IsSet, "falling input finishes qualification after resuming SXOSC");

                bus.WriteDoubleWord(WkuBase + PinFlags, uint.MaxValue);
                bus.WriteDoubleWord(WkuBase + 0x1c, 0x1d000000);
                wku.OnGPIO(31, true);
                RunFor(20_000);
                bus.WriteDoubleWord(OscillatorControl, 0);
                RunFor(60_000);
                Expect(Pending == 0, "pin 31 remains unqualified while SXOSC stops");
                wku.WriteByte(31, 0);
                wku.WriteByte(31, 0x1d);
                bus.WriteDoubleWord(OscillatorControl, 9);
                RunFor(80_000);
                Expect(Pending == 0 && !wku.IRQ.IsSet, "reconfiguring pin 31 discarded its incomplete filter interval");
                wku.OnGPIO(31, false);
                RunFor(80_000);
                Expect(Pending == 0, "pin 31 ignores a falling edge");
                wku.OnGPIO(31, true);
                RunFor(80_000);
                Expect(Pending == 0x80000000 && wku.IRQ.IsSet, "qualified rising edge sets the highest PFR bit");
                wku.WriteByte(PinFlags + 3, 0x80);
                Expect(Pending == 0 && !wku.IRQ.IsSet, "high PFR byte clears the pin 31 flag and IRQ");
            }

            public void CheckPackagePad()
            {
                bus.WriteDoubleWord(PinControlE3, 0x102);
                gpioe.OnGPIO(3, true);
                Expect(Pending == 0 && !wku.IRQ.IsSet, "PE3 has no wakeup flag before channel configuration");
                wku.WriteByte(4, 0x11);
                gpioe.OnGPIO(3, false);
                gpioe.OnGPIO(2, true);
                Expect(Pending == 0 && !wku.IRQ.IsSet, "falling PE3 and rising PE2 do not trigger WKU4");
                gpioe.OnGPIO(3, true);
                Expect(Pending == 0x10 && wku.IRQ.IsSet, "rising PE3 reaches WKU4");
                wku.WriteByte(PinFlags, 0x10);
                Expect(Pending == 0 && !wku.IRQ.IsSet, "WKU4 flag and IRQ clear together");
            }

            public void CheckFilterBypassWithoutClocks()
            {
                const int pin = 30;
                const ulong sircControl = 0x4007c014;
                const uint flag = 1u << pin;
                var pcu = (YuntuPowerController)machine["sysbus.pcu"];
                pcu.WriteDoubleWord(0xc, 1);
                pcu.OnGPIO(0, true);
                Expect(pcu.IsPowerDown, "the filter bypass check uses the effective PowerDown clocks");
                wku.WriteByte(pin, 0x0d); // Mask the interrupt so both edges can be tested without resetting.
                wku.OnGPIO(pin, true);
                RunFor(20_000);
                bus.WriteDoubleWord(OscillatorControl, 0);
                Expect(Pending == 0, "SIRC alone keeps a suspended SXOSC candidate filtered");
                bus.WriteDoubleWord(sircControl, 0);
                Expect(Pending == flag, "stopping both filter clocks qualifies the pending edge immediately");
                bus.WriteDoubleWord(WkuBase + PinFlags, flag);
                wku.OnGPIO(pin, false);
                wku.OnGPIO(pin, true);
                Expect(Pending == flag, "a fresh edge bypasses the filter while both clocks are stopped");
                bus.WriteDoubleWord(WkuBase + PinFlags, flag);
                wku.WriteByte(pin, 0);
                bus.WriteDoubleWord(sircControl, 0xf);
                bus.WriteDoubleWord(OscillatorControl, 9);
                pcu.OnGPIO(0, false);
                SetPowerDownDetection(true);
            }

            public void CheckFilterCancellationOnExit()
            {
                wku.WriteByte(8, 0x15);
                wku.OnGPIO(8, true);
                RunFor(80);
                SetPowerDownDetection(false);
                RunFor(1000);
                SetPowerDownDetection(true);
                RunFor(1000);
                Expect(Pending == 0 && !wku.IRQ.IsSet, "leaving PowerDown discards the incomplete filter interval");
                wku.OnGPIO(8, false);
                RunFor(200);
                wku.OnGPIO(8, true);
                RunFor(200);
                Expect(Pending == 1u << 8 && wku.IRQ.IsSet, "a fresh qualified edge is detected after reentry");
                SetPowerDownDetection(false);
            }

            public void CheckResetValue()
            {
                bus.WriteDoubleWord(Rpcr, 1);
                machine.Reset();
                Expect(bus.ReadDoubleWord(Rpcr) == RpcrReset, "RPCR reset value after machine reset");
            }

            public void CheckPowerDownWake()
            {
                var pcu = (YuntuPowerController)machine["sysbus.pcu"];
                var rcu = (YuntuResetController)machine["sysbus.rcu"];
                const uint retainedStart = 0x1fffc000, retainedEnd = 0x20003ffc;
                const uint discardedStart = retainedStart - 4, discardedEnd = retainedEnd + 4;
                const uint retainedWord = 0x5a5a5a5a;
                const uint registerFileDR0 = 0x40061000, savedWakeMarker = 0x55;
                const int channel = 7;
                const byte pinControl = 0x1e; // Falling edge, SXOSC digital filter and interrupt.

                LoadPowerDownFirmware();
                foreach(var address in new[] { retainedStart, retainedEnd, discardedStart, discardedEnd })
                {
                    bus.WriteDoubleWord(address, retainedWord);
                }
                bus.WriteDoubleWord(registerFileDR0, savedWakeMarker);
                bus.WriteDoubleWord(0x4007e00c, 1); // PCU.CTRL.RPMEN selects PowerDown with SLEEPDEEP.
                bus.WriteDoubleWord(OscillatorControl, 9); // Enable SXOSC and retain it in PowerDown.
                bus.WriteDoubleWord(Rpcr, 1);
                wku.OnGPIO(channel, true);
                bus.WriteByte(WkuBase + channel, pinControl);
                var previousResetStatus = rcu.ReadDoubleWord(0);

                var entered = false;
                var rejected = false;
                var resets = 0;
                void CountReset(IMachine _) => resets++;

                // Let Renode complete WFI entry before checking the sleep signal.
                At(20, () => { });
                At(100, () =>
                {
                    entered = pcu.IsPowerDown && bus.ReadDoubleWord(BootCount) == 1;
                    wku.OnGPIO(channel, false);
                });
                At(125, () => wku.OnGPIO(channel, true));
                At(200, () =>
                {
                    rejected = pcu.IsPowerDown && resets == 0 && Pending == 0;
                    wku.OnGPIO(channel, false);
                });
                machine.MachineReset += CountReset;
                try
                {
                    RunFor(350_000);
                }
                finally
                {
                    machine.MachineReset -= CountReset;
                }

                Expect(entered, "firmware enters PowerDown with the wake IRQ masked in the NVIC");
                Expect(rejected, "filter rejects a 25 us low pulse in PowerDown");
                Expect(resets == 1 && rcu.WasPowerDownWake && !pcu.IsPowerDown, "qualified low level wakes through reset");
                Expect(bus.ReadDoubleWord(BootCount) == 2, "wake executes the reset vector again");
                Expect(bus.ReadDoubleWord(registerFileDR0) == savedWakeMarker, "PowerDown wake retains the REGFILE.DR0 marker");
                Expect(bus.ReadDoubleWord(retainedStart) == retainedWord && bus.ReadDoubleWord(retainedEnd) == retainedWord,
                    "both central SRAM banks retain their edge words");
                Expect(bus.ReadDoubleWord(discardedStart) == 0 && bus.ReadDoubleWord(discardedEnd) == 0,
                    "both outer SRAM banks lose their edge words");
                Expect(rcu.ReadDoubleWord(0) == previousResetStatus, "PowerDown wake retains RSSR");
                Expect(bus.ReadByte(WkuBase + channel) == pinControl && bus.ReadDoubleWord(Rpcr) == 1,
                    "PowerDown wake retains PCR7 and RPCR");
                Expect(Pending == 1u << channel && wku.IRQ.IsSet, "qualified falling edge is retained in PFR");
                wku.WriteByte(8, 0x11);
                wku.OnGPIO(8, true);
                Expect(Pending == 1u << channel, "active edges after a wake reset leave the retained PFR unchanged");
                bus.WriteByte(WkuBase + PinFlags, 1 << channel);
                Expect(Pending == 0 && !wku.IRQ.IsSet, "firmware acknowledges the retained wake flag");
            }

            public void CheckQualifiedResetPinWake()
            {
                var pcu = (YuntuPowerController)machine["sysbus.pcu"];
                Expect(ExerciseQualifiedResetPinWake(pcu, enable: false) == 0 && pcu.IsPowerDown,
                    "WURPE disabled leaves the firmware in PowerDown");
                Expect(bus.ReadDoubleWord(BootCount) == 1, "masked reset-pin wake leaves the first boot in WFI");
                machine.Reset();
                Expect(ExerciseQualifiedResetPinWake(pcu, enable: true) == 1 && !pcu.IsPowerDown,
                    "WURPE enabled wakes via one PowerDown reset");
                Expect(bus.ReadDoubleWord(BootCount) == 2, "qualified reset-pin wake runs the reset vector");
                Expect(Pending == 0 && !wku.IRQ.IsSet, "reset-pin wake leaves the 32 external-channel flags clear");
            }

            public void CheckPackageResetPinWake(bool enabled, bool filtered = false)
            {
                const int resetPad = 5;
                const ulong resetPadControl = 0x40012014, rcuResetPinFilter = 0x4007f004;
                const ulong sircControl = 0x4007c014, sxoscFrequency = 32_768;
                const uint wakeEnable = 1, filterEnable = 1 << 2, filterSxosc = 1 << 3;
                var pcu = (YuntuPowerController)machine["sysbus.pcu"];
                var portA = (YuntuGPIO)machine["sysbus.gpioa"];
                Expect(bus.ReadDoubleWord(resetPadControl) == 0 && bus.ReadDoubleWord(rcuResetPinFilter) == 0x2ff00,
                    "the guest leaves PA5 mux and the RCU reset input at reset defaults");
                LoadPowerDownFirmware();
                bus.WriteDoubleWord(0x4007e00c, 1); // PCU.CTRL.RPMEN selects PowerDown with SLEEPDEEP.
                bus.WriteDoubleWord(Rpcr, (enabled ? wakeEnable : 0) | (filtered ? filterEnable | filterSxosc : 0));
                portA.OnGPIO(resetPad, true);

                var entered = false;
                var rejectedShortPulse = false;
                var waitedForStableRelease = false;
                var stoppedOtherClock = false;
                var resets = 0;
                void CountReset(IMachine _) => resets++;
                At(20, () => { });
                At(100, () =>
                {
                    entered = pcu.IsPowerDown && bus.ReadDoubleWord(BootCount) == 1;
                    portA.OnGPIO(resetPad, false);
                });
                if(filtered)
                {
                    bus.WriteDoubleWord(OscillatorControl, 9); // Retain the 32.768 kHz bypass clock in PowerDown.
                    // Register before the first PA5 transition creates its filter timer.
                    var clockChange = new LimitTimer(machine.ClockSource, sxoscFrequency, wku, "WKU RESET_b concurrent clock stop",
                        limit: 2, workMode: WorkMode.OneShot, eventEnabled: true);
                    clockChange.LimitReached += () =>
                    {
                        var scu = (YuntuSystemClock)machine["sysbus.scu"];
                        var sircWasRunning = scu.SourceFrequency(2) != 0;
                        bus.WriteDoubleWord(sircControl, 0);
                        stoppedOtherClock = sircWasRunning && scu.SourceFrequency(2) == 0 && scu.SourceFrequency(4) == sxoscFrequency;
                    };
                    At(120, () => portA.OnGPIO(resetPad, true));
                    At(200, () =>
                    {
                        rejectedShortPulse = pcu.IsPowerDown && resets == 0;
                        portA.OnGPIO(resetPad, false);
                    });
                    At(300, () =>
                    {
                        clockChange.Enabled = true;
                        portA.OnGPIO(resetPad, true);
                    });
                    At(330, () => waitedForStableRelease = pcu.IsPowerDown && resets == 0);
                }
                else
                {
                    At(200, () => portA.OnGPIO(resetPad, true));
                }
                machine.MachineReset += CountReset;
                try
                {
                    // Leave time to service the first wake, while a second full window would end after 422 us.
                    RunFor(410_000);
                    if(filtered)
                    {
                        Expect(stoppedOtherClock, "SIRC stops at the SXOSC reset-pin filter deadline");
                        Expect(resets == 1 && !pcu.IsPowerDown, "stopping SIRC does not rearm the expiring SXOSC reset-pin filter");
                    }
                    RunFor(590_000);
                }
                finally
                {
                    machine.MachineReset -= CountReset;
                }

                Expect(entered, "the firmware is in PowerDown before the package RESET_b pulse");
                if(filtered)
                {
                    Expect(rejectedShortPulse, "the SXOSC filter rejects a 20 us RESET_b assertion");
                    Expect(waitedForStableRelease, "RESET_b release remains filtered after 30 us");
                }
                var bootCount = bus.ReadDoubleWord(BootCount);
                Expect(enabled ? resets == 1 && !pcu.IsPowerDown && bootCount == 2
                               : resets == 0 && pcu.IsPowerDown && bootCount == 1,
                    $"package RESET_b with WURPE={enabled}, filter={filtered}, observed PowerDown={pcu.IsPowerDown}, resets={resets}, boots={bootCount}");
                Expect(Pending == 0 && !wku.IRQ.IsSet, "package RESET_b leaves external-channel flags and IRQ clear");
            }

            public void CheckFlagLoadMultiple()
            {
                const uint entry = Vectors + 0x400, controlsOffset = 0x1c;
                const ulong lastControls = WkuBase + controlsOffset;
                const uint controls = 0x11000001, disarmed = 0x10000001, flag28 = 1u << 28, flag31 = 1u << 31;
                var cpu = (YuntuCortexM)machine["sysbus.cpu"];
                bus.WriteDoubleWord(IPCControl, 1);
                bus.WriteDoubleWord(lastControls, controls);
                SetPowerDownDetection(true);
                wku.OnGPIO(28, true);
                wku.OnGPIO(31, true);
                SetPowerDownDetection(false);
                Expect(wku.IRQ.IsSet, "WKU31 asserts IRQ190 while WKU28 is masked");

                SetResetVector(cpu, entry);
                cpu.PerformanceInMips = 10;
                // Keep WUPIE set when disarming WKU31 so its PFR acknowledgement releases IRQ190.
                cpu.AssembleBlock(entry, $@"
movw r0, #{lastControls & 0xffff}
movt r0, #{lastControls >> 16}
mov r3, r0
ldmia.w r0!, {{r1-r2}}
movw r4, #{disarmed & 0xffff}
movt r4, #{disarmed >> 16}
mov.w r5, #{flag31}
stmia.w r3!, {{r4-r5}}
wfi
b .");
                var accesses = new List<(char Kind, long Offset, uint Value)>();
                uint RecordRead(uint value, long offset)
                {
                    accesses.Add(('R', offset, value));
                    return value;
                }
                uint RecordWrite(uint value, long offset)
                {
                    accesses.Add(('W', offset, value));
                    return value;
                }
                bus.SetHookAfterPeripheralRead<uint>(wku, RecordRead);
                bus.SetHookBeforePeripheralWrite<uint>(wku, RecordWrite);
                try
                {
                    cpu.IsHalted = false;
                    RunFor(2_000);
                }
                finally
                {
                    cpu.IsHalted = true;
                    bus.SetHookBeforePeripheralWrite<uint>(wku, null);
                    bus.SetHookAfterPeripheralRead<uint>(wku, null);
                }
                Expect(accesses.SequenceEqual(new (char, long, uint)[]
                {
                    ('R', controlsOffset, controls), ('R', PinFlags, flag28 | flag31),
                    ('W', controlsOffset, disarmed), ('W', PinFlags, flag31)
                }), $"expected one load then one store of PCR28-31 and PFR, observed {string.Join(", ", accesses)}");
                var r0 = cpu.GetRegister(0).RawValue;
                var r1 = cpu.GetRegister(1).RawValue;
                var r2 = cpu.GetRegister(2).RawValue;
                var r3 = cpu.GetRegister(3).RawValue;
                Expect(r0 == lastControls + 8 && r1 == controls && r2 == (flag28 | flag31) && r3 == lastControls + 8,
                    $"unexpected WKU transfer results R0={r0:x}, R1={r1:x}, R2={r2:x}, R3={r3:x}");
                Expect(bus.ReadDoubleWord(lastControls) == disarmed && Pending == flag28 && !wku.IRQ.IsSet,
                    "WKU31 W1C releases IRQ190 and preserves the masked WKU28 flag");
            }

            public void CheckGuestAcknowledgement()
            {
                const uint resetHandler = Vectors + 0x400, acknowledge = resetHandler + 0x200;
                const int wakeChannel = 3, otherChannel = 7;
                const uint wakeFlag = 1u << wakeChannel, otherFlag = 1u << otherChannel;
                const uint snapshot = 0x20000100;
                const byte wakeControl = 0x13, otherControl = 0x02, wakeInterruptOnly = 0x10;
                var cpu = (YuntuCortexM)machine["sysbus.cpu"];
                var pcu = (YuntuPowerController)machine["sysbus.pcu"];
                var rcu = (YuntuResetController)machine["sysbus.rcu"];
                SetResetVector(cpu, resetHandler);
                bus.WriteDoubleWord(snapshot + 24, uint.MaxValue);
                cpu.AssembleBlock(resetHandler, $@"
ldr r3, ={IPCControl}
ldr r4, [r3]
movs r1, #1
str r1, [r3]
ldr r0, ={snapshot}
ldr r1, [r0]
ldr r2, ={WkuBase}
cbnz r1, observe_wake
movs r1, #{wakeControl}
strb r1, [r2, #{wakeChannel}]
movs r1, #{otherControl}
strb r1, [r2, #{otherChannel}]
movs r1, #1
str r1, [r0]
ldr r2, =0x4007e00c
str r1, [r2]
ldr r2, =0xe000ed10
movs r1, #4
str r1, [r2]
wfi
b .
observe_wake:
str r4, [r0, #24]
ldrb r1, [r2, #{wakeChannel}]
str r1, [r0, #4]
ldrb r1, [r2, #{otherChannel}]
str r1, [r0, #8]
ldr r1, [r2, #{PinFlags}]
str r1, [r0, #12]
movs r1, #{wakeInterruptOnly}
strb r1, [r2, #{wakeChannel}]
ldrb r1, [r2, #{wakeChannel}]
str r1, [r0, #28]
ldr r1, [r2, #{PinFlags}]
str r1, [r0, #32]
movs r1, #{otherFlag}
str r1, [r2, #{PinFlags}]
ldr r1, [r2, #{PinFlags}]
str r1, [r0, #16]
ldr r3, ={acknowledge | 1}
bx r3");
                cpu.AssembleBlock(acknowledge, $@"
movs r1, #0
.rept 4
nop
.endr
strb r1, [r2, #{wakeChannel}]
ldr r1, [r2, #{PinFlags}]
str r1, [r0, #36]
movs r1, #{wakeInterruptOnly}
strb r1, [r2, #{wakeChannel}]
movs r1, #{wakeFlag}
.rept 30
nop
.endr
str r1, [r2, #{PinFlags}]
ldr r1, [r2, #{PinFlags}]
str r1, [r0, #20]
movs r1, #2
str r1, [r0]
b .");
                cpu.PerformanceInMips = 10;
                wku.OnGPIO(otherChannel, true);
                var entered = false;
                var irqRetainedAtAcknowledge = false;
                var resets = 0;
                ulong? acknowledgeEntry = null;
                var edges = new List<(bool Level, ulong Time)>();
                void CountReset(IMachine _) => resets++;
                void AtAcknowledgeEntry(ICpuSupportingGdb _, ulong __)
                {
                    cpu.SyncTime();
                    acknowledgeEntry ??= machine.ClockSource.CurrentValue.Ticks;
                    irqRetainedAtAcknowledge = wku.IRQ.IsSet;
                }
                void RecordIRQ(bool asserted)
                {
                    if(acknowledgeEntry.HasValue)
                    {
                        edges.Add((asserted, machine.ClockSource.CurrentValue.Ticks - acknowledgeEntry.Value));
                    }
                }

                At(20, () => { });
                At(100, () =>
                {
                    entered = pcu.IsPowerDown && bus.ReadDoubleWord(snapshot) == 1 && bus.ReadDoubleWord(IPCControl) == 1;
                    wku.OnGPIO(otherChannel, false);
                    wku.OnGPIO(wakeChannel, true);
                });
                machine.MachineReset += CountReset;
                cpu.AddHook(acknowledge, AtAcknowledgeEntry);
                wku.IRQ.AddStateChangedHook(RecordIRQ);
                try
                {
                    cpu.IsHalted = false;
                    cpu.TimeHandle.Enabled = true;
                    RunFor(250_000);
                }
                finally
                {
                    cpu.IsHalted = true;
                    wku.IRQ.RemoveStateChangedHook(RecordIRQ);
                    cpu.RemoveHook(acknowledge, AtAcknowledgeEntry);
                    machine.MachineReset -= CountReset;
                }
                Expect(entered, "guest arms PCR3/PCR7 by byte and enters PowerDown with IPC98.CLKEN set");
                Expect(resets == 1 && rcu.WasPowerDownWake && !pcu.IsPowerDown && bus.ReadDoubleWord(snapshot) == 2,
                    "the two edges lead to one PowerDown wake reset and the guest completes its readout");
                Expect(bus.ReadDoubleWord(snapshot + 24) == 0 && bus.ReadDoubleWord(IPCControl) == 1,
                    "the guest sees IPC.CTRL98 reset before reopening the WKU bus clock");
                Expect(bus.ReadDoubleWord(snapshot + 4) == wakeControl && bus.ReadDoubleWord(snapshot + 8) == otherControl,
                    "guest reads the retained PCR3/PCR7 byte configurations");
                Expect(bus.ReadDoubleWord(snapshot + 12) == (wakeFlag | otherFlag),
                    "the simultaneous WKU3 and masked WKU7 edge flags are both retained through wake");
                Expect(bus.ReadDoubleWord(snapshot + 28) == wakeInterruptOnly && bus.ReadDoubleWord(snapshot + 32) == (wakeFlag | otherFlag),
                    "disabling WKU3 edge detection with WUPIE set preserves both retained flags");
                Expect(bus.ReadDoubleWord(snapshot + 16) == wakeFlag && irqRetainedAtAcknowledge,
                    "acknowledging WKU7 leaves the WKU3 flag and IRQ190 asserted");
                Expect(bus.ReadDoubleWord(snapshot + 36) == wakeFlag, "masking WUPIE leaves the wake flag latched");
                Expect(bus.ReadDoubleWord(snapshot + 20) == 0 && Pending == 0 && !wku.IRQ.IsSet,
                    "matching word W1C clears WKU3, with IRQ190 deasserted");
                // At 10 MIPS the two PCR3 byte writes and PFR word write follow 5, 9 and 41 instructions.
                Expect(edges.SequenceEqual(new (bool, ulong)[] { (false, 500), (true, 900), (false, 4100) }),
                    $"IRQ190 should follow WUPIE and W1C at 500, 900 and 4100 ns, observed {string.Join(", ", edges)}");
            }

            public void CheckGuestGateFault()
            {
                const uint entry = Vectors + 0x400, handler = entry + 0x100, results = 0x20000100;
                const ulong pinControl = WkuBase + 3, reservedResetControlByte = Rpcr + 1, faultStatus = 0xe000ed28;
                const byte pinConfiguration = 0x13;
                var cpu = (CortexM)machine["sysbus.cpu"];
                SetResetVector(cpu, entry);
                bus.WriteDoubleWord(Vectors + 12, handler | 1);
                cpu.AssembleBlock(entry, $@"
ldr r0, ={reservedResetControlByte}
movs r1, #255
strb.n r1, [r0]
ldr r2, ={results}
ldr r3, [r2, #8]
str r3, [r2, #20]
ldr r0, ={pinControl}
movs r1, #{pinConfiguration}
strb.n r1, [r0]
ldr r2, ={results}
ldr r3, ={IPCControl}
movs r1, #1
str r1, [r3]
ldrb r1, [r0]
str r1, [r2, #12]
movs r1, #{pinConfiguration}
strb r1, [r0]
ldrb r1, [r0]
str r1, [r2, #16]
ldr r0, ={reservedResetControlByte}
movs r1, #255
strb.n r1, [r0]
ldrb r1, [r0]
str r1, [r2, #24]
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
                cpu.IsHalted = false;
                cpu.TimeHandle.Enabled = true;
                RunFor(1_000_000);

                var ipsr = bus.ReadDoubleWord(results);
                var cfsr = bus.ReadDoubleWord(results + 4);
                var bfar = bus.ReadDoubleWord(results + 8);
                Expect(bus.ReadDoubleWord(results + 20) == reservedResetControlByte,
                    "a closed-gate STRB faults even when it targets a reserved byte of RPCR");
                Expect(ipsr == 3 && (cfsr & 0xff00) == 0x8200 && bfar == pinControl,
                    $"the closed-gate STRB raises a precise HardFault at PCR3, observed IPSR=0x{ipsr:x}, " +
                    $"CFSR=0x{cfsr:x}, BFAR=0x{bfar:x}, PC=0x{cpu.PC.RawValue:x}");
                Expect(bus.ReadDoubleWord(results + 12) == 0, "the denied store leaves PCR3 at reset");
                Expect(bus.ReadDoubleWord(results + 16) == pinConfiguration,
                    "the same STRB and LDRB succeed after the guest opens IPC98");
                Expect(bus.ReadDoubleWord(results + 24) == 0 && bus.ReadDoubleWord(Rpcr) == RpcrReset,
                    "the reserved RPCR byte remains zero and its write leaves RPCR unchanged with IPC98 open");
            }

            private int ExerciseQualifiedResetPinWake(YuntuPowerController pcu, bool enable)
            {
                LoadPowerDownFirmware();
                bus.WriteDoubleWord(0x4007e00c, 1); // RPMEN selects PowerDown with SLEEPDEEP.
                bus.WriteDoubleWord(Rpcr, enable ? 1u : 0u);

                var resets = 0;
                var entered = false;
                void CountReset(IMachine _) => resets++;
                At(20, () => { });
                At(100, () =>
                {
                    entered = pcu.IsPowerDown && bus.ReadDoubleWord(BootCount) == 1;
                    wku.ReportQualifiedResetPinWake();
                });
                machine.MachineReset += CountReset;
                try
                {
                    RunFor(350_000);
                }
                finally
                {
                    machine.MachineReset -= CountReset;
                }

                Expect(entered, "the qualified reset-pin signal arrives during PowerDown");
                return resets;
            }

            private void SetResetVector(CortexM cpu, uint handler)
            {
                // Keep the synthetic vectors and code in the SRAM banks retained across PowerDown.
                bus.WriteDoubleWord(Vectors, 0x20003000);
                bus.WriteDoubleWord(Vectors + 4, handler | 1);
                cpu.InitVectorTableOffset = Vectors;
                cpu.VectorTableOffset = Vectors;
            }

            private void LoadPowerDownFirmware()
            {
                // The handler executes WFI on first boot and spins on the second pass.
                const uint resetHandler = Vectors + 0x400;
                var cpu = (CortexM)machine["sysbus.cpu"];
                SetResetVector(cpu, resetHandler);
                bus.WriteDoubleWord(resetHandler, 0x68014805); // ldr r0, =BootCount; ldr r1, [r0]
                bus.WriteDoubleWord(resetHandler + 4, 0x60013101); // adds r1, #1; str r1, [r0]
                bus.WriteDoubleWord(resetHandler + 8, 0xd1032901); // cmp r1, #1; bne spin
                bus.WriteDoubleWord(resetHandler + 12, 0x23044a03); // ldr r2, =SCB_SCR; movs r3, #4
                bus.WriteDoubleWord(resetHandler + 16, 0xbf306013); // str r3, [r2]; wfi
                bus.WriteWord(resetHandler + 20, 0xe7fe); // spin: b .
                bus.WriteDoubleWord(resetHandler + 24, BootCount);
                bus.WriteDoubleWord(resetHandler + 28, 0xe000ed10);
                bus.WriteDoubleWord(BootCount, 0);
                cpu.IsHalted = false;
                cpu.TimeHandle.Enabled = true;
            }

            private uint Pending => wku.ReadDoubleWord(PinFlags);

            private void At(ulong microseconds, Action action)
                => machine.ScheduleAction(TimeInterval.FromMicroseconds(microseconds), _ => action());

            private static void RunFor(ulong nanoseconds)
                => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(nanoseconds));

            private static void Expect(bool condition, string description)
            {
                if(!condition)
                {
                    throw new RecoverableException($"WKU check failed: {description}");
                }
            }

            private const ulong WkuBase = 0x40062000;
            private const int PinFlags = 0x20;
            private const int PowerStateInput = 36;
            private const ulong Rpcr = WkuBase + 0x24;
            private const uint RpcrReset = 4, RpcrMask = 0xd;
            private const uint BootCount = 0x20000ff0;
            private const uint Vectors = 0x20001000;
            private const ulong IPCControl = 0x4007d188;
            private const ulong OscillatorControl = 0x4007c01c, PinControlE3 = 0x4001600c;
            private readonly IMachine machine;
            private readonly IBusController bus;
            private readonly YuntuWakeupUnit wku;
            private readonly YuntuGPIO gpioe;
        }
    }
}
