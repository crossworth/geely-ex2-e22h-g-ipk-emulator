using System;
using System.Collections.Generic;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.CAN;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuFlexCANRxPadTests
    {
        public static void CheckYuntuCANRxPad(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const ulong can0 = 0x40030000, status = can0 + 0x20, flags = can0 + 0x30, mailbox = can0 + 0x80;
            const ulong ipc48 = 0x4007d0c0, fxosc = 0x4007c018, pe4 = 0x40016010, pe5 = pe4 + 4;
            const ulong input = 0x40011410, errorCounter = can0 + 0x1c;
            const uint halt = 1u << 28, alt5 = 5u << 8, pullUp = 3, receiving = 1u << 3;
            const uint empty = 4u << 24, busy = 1u << 24, full = 2u << 24, id = 0x123;
            const ulong bitTime = 2_000;
            var bus = machine.SystemBus;
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var port = (YuntuGPIO)machine["sysbus.gpioe"];
            ((CortexM)machine["sysbus.cpu"]).IsHalted = true;
            bus.WriteDoubleWord(ipc48, 1);
            bus.WriteDoubleWord(fxosc, 0x1811);
            RunFor(500_000);
            bus.WriteDoubleWord(pe4, alt5);
            bus.WriteDoubleWord(pe5, alt5 | pullUp);
            port.OnGPIO(4, true);
            var frozen = bus.ReadDoubleWord(can0) & ~0x7fu;
            bus.WriteDoubleWord(can0, frozen);
            bus.WriteDoubleWord(can0 + 4, 0x01320004); // 500 kbit/s from FXOSC at 16 MHz.
            bus.WriteDoubleWord(can0 + 0x10, 0x1ffc0000);
            bus.WriteDoubleWord(mailbox + 4, id << 18);
            bus.WriteDoubleWord(mailbox, empty);
            bus.WriteDoubleWord(can0 + 0x28, 1);
            bus.WriteDoubleWord(can0, frozen & ~halt);
            RunFor(11 * bitTime);

            var high = port.IsDrivingHigh(5);
            Expect(high && (bus.ReadDoubleWord(input) & (1u << 5)) != 0, "PE5 is recessive before SOF");
            var edges = new List<ulong>();
            var interrupts = 0;
            ulong start = 0;
            port.OutputsChanged += ObserveTX;
            can.Mailbox0To15.AddStateChangedHook(ObserveIRQ);
            try
            {
                Receive(id);
                const uint finalStuffId = 0x12f;
                bus.WriteDoubleWord(mailbox, 0);
                bus.WriteDoubleWord(mailbox + 4, finalStuffId << 18);
                bus.WriteDoubleWord(mailbox, empty);

                // A dominant excursion ending before the SOF sample must not consume the next frame.
                port.OnGPIO(4, false);
                RunFor(500);
                port.OnGPIO(4, true);
                RunFor(bitTime - 500);
                Expect((bus.ReadDoubleWord(status) & receiving) == 0 && bus.ReadDoubleWord(errorCounter) == 0 &&
                    bus.ReadDoubleWord(flags) == 0 && edges.Count == 2 && interrupts == 1,
                    "a 500 ns pulse on PE4 must not cause a receive error, ACK or delivery");

                // CRC-15 0x6adf ends in five ones, so a dominant stuff bit precedes the CRC delimiter.
                Receive(finalStuffId);

                // With triple sampling, a recessive pulse covering just the last tap
                // at 1,625 ns cannot outvote the dominant samples at 1,375 and 1,500 ns.
                bus.WriteDoubleWord(can0, frozen);
                bus.WriteDoubleWord(can0 + 4, 0x01320004 | (1u << 7));
                bus.WriteDoubleWord(can0, frozen & ~halt);
                RunFor(11 * bitTime);
                machine.ScheduleAction(TimeInterval.FromNanoseconds(1_560), _ => port.OnGPIO(4, true));
                machine.ScheduleAction(TimeInterval.FromNanoseconds(1_690), _ => port.OnGPIO(4, false));
                Receive(finalStuffId);
            }
            finally
            {
                port.OutputsChanged -= ObserveTX;
                can.Mailbox0To15.RemoveStateChangedHook(ObserveIRQ);
            }
            Console.WriteLine("CAN0 receives 123#A5 on PE4, acknowledges on PE5 and publishes MB0 once");
            Environment.ExitCode = 0;

            void Receive(uint frameId)
            {
                var bits = YuntuCANWire.Classic(frameId, new byte[] { 0xa5 });
                Expect(bits.Length == 54, $"expected 54 bits through EOF for {frameId:X3}#A5");
                var before = interrupts;
                var receivingData = false;
                var ackDominant = false;
                edges.Clear();
                start = machine.ClockSource.CurrentValue.Ticks;
                machine.ScheduleAction(TimeInterval.FromMicroseconds(45u), _ => receivingData = (bus.ReadDoubleWord(status) & receiving) != 0);
                machine.ScheduleAction(TimeInterval.FromMicroseconds(91u), _ => ackDominant = (bus.ReadDoubleWord(input) & (1u << 5)) == 0);
                YuntuCANWire.Send(machine, port, 4, bits);
                Expect(machine.ClockSource.CurrentValue.Ticks - start == 54 * bitTime &&
                    receivingData && (bus.ReadDoubleWord(status) & receiving) == 0, "ESR1.RX is active during data and clears at EOF");
                Expect(ackDominant && edges.Count == 2 && edges[0] == 90_000 && edges[1] == 92_000 && high,
                    $"PE5 must drive ACK low at 91 us for {frameId:X3}#A5, observed edges in ns: {string.Join(", ", edges)}");
                RunFor(bitTime - 1);
                // Reading an empty C/S before move-in would lock MB0.
                Expect(bus.ReadDoubleWord(flags) == 0 && interrupts == before, "MB0 waits for the second bit of intermission");
                RunFor(1);
                Expect((bus.ReadDoubleWord(mailbox) & busy) != 0, "MB0 is BUSY at EOF + 2000 ns");
                RunFor(20);
                Expect((bus.ReadDoubleWord(mailbox) & busy) != 0 && bus.ReadDoubleWord(flags) == 0 && interrupts == before,
                    "the copy needs a full 48 MHz host cycle before IFLAG and IRQ");
                RunFor(1);
                Expect(bus.ReadDoubleWord(flags) == 1 && interrupts == before + 1 && can.Mailbox0To15.IsSet,
                    "MB0 raises IFLAG and IRQ at EOF + 2021 ns");
                Expect((bus.ReadDoubleWord(mailbox) & 0x0f0f0000) == (full | (1u << 16)) &&
                    bus.ReadDoubleWord(mailbox + 4) == frameId << 18 && bus.ReadDoubleWord(mailbox + 8) == 0xa5000000,
                    $"MB0 holds the single-byte {frameId:X3}#A5 frame from PE4");
                bus.ReadDoubleWord(can0 + 8); // TIMER unlocks the mailbox.
                bus.WriteDoubleWord(flags, 1);
                bus.WriteDoubleWord(mailbox, empty);
                RunFor(60 * bitTime);
                Expect(edges.Count == 2 && interrupts == before + 1 && !can.Mailbox0To15.IsSet &&
                    bus.ReadDoubleWord(flags) == 0 && bus.ReadDoubleWord(errorCounter) == 0,
                    "idle PE4 causes no receive error, duplicate ACK or delivery");
            }

            void ObserveTX(uint levels)
            {
                var next = (levels & (1u << 5)) != 0;
                if(next != high) edges.Add(machine.ClockSource.CurrentValue.Ticks - start);
                high = next;
            }

            void ObserveIRQ(bool active)
            {
                if(active) interrupts++;
            }
        }

        private static void RunFor(ulong ns)
            => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(ns));

        private static void Expect(bool condition, string description)
        {
            if(!condition) throw new RecoverableException(description);
        }
    }
}
