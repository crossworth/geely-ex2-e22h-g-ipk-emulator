using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.GPIOPort;

namespace Antmicro.Renode
{
    public static class YuntuCANPairFDCollisionTests
    {
        public static void CheckYuntuCANPairFDCollision(this IMachine machine)
        {
            Environment.ExitCode = 1;
            using var pair = new YuntuCANPair(machine);
            var bus = machine.SystemBus;
            var portE = (YuntuGPIO)machine["sysbus.gpioe"];
            for(var node = 0; node < 2; node++) YuntuCANPairFormatTests.ConfigureFD(machine, node);
            YuntuCANPair.RunFor(22_000);
            pair.Start();
            for(var node = 0; node < 2; node++)
            {
                var mb1 = YuntuCANPair.Base(node) + 0x98;
                bus.WriteDoubleWord(mb1 + 4, 0x123u << 18);
                bus.WriteDoubleWord(mb1 + 8, node == 0 ? 0xa5000000u : 0x25000000u);
                bus.WriteDoubleWord(mb1, 0xcc010000); // ISO FD, BRS, DLC 1.
            }

            // A5 and 25 differ at DATA7. CAN0 sends recessive and samples dominant.
            pair.AdvanceTo(38_624);
            pair.Expect(pair.Errors(0) == 0 && pair.Errors(1) == 0, "no error before the first payload sample");
            pair.AdvanceTo(38_625);
            CheckError(0);
            pair.AdvanceTo(38_999);
            pair.Expect(portE.IsDrivingHigh(5), "PE5 waits for the nominal sample tail");
            pair.AdvanceTo(39_000);
            pair.Expect(!portE.IsDrivingHigh(5), "PE5 starts the active error flag");
            // CAN1 sends dominant DATA6 and first sees the flag on recessive DATA5.
            pair.AdvanceTo(39_624);
            pair.Expect(pair.Errors(1) == 0, "CAN1 still transmits before the DATA5 sample");
            pair.AdvanceTo(39_625);
            CheckError(1);
            pair.AdvanceTo(80_000);
            pair.Expect(pair.Sent.Count == 0 && pair.Flags(0) == 0 && pair.Flags(1) == 0, "no FD mailbox completed");
            Console.WriteLine("CAN0 and CAN1 detect a fast bit error after matching FD arbitration");
            Environment.ExitCode = 0;

            void CheckError(int node)
            {
                var status = bus.ReadDoubleWord(YuntuCANPair.Base(node) + 0x20);
                pair.Expect((status & 0x8010fc06) == 0x80100000, $"CAN{node} BIT1ERR_FAST and ERRINT_FAST, ESR1={status:x}");
                pair.Expect(pair.Errors(node) == 0x00080008, $"CAN{node} increments both transmit error counters by eight");
            }
        }
    }
}
