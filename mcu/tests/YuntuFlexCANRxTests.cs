using System;
using System.Collections.Generic;
using System.Linq;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CAN;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuFlexCANRxTests
    {
        public static void CheckYuntuCANRxCancel(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint gpio = 1u << 8, receiving = 1u << 3, sentinel = 0x718293a4;
            var bus = machine.SystemBus;
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var port = PreparePads(machine);
            var bits = YuntuCANWire.Classic(StandardId, new byte[] { 0xa5 });
            var ackStart = (ulong)(bits.Length - 9) * BitTime;
            CheckCancellation("PE4 remux", PE4, gpio, Alt5);
            CheckCancellation("IPC48 gate", IPC48, 0, 1);
            Console.WriteLine("CAN0 discards PE4 frames interrupted by RX remux or clock gating");
            Environment.ExitCode = 0;

            void CheckCancellation(string reason, ulong register, uint off, uint on)
            {
                can.Reset();
                var frozen = FreezeStandard(bus, sentinel: sentinel);
                bus.WriteDoubleWord(CAN0 + 0x28, 1);
                Start(bus, frozen);

                var interrupted = false;
                var restored = false;
                var interrupts = 0;
                var acknowledgements = 0;
                ulong? dominantAt = null;
                can.Mailbox0To15.AddStateChangedHook(ObserveIRQ);
                port.OutputsChanged += ObserveTX;
                try
                {
                    machine.ScheduleAction(TimeInterval.FromMicroseconds(40u), _ =>
                    {
                        interrupted = (bus.ReadDoubleWord(ESR1) & receiving) != 0;
                        bus.WriteDoubleWord(register, off);
                    });
                    machine.ScheduleAction(TimeInterval.FromMicroseconds(80u), _ =>
                    {
                        bus.WriteDoubleWord(register, on);
                        restored = true;
                    });
                    YuntuCANWire.Send(machine, port, 4, bits);
                    RunFor(Integration);
                    Expect(interrupted && restored, $"{reason} must interrupt an active reception and end before ACK");
                    Expect(acknowledgements == 0 && interrupts == 0 && !can.Mailbox0To15.IsSet,
                        $"{reason} must suppress the abandoned frame's ACK and mailbox IRQ");
                    Expect((bus.ReadDoubleWord(Flags) & 1) == 0 && bus.ReadDoubleWord(Mailbox + 8) == sentinel,
                        $"{reason} must leave MB0 untouched");

                    // No reset or mailbox rearm between the abandoned frame and the intact one.
                    var start = machine.ClockSource.CurrentValue.Ticks;
                    YuntuCANWire.Send(machine, port, 4, bits);
                    RunFor(Integration);
                    Expect(acknowledgements == 1 && dominantAt == start + ackStart && port.IsDrivingHigh(5),
                        $"{reason} must allow exactly one ACK at the next frame's ACK slot");
                    Expect(interrupts == 1 && can.Mailbox0To15.IsSet && (bus.ReadDoubleWord(Flags) & 1) != 0,
                        $"{reason} must allow one mailbox interrupt for the next frame");
                    Expect(bus.ReadDoubleWord(Mailbox + 8) == 0xa5000000, $"{reason} must deliver the next payload");
                }
                finally
                {
                    port.OutputsChanged -= ObserveTX;
                    can.Mailbox0To15.RemoveStateChangedHook(ObserveIRQ);
                }

                void ObserveIRQ(bool high)
                {
                    if(high) interrupts++;
                }

                void ObserveTX(uint levels)
                {
                    // A gated transmitter releases PE5. Count only driven edges after clock restoration.
                    if(!restored || (levels & (1u << 5)) != 0) return;
                    acknowledgements++;
                    dominantAt = machine.ClockSource.CurrentValue.Ticks;
                }
            }
        }

        public static void CheckYuntuCANRxErrors(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const ulong ecr = CAN0 + 0x1c;
            const uint errorMask = 1u << 14, sentinel = 0xdeadbeef;
            const uint stuffError = 1u << 10, formError = 1u << 11, crcError = 1u << 12, errors = (0x3fu << 10) | ErrorInterrupt;
            var bus = machine.SystemBus;
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var port = PreparePads(machine);
            var frozen = FreezeStandard(bus, errorMask, sentinel);
            bus.WriteDoubleWord(CAN0 + 0x28, 1);
            Start(bus, frozen);

            var payload = new byte[] { 0xa5 };
            var crc = YuntuCANWire.Classic(StandardId, payload, corruptCRC: true);
            // A CRC mismatch suppresses ACK and delays the error flag until after the ACK delimiter.
            Reject("CRC", crc, crc.Length - 7, crcError, 1);

            var form = YuntuCANWire.Classic(StandardId, payload);
            form[form.Length - 10] = false; // Dominant CRC delimiter.
            Reject("form", form, form.Length - 9, formError, 2);

            var stuff = YuntuCANWire.Classic(StandardId, payload);
            // RTR, IDE, r0 and the first two DLC bits are dominant. Violate stuffing, then release the bus.
            const int firstStuff = 17;
            stuff[firstStuff] = false;
            Array.Fill(stuff, true, firstStuff + 1, stuff.Length - firstStuff - 1);
            Reject("stuff", stuff, firstStuff + 1, stuffError, 3);

            var valid = YuntuCANWire.Classic(StandardId, new byte[] { 0x5a });
            CheckPulse(machine, port, "ACK", valid, valid.Length - 9, width: 1, settleBits: 14);
            Expect((bus.ReadDoubleWord(ESR1) & errors) == 0 && !can.BusError.IsSet, "valid frame raises no protocol error");
            Expect(bus.ReadDoubleWord(ecr) == 2u << 8, "valid frame decrements REC only");
            Expect(bus.ReadDoubleWord(Flags) == 1 && can.Mailbox0To15.IsSet &&
                (bus.ReadDoubleWord(Mailbox) & Code) == Full && bus.ReadDoubleWord(Mailbox + 8) >> 24 == 0x5a,
                "MB0 receives 123#5A after the malformed frames");
            bus.ReadDoubleWord(CAN0 + 8);
            Console.WriteLine("CAN0 rejects CRC, form and stuff errors on PE4, signals on PE5 and receives the next valid frame");
            Environment.ExitCode = 0;

            void Reject(string cause, bool[] bits, int flagStart, uint detail, uint rec)
            {
                CheckPulse(machine, port, cause, bits, flagStart, width: 6, settleBits: 14);
                Expect((bus.ReadDoubleWord(ESR1) & errors) == (detail | ErrorInterrupt) && can.BusError.IsSet,
                    $"{cause} sets its ESR1 detail and asserts ERRINT");
                Expect(bus.ReadDoubleWord(ecr) == rec << 8, $"{cause} increments REC only");
                Expect(bus.ReadDoubleWord(Flags) == 0 && !can.Mailbox0To15.IsSet &&
                    (bus.ReadDoubleWord(Mailbox) & Code) == Empty && bus.ReadDoubleWord(Mailbox + 8) == sentinel,
                    $"{cause} leaves MB0 untouched");
                bus.ReadDoubleWord(CAN0 + 8); // TIMER unlocks MB0 after reading C/S.
                bus.WriteDoubleWord(ESR1, ErrorInterrupt);
                Expect(!can.BusError.IsSet, $"{cause} IRQ clears on ERRINT acknowledgement");
            }
        }

        public static void CheckYuntuCANRxOverload(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const ulong ecr = CAN0 + 0x1c, tx = Mailbox + 16;
            const uint txId = 0x456, errorMask = 1u << 14, errors = (0x3fu << 10) | ErrorInterrupt;
            const uint formError = 1u << 11;
            const int flagBits = 6, delimiterBits = 8, intermissionBits = 3;
            var bus = machine.SystemBus;
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var port = PreparePads(machine);
            var frame = YuntuCANWire.Classic(StandardId, new byte[] { 0x5a });
            var txDuration = (ulong)YuntuCANWire.Classic(txId, Array.Empty<byte>()).Length * BitTime;
            Check("last EOF bit", frame.Length - 1);
            Check("first intermission bit", frame.Length);
            Check("second intermission bit", frame.Length + 1, extraDominant: 2);
            Check("second delimiter bit", frame.Length, dominantDelimiterBit: 2, rec: 1, expectedErrors: formError | ErrorInterrupt);
            Check("last delimiter bit", frame.Length, dominantDelimiterBit: delimiterBits);
            Check("extended overload flag", frame.Length, extraDominant: 8, rec: 8);
            Console.WriteLine("CAN0 preserves RX through overload and waits for the recessive delimiter and intermission before TX");
            Environment.ExitCode = 0;

            void Check(string cause, int trigger, int extraDominant = 0, int dominantDelimiterBit = 0,
                uint rec = 0, uint expectedErrors = 0)
            {
                can.Reset();
                var frozen = FreezeStandard(bus, errorMask, lastMailbox: 1);
                bus.WriteDoubleWord(CAN0 + 0x28, 1);
                Start(bus, frozen);

                var flagStart = trigger + 1;
                var bits = new bool[flagStart];
                Array.Fill(bits, true);
                frame.CopyTo(bits, 0);
                bits[trigger] = false;
                var ack = frame.Length - 9;
                var edges = new List<int> { ack, ack + 1, flagStart, flagStart + flagBits };
                if(dominantDelimiterBit != 0)
                {
                    var nextFlag = flagStart + flagBits + extraDominant + dominantDelimiterBit;
                    edges.Add(nextFlag);
                    edges.Add(nextFlag + flagBits);
                }
                CheckEdges(machine, port, cause, () =>
                {
                    // Queue MB1 during RX so it must wait for the first free bit.
                    machine.ScheduleAction(TimeInterval.FromNanoseconds(10 * BitTime), _ =>
                    {
                        bus.WriteDoubleWord(tx + 4, txId << 18);
                        bus.WriteDoubleWord(tx, 0x0c000000);
                    });
                    YuntuCANWire.Send(machine, port, 4, bits);
                    Expect(port.IsDrivingLow(5), $"{cause}: PE5 must drive the overload flag on the next bit");
                    // A later peer flag can keep RXD dominant after our six bits.
                    RunFor(flagBits * BitTime);
                    if(extraDominant != 0)
                    {
                        RunFor((ulong)(extraDominant - 1) * BitTime);
                        Expect(bus.ReadDoubleWord(ecr) == 0, $"{cause}: REC must stay clear before the eighth extra dominant bit");
                        RunFor(BitTime);
                        Expect(bus.ReadDoubleWord(ecr) == rec << 8, $"{cause}: expected REC={rec} after {extraDominant} extra bits");
                    }
                    port.OnGPIO(4, true);
                    if(dominantDelimiterBit != 0)
                    {
                        RunFor((ulong)(dominantDelimiterBit - 1) * BitTime);
                        port.OnGPIO(4, false);
                        RunFor((1 + flagBits) * BitTime);
                        port.OnGPIO(4, true);
                    }
                    RunFor((delimiterBits + intermissionBits) * BitTime - 1);
                }, edges.ToArray());

                Expect(bus.ReadDoubleWord(Flags) == 1 && can.Mailbox0To15.IsSet &&
                    (bus.ReadDoubleWord(Mailbox) & Code) == Full && bus.ReadDoubleWord(Mailbox + 8) >> 24 == 0x5a,
                    $"{cause}: MB0 must retain the acknowledged frame and its IRQ while MB1 waits");
                bus.ReadDoubleWord(CAN0 + 8); // TIMER unlocks MB0.
                var counters = bus.ReadDoubleWord(ecr);
                var status = bus.ReadDoubleWord(ESR1);
                Expect(counters == rec << 8 && (status & errors) == expectedErrors && can.BusError.IsSet == (expectedErrors != 0),
                    $"{cause}: expected TEC=0, REC={rec} and error flags {expectedErrors:x8}, got ECR={counters:x8} ESR1={status:x8}");
                RunFor(1);
                Expect(port.IsDrivingLow(5), $"{cause}: MB1 SOF must immediately follow intermission");
                RunFor(txDuration);
                Expect(bus.ReadDoubleWord(Flags) == 3 && bus.ReadDoubleWord(ecr) == rec << 8,
                    $"{cause}: MB1 must complete at EOF without disturbing MB0");
            }
        }

        public static void CheckYuntuCANRxListen(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint listenOnly = 1u << 3, bit0Error = 1u << 14;
            var bus = machine.SystemBus;
            var port = PreparePads(machine);
            var frozen = FreezeStandard(bus, listenOnly);
            Start(bus, frozen);

            var recessive = port.IsDrivingHigh(5);
            port.OutputsChanged += ObserveTX;
            try
            {
                YuntuCANWire.Send(machine, port, 4, YuntuCANWire.Classic(StandardId, new byte[] { 0xa5 }));
                RunFor(14 * BitTime);
                Expect(recessive, "listen-only must not drive ACK or an error flag on PE5");
                Expect((bus.ReadDoubleWord(ESR1) & (bit0Error | ErrorInterrupt)) == (bit0Error | ErrorInterrupt),
                    "a recessive ACK slot on PE4 sets BIT0ERR and ERRINT");
                Expect(bus.ReadDoubleWord(Flags) == 0 && (bus.ReadDoubleWord(Mailbox) & Code) == Empty,
                    "MB0 rejects the unacknowledged frame");
                bus.ReadDoubleWord(CAN0 + 8); // TIMER unlocks MB0.
                bus.WriteDoubleWord(ESR1, ErrorInterrupt);

                var bits = YuntuCANWire.Classic(StandardId, new byte[] { 0x5a });
                bits[^9] = false; // Another receiver drives the ACK slot dominant on the bus.
                YuntuCANWire.Send(machine, port, 4, bits);
                RunFor(3 * BitTime);
                Expect(recessive, "PE5 must remain recessive while another receiver acknowledges");
                Expect((bus.ReadDoubleWord(ESR1) & (bit0Error | ErrorInterrupt)) == 0, "a dominant ACK raises no error");
                Expect(bus.ReadDoubleWord(Flags) == 1 && (bus.ReadDoubleWord(Mailbox) & Code) == Full &&
                    bus.ReadDoubleWord(Mailbox + 8) >> 24 == 0x5a, "MB0 receives only the acknowledged frame");
                bus.ReadDoubleWord(CAN0 + 8);
            }
            finally
            {
                port.OutputsChanged -= ObserveTX;
            }
            Console.WriteLine("CAN0 listen-only samples ACK on PE4 and keeps PE5 recessive");
            Environment.ExitCode = 0;

            void ObserveTX(uint levels) => recessive &= (levels & (1u << 5)) != 0;
        }

        public static void CheckYuntuCANRxFormats(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint storeRemote = 1u << 17;
            const uint ide = 1u << 21, srr = 1u << 22, rtr = 1u << 20;
            const uint extendedId = 0x18da01f1, remoteId = 0x305, rawId = 0x621;
            const uint sentinel0 = 0xaabbccdd, sentinel1 = 0x12345678;
            var bus = machine.SystemBus;
            var port = PreparePads(machine);
            var frozen = Freeze(bus, lastMailbox: 2);
            bus.WriteDoubleWord(CAN0 + 0x34, bus.ReadDoubleWord(CAN0 + 0x34) | storeRemote);
            bus.WriteDoubleWord(CAN0 + 0x10, 0x1fffffff);
            Arm(0, extendedId, ide);
            Arm(1, remoteId << 18, 0);
            Arm(2, rawId << 18, 0);
            Start(bus, frozen);

            Check(0, YuntuCANWire.Classic(extendedId, new byte[] { 0x11, 0x22, 0x33, 0x44 }, extended: true),
                extendedId, ide | srr | (4u << 16), 0x11223344, sentinel1);
            Check(1, YuntuCANWire.Classic(remoteId, Array.Empty<byte>(), remote: true, dlc: 6),
                remoteId << 18, rtr | (6u << 16), sentinel0, sentinel1);
            Check(2, YuntuCANWire.Classic(rawId, new byte[] { 0xff, 0, 0x55, 0xaa, 0x81, 0x42, 0x24, 0x18 }, dlc: 15),
                rawId << 18, 15u << 16, 0xff0055aa, 0x81422418);
            Console.WriteLine("CAN0 PE4 receives extended, remote and raw DLC frames and acknowledges on PE5");
            Environment.ExitCode = 0;

            void Arm(uint index, uint id, uint format)
            {
                var mb = Mailbox + index * 16;
                bus.WriteDoubleWord(mb + 4, id);
                bus.WriteDoubleWord(mb + 8, sentinel0);
                bus.WriteDoubleWord(mb + 12, sentinel1);
                bus.WriteDoubleWord(mb, Empty | format);
            }

            void Check(int index, bool[] bits, uint id, uint format, uint first, uint last)
            {
                var mb = Mailbox + (ulong)index * 16;
                CheckPulse(machine, port, $"MB{index} ACK", bits, bits.Length - 9, width: 1, settleBits: 3);
                var received = bus.ReadDoubleWord(Flags);
                var header = bus.ReadDoubleWord(mb);
                var actualId = bus.ReadDoubleWord(mb + 4);
                var data0 = bus.ReadDoubleWord(mb + 8);
                var data1 = bus.ReadDoubleWord(mb + 12);
                bus.ReadDoubleWord(CAN0 + 8); // TIMER unlocks the mailbox.
                Expect(received == (1u << index) && (header & 0xffff0000) == (Full | format) &&
                    actualId == id && data0 == first && data1 == last,
                    $"CAN0 MB{index} IFLAG={received:x8}, CS={header:x8}, ID={actualId:x8}, DATA={data0:x8}{data1:x8}");
                bus.WriteDoubleWord(Flags, 1u << index);
            }
        }

        private static YuntuGPIO PreparePads(IMachine machine)
        {
            var bus = machine.SystemBus;
            var port = (YuntuGPIO)machine["sysbus.gpioe"];
            ((CortexM)machine["sysbus.cpu"]).IsHalted = true;
            port.OnGPIO(4, true);
            bus.WriteDoubleWord(IPC48, 1);
            bus.WriteDoubleWord(0x4007c018, 0x1811); // Enable the 16 MHz crystal.
            RunFor(500_000);
            bus.WriteDoubleWord(PE4, Alt5);
            bus.WriteDoubleWord(PE5, Alt5);
            return port;
        }

        private static uint Freeze(IBusController bus, uint options = 0, uint lastMailbox = 0)
        {
            var frozen = (bus.ReadDoubleWord(CAN0) & ~0x7fu) | lastMailbox;
            bus.WriteDoubleWord(CAN0, frozen);
            bus.WriteDoubleWord(CAN0 + 4, 0x01320004 | options); // 500 kbit/s at 16 MHz.
            return frozen;
        }

        private static uint FreezeStandard(IBusController bus, uint options = 0, uint? sentinel = null, uint lastMailbox = 0)
        {
            var frozen = Freeze(bus, options, lastMailbox);
            bus.WriteDoubleWord(CAN0 + 0x10, 0x1ffc0000);
            bus.WriteDoubleWord(Mailbox + 4, StandardId << 18);
            if(sentinel.HasValue) bus.WriteDoubleWord(Mailbox + 8, sentinel.Value);
            bus.WriteDoubleWord(Mailbox, Empty);
            return frozen;
        }

        private static void Start(IBusController bus, uint frozen)
        {
            bus.WriteDoubleWord(CAN0, frozen & ~Halt);
            RunFor(Integration);
        }

        private static void CheckPulse(IMachine machine, YuntuGPIO port, string cause, bool[] bits,
            int firstBit, int width, ulong settleBits)
            => CheckEdges(machine, port, cause, () =>
            {
                YuntuCANWire.Send(machine, port, 4, bits);
                RunFor(settleBits * BitTime);
            }, firstBit, firstBit + width);

        private static void CheckEdges(IMachine machine, YuntuGPIO port, string cause, Action drive, params int[] expected)
        {
            var high = port.IsDrivingHigh(5);
            Expect(high, $"PE5 must be recessive before {cause}");
            var edges = new List<ulong>();
            var start = machine.ClockSource.CurrentValue.Ticks;
            port.OutputsChanged += Observe;
            try
            {
                drive();
            }
            finally
            {
                port.OutputsChanged -= Observe;
            }
            Expect(high && expected.Select(bit => (ulong)bit * BitTime).SequenceEqual(edges),
                $"{cause} expected PE5 edges at bits {string.Join(", ", expected)}, observed edges in ns: {string.Join(", ", edges)}");

            void Observe(uint levels)
            {
                var next = (levels & (1u << 5)) != 0;
                if(next != high) edges.Add(machine.ClockSource.CurrentValue.Ticks - start);
                high = next;
            }
        }

        private static void RunFor(ulong ns)
            => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(ns));

        private static void Expect(bool condition, string message)
        {
            if(!condition) throw new RecoverableException(message);
        }

        private const ulong CAN0 = 0x40030000, IPC48 = 0x4007d0c0, PE4 = 0x40016010, PE5 = 0x40016014;
        private const ulong ESR1 = CAN0 + 0x20, Flags = CAN0 + 0x30, Mailbox = CAN0 + 0x80;
        private const uint Alt5 = 5u << 8, Halt = 1u << 28, ErrorInterrupt = 1u << 1;
        private const uint StandardId = 0x123, Code = 15u << 24, Empty = 4u << 24, Full = 2u << 24;
        private const ulong BitTime = 2_000, Integration = 11 * BitTime;
    }
}
