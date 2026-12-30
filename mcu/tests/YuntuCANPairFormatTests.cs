using System;
using System.Buffers.Binary;
using Antmicro.Renode.Core;

namespace Antmicro.Renode
{
    public static class YuntuCANPairFormatTests
    {
        public static void CheckYuntuCANPairFormats(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint id = 0x321, extendedId = (id << 18) | 0x12345;
            const uint extended = (1u << 22) | (1u << 21), remote = 1u << 20;
            const byte payload = 0xa5;
            var bus = machine.SystemBus;
            using var pair = new YuntuCANPair(machine);

            Arm(0, extendedId, extended);
            Arm(1, id << 18, remote);
            Check(extendedData: true);
            Arm(1, id << 18, remote);
            pair.Arm(0, id, payload);
            Check(extendedData: false);
            Console.WriteLine("CAN pair resolves shared identifiers at IDE and RTR without duplicate transmissions");
            Environment.ExitCode = 0;

            void Arm(int node, uint identifier, uint format)
            {
                var mb = YuntuCANPair.Base(node) + 0x90;
                bus.WriteDoubleWord(mb, 8u << 24);
                bus.WriteDoubleWord(mb + 4, identifier);
                bus.WriteDoubleWord(mb + 8, (uint)payload << 24);
                bus.WriteDoubleWord(mb, (12u << 24) | (1u << 16) | format);
            }

            void Check(bool extendedData)
            {
                var field = extendedData ? "IDE" : "RTR";
                var winner = extendedData ? 1 : 0;
                YuntuCANPair.RunFor(500_000);
                var sent = pair.Sent;
                pair.Expect(sent.Count == 2 && sent[0].Node == winner && sent[1].Node != winner,
                    $"{field} arbitration must deliver the winner and one retry, observed {sent.Count} frames");
                var data = sent[extendedData ? 1 : 0].Frame;
                var request = sent[extendedData ? 0 : 1].Frame;
                pair.Expect(data.Id == (extendedData ? extendedId : id) && data.ExtendedFormat == extendedData &&
                    !data.RemoteFrame && !data.FDFormat && data.Data.Length == 1 && data.Data[0] == payload &&
                    request.Id == id && !request.ExtendedFormat && request.RemoteFrame && !request.FDFormat,
                    $"{field} arbitration preserves the transmitted identifiers, format and payload");
                for(var node = 0; node < 2; node++)
                {
                    pair.State(node); // Check ESR1 for protocol errors.
                    pair.Expect((pair.Flags(node) & 2) != 0 && pair.Errors(node) == 0, $"{field} arbitration on CAN{node} completes MB1 without errors");
                    bus.WriteDoubleWord(YuntuCANPair.Base(node) + 0x30, 3);
                }
                sent.Clear();
            }
        }

