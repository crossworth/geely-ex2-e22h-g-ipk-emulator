using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuFlexCANRxTimingTests
    {
        public static void CheckYuntuCANRxTiming(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const ulong can = 0x40030000, flags = can + 0x30, mailbox = can + 0x80;
            const uint halt = 1u << 28, empty = 4u << 24, full = 2u << 24, id = 0x123;
            var bus = machine.SystemBus;
            var port = (YuntuGPIO)machine["sysbus.gpioe"];
            ((CortexM)machine["sysbus.cpu"]).IsHalted = true;
            bus.WriteDoubleWord(0x4007d0c0, 1); // IPC48
            bus.WriteDoubleWord(0x4007c018, 0x1811); // FXOSC
            RunFor(500_000);
            port.OnGPIO(4, true);
            bus.WriteDoubleWord(0x40016010, 5u << 8);
            bus.WriteDoubleWord(0x40016014, 5u << 8);
            var frozen = (bus.ReadDoubleWord(can) & ~0x7fu) | 1;
            bus.WriteDoubleWord(can, frozen);
            bus.WriteDoubleWord(can + 4, 0x01720004); // 500 kbit/s, sample at 13/16, SJW = 2 Tq.
            bus.WriteDoubleWord(can + 0x10, 0x1ffc0000);
            bus.WriteDoubleWord(mailbox + 4, id << 18);
            bus.WriteDoubleWord(mailbox, empty);
            const uint nextId = 0x12f;
            bus.WriteDoubleWord(mailbox + 16 + 4, nextId << 18);
            bus.WriteDoubleWord(mailbox + 16, empty);
            bus.WriteDoubleWord(can, frozen & ~halt);
            RunFor(22_000);

            // At 20 ns drift per bit a fixed sample misses the alternating payload or CRC.
            var firstPayload = new byte[] { 0x55, 0xaa, 0x12, 0x34, 0x55, 0xaa, 0x55, 0xaa };
            var secondPayload = new byte[] { 0xaa, 0x55, 0x56, 0x78, 0xaa, 0x55, 0xaa, 0x55 };
            Check(1_980, firstPayload);
            Check(2_020, secondPayload);

            // The next SOF can precede the local end of intermission or occupy its third bit.
            Check(1_999, firstPayload, intermissionBits: 3);
            Check(2_000, firstPayload, intermissionBits: 2);
            Check(2_000, firstPayload, intermissionBits: 2, corruptCRC: true);

            // Queue both frames before SOF so the second edge and the intermission
            // callback have the same timestamp, with the edge registered first.
            var stream = new List<bool>(YuntuCANWire.Classic(id, new byte[] { 0x5a })) { true, true, true };
            stream.AddRange(YuntuCANWire.Classic(nextId, new byte[] { 0xa5 }));
            YuntuCANWire.Send(machine, port, 4, stream.ToArray());
            RunFor(6_000);
            if(bus.ReadDoubleWord(flags) != 3 || bus.ReadDoubleWord(mailbox + 8) >> 24 != 0x5a ||
                bus.ReadDoubleWord(mailbox + 16 + 8) >> 24 != 0xa5)
            {
                throw new RecoverableException("CAN0 lost a frame at the minimum three-bit intermission");
            }
            CheckSharedSOF();
            Console.WriteLine("CAN0 resynchronizes PE4 to early and late frames and acknowledges on PE5");
            Environment.ExitCode = 0;

            void CheckSharedSOF()
            {
                const ulong bit = 2_000;
                const uint localId = 0x300;
                bus.WriteDoubleWord(flags, 3);
                bus.WriteDoubleWord(mailbox, 8u << 24); // MB0 inactive TX
                bus.WriteDoubleWord(mailbox + 16, empty);
                var bits = new List<bool>(YuntuCANWire.Classic(id, firstPayload)) { true, true };
                var sof = bits.Count;
                bits.AddRange(YuntuCANWire.Classic(nextId, secondPayload));
                machine.ScheduleAction(TimeInterval.FromNanoseconds(10 * bit), _ =>
                {
                    bus.WriteDoubleWord(mailbox + 4, localId << 18);
                    bus.WriteDoubleWord(mailbox, 0x0c000000);
                });

                // The peer supplies SOF. Both IDs start with dominant ID10, then 0x300 loses on ID9.
                var samples = new List<(bool High, bool Low)>();
                foreach(var index in new[] { sof, sof + 1, sof + 2, bits.Count - 9 })
                {
                    machine.ScheduleAction(TimeInterval.FromNanoseconds((ulong)index * bit + bit / 2),
                        _ => samples.Add((port.IsDrivingHigh(5), port.IsDrivingLow(5))));
                }
                YuntuCANWire.Send(machine, port, 4, bits.ToArray(), bit);
                RunFor(2 * bit); // Allow MB1 move-in before MB0 retries.
                if(!samples.SequenceEqual(new[] { (true, false), (false, true), (true, false), (false, true) })
                    || bus.ReadDoubleWord(flags) != 2 || bus.ReadDoubleWord(mailbox + 16 + 8) != BinaryPrimitives.ReadUInt32BigEndian(secondPayload))
                {
                    throw new RecoverableException($"CAN0 must join at ID10 and ACK the winner, PE5 (high, low) at SOF, ID10, ID9, ACK: {string.Join(", ", samples)}");
                }
            }

            void Check(ulong bitNanoseconds, byte[] payload, int intermissionBits = 0, bool corruptCRC = false)
            {
                const int eofBits = 7, flagBits = 6, delimiterBits = 8;
                const uint crcError = 1u << 12, errorInterrupt = 1u << 1;
                var bits = new List<bool>(YuntuCANWire.Classic(id, payload, corruptCRC: corruptCRC));
                var firstEnd = bits.Count;
                var flagStart = firstEnd - eofBits;
                if(corruptCRC)
                {
                    // After the recessive ACK slot and delimiter the active error flag replaces EOF.
                    bits.RemoveRange(flagStart, eofBits);
                    for(var i = 0; i < flagBits; i++) bits.Add(false);
                    for(var i = 0; i < delimiterBits; i++) bits.Add(true);
                }
                var pair = intermissionBits != 0;
                if(pair)
                {
                    for(var i = 0; i < intermissionBits; i++) bits.Add(true);
                    bits.AddRange(YuntuCANWire.Classic(nextId, secondPayload));
                }
                var edges = new List<ulong>();
                var high = port.IsDrivingHigh(5);
                var start = machine.ClockSource.CurrentValue.Ticks;
                port.OutputsChanged += Observe;
                try
                {
                    YuntuCANWire.Send(machine, port, 4, bits.ToArray(), bitNanoseconds);
                    RunFor(10_000); // Allow intermission and mailbox move-in at either rate.
                }
                finally
                {
                    port.OutputsChanged -= Observe;
                }
                var context = $"CAN0 at {bitNanoseconds} ns per bit with {intermissionBits} intermission bits";
                if(corruptCRC)
                {
                    var expected = new[] { flagStart, flagStart + flagBits, bits.Count - 9, bits.Count - 8 };
                    if(!high || !expected.Select(bit => (ulong)bit * bitNanoseconds).SequenceEqual(edges))
                    {
                        throw new RecoverableException($"{context} expected only a CRC error flag and the second ACK, PE5 edges: {string.Join(", ", edges)}");
                    }
                }
                else if(!high || edges.Count != (pair ? 4 : 2) || !Acknowledged(0, firstEnd) || (pair && !Acknowledged(2, bits.Count)))
                {
                    throw new RecoverableException($"{context} expected one ACK per frame, PE5 edges: {string.Join(", ", edges)}");
                }
                var received = bus.ReadDoubleWord(flags);
                var counters = bus.ReadDoubleWord(can + 0x1c);
                var status = bus.ReadDoubleWord(can + 0x20);
                var expectedFlags = corruptCRC ? 2u : pair ? 3u : 1u;
                var expectedErrors = corruptCRC ? crcError | errorInterrupt : 0u;
                if(received != expectedFlags || counters != 0 || (status & 0xfc06) != expectedErrors)
                {
                    throw new RecoverableException($"{context} IFLAG1={received:x8}, ECR={counters:x8}, ESR1={status:x8}");
                }
                if(corruptCRC)
                {
                    if((bus.ReadDoubleWord(mailbox) & (0xfu << 24)) != empty)
                    {
                        throw new RecoverableException($"{context} delivered the frame with invalid CRC to MB0");
                    }
                    bus.ReadDoubleWord(can + 8); // TIMER unlocks MB0.
                    bus.WriteDoubleWord(can + 0x20, errorInterrupt);
                }
                else CheckMailbox(0, id, payload);
                if(pair) CheckMailbox(1, nextId, secondPayload);

                bool Acknowledged(int edge, int end)
                {
                    var center = (ulong)(end - 9) * bitNanoseconds + bitNanoseconds / 2;
                    return edges[edge] < center && edges[edge + 1] > center && edges[edge + 1] - edges[edge] == 2_000;
                }

                void CheckMailbox(int index, uint frameId, byte[] data)
                {
                    var address = mailbox + 16ul * (ulong)index;
                    if((bus.ReadDoubleWord(address) & 0xffff0000) != (full | (8u << 16)) ||
                        bus.ReadDoubleWord(address + 4) != frameId << 18 ||
                        bus.ReadDoubleWord(address + 8) != BinaryPrimitives.ReadUInt32BigEndian(data) ||
                        bus.ReadDoubleWord(address + 12) != BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(4)))
                    {
                        throw new RecoverableException($"{context} did not deliver all eight bytes of {frameId:X3} to MB{index}");
                    }
                    bus.ReadDoubleWord(can + 8); // TIMER unlocks the mailbox.
                    bus.WriteDoubleWord(flags, 1u << index);
                    bus.WriteDoubleWord(address, empty);
                }

                void Observe(uint levels)
                {
                    var next = (levels & (1u << 5)) != 0;
                    if(next != high) edges.Add(machine.ClockSource.CurrentValue.Ticks - start);
                    high = next;
                }
            }

            static void RunFor(ulong ns) => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(ns));
        }
    }
}
