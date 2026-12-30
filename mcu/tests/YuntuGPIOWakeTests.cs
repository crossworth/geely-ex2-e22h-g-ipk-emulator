using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuGPIOWakeTests
    {
        public static void CheckYuntuGPIOPulledPadWake(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const int pin = 3, channel = 4;
            const uint padMask = 1u << pin, wakeFlag = 1u << channel;
            const ulong gpioClock = 0x4007d044, padControl = 0x4001600c, padInput = 0x40011410;
            const ulong gpioPinControl = 0x4001148c, gpioFlags = 0x4001141c;
            const uint gpioPullUp = 0x103, fallingIRQ = 10;
            const int wakeFlags = 0x20, reducedPerformance = 0x0c;
            const byte wakeOnBothEdges = 0x13;
            var bus = machine.SystemBus;
            var port = (YuntuGPIO)machine["sysbus.gpioe"];
            var wku = (YuntuWakeupUnit)machine["sysbus.wku"];
            var pcu = (YuntuPowerController)machine["sysbus.pcu"];
            var rcu = (YuntuResetController)machine["sysbus.rcu"];

            bus.WriteDoubleWord(gpioClock, 1);
            bus.WriteDoubleWord(padControl, gpioPullUp);
            port.OnGPIO(pin, false);
            port.OnGPIO(pin, true);
            bus.WriteDoubleWord(gpioPinControl, fallingIRQ);
            wku.WriteByte(channel, wakeOnBothEdges);
            pcu.WriteDoubleWord(reducedPerformance, 1);
            pcu.OnGPIO(0, true);
            Require(pcu.IsPowerDown, "The MCU enters PowerDown while PE3 is driven high");

            port.ReleaseExternalInput(pin);
            Require((bus.ReadDoubleWord(padInput) & padMask) != 0, "Releasing PE3 leaves the pad high through its pull-up");
            Require(wku.ReadDoubleWord(wakeFlags) == 0 && pcu.IsPowerDown, "The unchanged PE3 level leaves WKU4 idle");

            port.OnGPIO(pin, false);
            Require((bus.ReadDoubleWord(padInput) & padMask) == 0, "An external low overrides the PE3 pull-up");
            Require((bus.ReadDoubleWord(gpioFlags) & padMask) == 0 && !port.IRQ.IsSet, "GPIO detection stays suspended in PowerDown");
            var pending = wku.ReadDoubleWord(wakeFlags);
            Require(pending == wakeFlag, $"Driving PE3 low after releasing it high sets WKU4 PFR, observed 0x{pending:x}");

            EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(20));
            Require(!pcu.IsPowerDown && rcu.WasPowerDownWake && wku.ReadDoubleWord(wakeFlags) == wakeFlag,
                "WKU4 wakes through reset and retains the falling-edge flag");
            Console.WriteLine("GPIO PE3 falls from its pull-up into a WKU4 wake");
            Environment.ExitCode = 0;
        }

        private static void Require(bool condition, string description)
        {
            if(!condition)
            {
                throw new RecoverableException(description);
            }
        }
    }
}