        public static void CheckYuntuCANPairFD(this IMachine machine)
        {
            Environment.ExitCode = 1;
            using var pair = new YuntuCANPair(machine);
            var bus = machine.SystemBus;
            const uint tx = 1u << 6, rx = 1u << 3, classicId = 0x223, fdId = 0x123;
            const ulong nominalBit = 2_000, dataBit = 500;
            var payload = Convert.FromHexString("A55A96693CC34BB46699A55A");
            uint Word(int offset) => BinaryPrimitives.ReadUInt32BigEndian(payload.AsSpan(offset));
            ConfigureFD(machine, 0);
            ConfigureFD(machine, 1);
            YuntuCANPair.RunFor(11 * nominalBit + nominalBit / 2);
            // ISO FD, DLC 9, no dynamic stuff bits. The mixed BRS and CRC delimiter
            // together cost one bit at each rate. Include the initial arbitration slot.
            const ulong fdEnd = nominalBit + 26 * nominalBit + 129 * dataBit;
            const ulong retry = fdEnd + 3 * nominalBit;
            const ulong classicEnd = retry + 53 * nominalBit; // 223#5A has one stuff bit.
            pair.Start();
            // Both counters have half a bit of phase before SOF. Writing TIMER only changes the count.
            bus.WriteDoubleWord(YuntuCANPair.Base(0) + 8, 0);
            bus.WriteDoubleWord(YuntuCANPair.Base(1) + 8, 0);
            var sent = pair.Sent;
            var classic = YuntuCANPair.Base(0) + FDMailbox1;
            var fd = YuntuCANPair.Base(1) + FDMailbox1;
            bus.WriteDoubleWord(classic + 4, classicId << 18);
            bus.WriteDoubleWord(classic + 8, 0x5a000000);
            bus.WriteDoubleWord(classic, 0x0c010000);
            bus.WriteDoubleWord(fd + 4, fdId << 18);
            for(var offset = 0; offset < payload.Length; offset += 4)
                bus.WriteDoubleWord(fd + 8 + (ulong)offset, Word(offset));
            bus.WriteDoubleWord(fd, 0xcc090000); // FD, BRS, TX data, 12 bytes.
            pair.AdvanceTo(7_624);
            pair.Expect(pair.State(0) == tx && pair.State(1) == tx, "both nodes contend before sampling ID9");
            pair.AdvanceTo(7_625);
            pair.Expect(pair.State(0) == rx && pair.State(1) == tx, "CAN0 loses ID9 before the FD format bit");
            // BRS uses the nominal sample point and the data phase tail.
            const ulong brsEnd = nominalBit + 16 * nominalBit + 13 * nominalBit / 16 + dataBit / 4;
            CheckTimerBoundary(brsEnd, 18, "BRS");
            CheckTimerBoundary(brsEnd + dataBit, 19, "ESI");
            CheckTimerBoundary(fdEnd - 9 * nominalBit, 147, "CRC delimiter");
            pair.AdvanceTo(fdEnd - 1);
            pair.Expect(sent.Count == 0 && pair.Flags(0) == 0 && pair.Flags(1) == 0, "no mailbox completes before FD EOF");
            pair.AdvanceTo(fdEnd);
            pair.Expect(sent.Count == 1 && sent[0].Node == 1 && sent[0].Frame.Id == fdId && sent[0].Frame.FDFormat &&
                sent[0].Frame.BitRateSwitch && sent[0].Frame.Data.AsSpan().SequenceEqual(payload) && pair.Flags(1) == 2,
                "CAN1 completes the FD frame at the switched rate");
            pair.AdvanceTo(retry - 1);
            var received = YuntuCANPair.Base(0) + 0x80;
            pair.Expect(pair.State(0) != tx && pair.Flags(0) == 1 && (bus.ReadDoubleWord(received) & 0xffff0000) == 0xc2090000 &&
                bus.ReadDoubleWord(received + 4) == fdId << 18, "CAN0 receives FD, BRS and DLC 9 before retrying");
            for(var offset = 0; offset < payload.Length; offset += 4)
                pair.Expect(bus.ReadDoubleWord(received + 8 + (ulong)offset) == Word(offset), $"CAN0 receives the FD payload at byte {offset}");
            bus.ReadDoubleWord(YuntuCANPair.Base(0) + 8); // TIMER unlocks MB0.

            pair.AdvanceTo(retry);
            pair.Expect(pair.State(0) == tx && pair.State(1) == rx, "CAN0 retries at nominal rate after three intermission bits");
            pair.AdvanceTo(classicEnd - 1);
            pair.Expect(sent.Count == 1 && pair.Flags(0) == 1, "the classic mailbox remains pending until EOF");
            pair.AdvanceTo(classicEnd);
            pair.Expect(sent.Count == 2 && sent[1].Node == 0 && sent[1].Frame.Id == classicId && !sent[1].Frame.FDFormat &&
                !sent[1].Frame.BitRateSwitch && sent[1].Frame.Data.Length == 1 && sent[1].Frame.Data[0] == 0x5a &&
                pair.Flags(0) == 3, "the retry preserves classic 223#5A");
            pair.AdvanceTo(classicEnd + 120_000);
            pair.Expect(sent.Count == 2 && pair.Flags(1) == 3, "CAN1 receives exactly one classic retry");
            pair.CheckClassic(1, classicId, 0x5a);
            pair.Expect(pair.Errors(0) == 0 && pair.Errors(1) == 0, "both nodes have no nominal or fast errors");
            Console.WriteLine("CAN0 receives the winning CAN1 FD BRS payload and retries its classic frame once");
            Environment.ExitCode = 0;

            void CheckTimerBoundary(ulong deadline, uint count, string field)
            {
                pair.AdvanceTo(deadline - 1);
                for(var node = 0; node < 2; node++)
                    pair.Expect(bus.ReadDoubleWord(YuntuCANPair.Base(node) + 8) == count - 1,
                        $"CAN{node} TIMER must wait for the end of {field}");
                pair.AdvanceTo(deadline);
                for(var node = 0; node < 2; node++)
                    pair.Expect(bus.ReadDoubleWord(YuntuCANPair.Base(node) + 8) == count,
                        $"CAN{node} TIMER must advance at the end of {field}");
            }
        }

        internal static void ConfigureFD(IMachine machine, int node)
        {
            const uint halt = 1u << 28, fdEnable = 1u << 11, iso = 1u << 12;
            var bus = machine.SystemBus;
            var address = YuntuCANPair.Base(node);
            var frozen = bus.ReadDoubleWord(address) | halt;
            bus.WriteDoubleWord(address, frozen);
            bus.WriteDoubleWord(address, frozen | fdEnable);
            bus.WriteDoubleWord(address + 0x34, bus.ReadDoubleWord(address + 0x34) | iso);
            bus.WriteDoubleWord(address + 0x50, 0x802010c2); // 500 kbit/s nominal.
            bus.WriteDoubleWord(address + 0xc04, 0x00000c21); // 2 Mbit/s data.
            bus.WriteDoubleWord(address + 0xc00, 0x80010000); // FDRATE, 16-byte payloads in region 0.
            bus.WriteDoubleWord(address + FDMailbox1, 8u << 24);
            bus.WriteDoubleWord(address, (frozen | fdEnable) & ~halt);
        }

        private const ulong FDMailbox1 = 0x80 + 8 + 16;
    }
}
