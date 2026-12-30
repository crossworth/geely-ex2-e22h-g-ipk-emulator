using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuFlexCANRxFDCRC
    {
        public static void CheckYuntuCANRxFDCRC(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const ulong can0 = 0x40030000, esr = can0 + 0x20, flags = can0 + 0x30, mailbox = can0 + 0x80;
            const uint halt = 1u << 28, fdEnable = 1u << 11, iso = 1u << 12;
            const uint fastCRC = 1u << 28, fastForm = 1u << 27, fastInterrupt = 1u << 20;
            const uint errors = (0x3fu << 10) | (0x37u << 26) | fastInterrupt | 2u;
            const uint sentinel = 0xdeadbeef, empty = 4u << 24;
            var bus = machine.SystemBus;
            var port = (YuntuGPIO)machine["sysbus.gpioe"];
            bus.WriteDoubleWord(0x4007d0c0, 1); // IPC48
            bus.WriteDoubleWord(0x4007c018, 0x1811); // FXOSC
            RunFor(500_000);
            port.OnGPIO(4, true);
            bus.WriteDoubleWord(0x40016010, 5u << 8);
            bus.WriteDoubleWord(0x40016014, 5u << 8);
            var frozen = (bus.ReadDoubleWord(can0) & ~0x7fu) | fdEnable;
            bus.WriteDoubleWord(can0, frozen);
            bus.WriteDoubleWord(can0 + 0x34, bus.ReadDoubleWord(can0 + 0x34) | iso);
            bus.WriteDoubleWord(can0 + 0x50, 0x802010c2); // 500 kbit/s nominal
            bus.WriteDoubleWord(can0 + 0xc04, 0x00000c21); // 2 Mbit/s data
            bus.WriteDoubleWord(can0 + 0xc00, 1u << 31);
            bus.WriteDoubleWord(can0 + 0x10, 0x1ffc0000);
            bus.WriteDoubleWord(mailbox + 4, 0x123u << 18);
            bus.WriteDoubleWord(mailbox + 8, sentinel);
            bus.WriteDoubleWord(mailbox, empty);
            bus.WriteDoubleWord(can0, frozen & ~halt);
            RunFor(22_000);

            // ISO 123##1A5, CRC-17 0x10714. PE4 transitions in ns from SOF.
            var edges = new ulong[]
            {
                0, 6_000, 8_000, 12_000, 14_000, 20_000, 24_000, 28_000, 30_000, 32_000,
                33_750, 35_750, 36_750, 37_250, 37_750, 38_750, 39_250, 39_750, 40_250,
                42_750, 43_750, 45_250, 45_750, 46_750, 47_750, 48_250, 48_750, 50_250,
                51_250, 51_750, 52_250, 52_750, 53_250, 53_750
            };
            // Omitting the final low pulse flips CRC bit 0 without changing any fixed stuff bit.
            SendUntil(53_250, fastCRC);
            // Keep the bus recessive after the last payload bit instead of inserting a dominant fixed bit.
            SendUntil(40_250, fastForm);
            SendUntil(54_500, 0);
            Console.WriteLine("CAN0 PE4 rejects ISO FD CRC and fixed stuff errors, then acknowledges 123##1A5");
            Environment.ExitCode = 0;

            void SendUntil(ulong release, uint error)
            {
                for(var index = 0; index < edges.Length && edges[index] < release; index++)
                {
                    var high = (index & 1) != 0;
                    machine.ScheduleAction(TimeInterval.FromNanoseconds(edges[index]), _ => port.OnGPIO(4, high));
                }
                RunFor(54_500);
                Expect(port.IsDrivingHigh(5) == (error != 0), "unexpected PE5 level at the ACK slot");
                RunFor(2_000);
                Expect(port.IsDrivingHigh(5), "PE5 must release the ACK delimiter");
                RunFor(50_000);
                var status = bus.ReadDoubleWord(esr) & errors;
                Expect(status == (error == 0 ? 0u : error | fastInterrupt), $"unexpected ESR1 errors 0x{status:x}");
                var cs = bus.ReadDoubleWord(mailbox);
                var data = bus.ReadDoubleWord(mailbox + 8);
                bus.ReadDoubleWord(can0 + 8); // Unlock MB0.
                if(error != 0)
                {
                    Expect(bus.ReadDoubleWord(flags) == 0 && (cs & 0x0f000000) == empty && data == sentinel,
                        "rejected frame changed MB0");
                    bus.WriteDoubleWord(esr, fastInterrupt);
                }
                else
                {
                    Expect(bus.ReadDoubleWord(flags) == 1 && (cs & 0xcf0f0000) == 0xc2010000 && data >> 24 == 0xa5,
                        "valid FD frame must fill MB0 with BRS and DLC 1");
                }
            }
        }

        private static void RunFor(ulong ns) => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(ns));

        private static void Expect(bool condition, string message)
        {
            if(!condition) throw new RecoverableException($"CAN0 FD RX: {message}");
        }
    }
}
