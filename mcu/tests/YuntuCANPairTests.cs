using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.GPIOPort;

namespace Antmicro.Renode
{
    public static class YuntuCANPairTests
    {
        public static void CheckYuntuCANPairArbitration(this IMachine machine)
        {
            Environment.ExitCode = 1;
            using var pair = new YuntuCANPair(machine);
            pair.Arm(0, 0x123, 0xa5);
            pair.Arm(1, 0x023, 0xa5);
            // One arbitration slot, SOF, ID10 and ID9 precede the first difference.
            pair.AdvanceTo(8_000);
            pair.Expect(((YuntuGPIO)machine["sysbus.gpioe"]).IsDrivingHigh(5) &&
                !((YuntuGPIO)machine["sysbus.gpioc"]).IsDrivingHigh(7), "PE5 loses ID8 to dominant PC7");
            pair.AdvanceTo(9_624);
            pair.Expect(pair.State(0) == TX && pair.State(1) == TX, "both nodes transmit until the ID8 sample");
            pair.AdvanceTo(9_625);
            pair.Expect(pair.State(0) == RX && pair.State(1) == TX, "CAN0 becomes a receiver at the ID8 sample");
            CheckCounters(pair);
            CheckExchange(machine, pair, 1, Frame023, Frame123);
            Console.WriteLine("CAN1 wins ID8 and CAN0 receives, acknowledges and retries once");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuCANPairQueue(this IMachine machine)
        {
            Environment.ExitCode = 1;
            using var pair = new YuntuCANPair(machine);
            pair.Arm(0, 0x123, 0xa5);
            pair.AdvanceTo(1_000);
            pair.Arm(1, 0x023, 0xa5);
            // CAN0's SOF falls halfway through CAN1's pending arbitration slot.
            pair.AdvanceTo(2_000);
            pair.Expect(pair.State(0) == TX && pair.State(1) == RX, "CAN1 receives CAN0's SOF despite its pending MB1");
            pair.AdvanceTo(3_000);
            pair.Expect(pair.State(0) == TX && pair.State(1) == RX, "CAN1's old deadline cannot start a second SOF");
            CheckExchange(machine, pair, 0, Frame123, Frame023);
            Console.WriteLine("CAN1 receives and acknowledges an earlier SOF before transmitting its queued frame");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuCANPairOrder(this IMachine machine)
        {
            Environment.ExitCode = 1;
            using var pair = new YuntuCANPair(machine);
            Check(first: 1, winnerData: 0xa5, retryData: 0x3c);
            Check(first: 0, winnerData: 0x5a, retryData: 0xc3);
            Console.WriteLine("CAN0 wins at ID0 after two stuff bits in either arming order and CAN1 retries after intermission");
            Environment.ExitCode = 0;

            void Check(int first, byte winnerData, byte retryData)
            {
                pair.Sent.Clear();
                pair.Start();
                Arm(first);
                Arm(1 - first);
                // One arbitration slot, SOF, ID10..ID1 and two recessive stuff bits precede ID0.
                pair.AdvanceTo(28_000);
                pair.Expect(pair.State(0) == TX && pair.State(1) == TX, "both contenders transmit through the shared stuffed prefix");
                pair.AdvanceTo(30_000);
                pair.Expect(pair.State(0) == TX && pair.State(1) == RX, "dominant ID0 wins arbitration for CAN0");
                CheckCounters(pair);
                CheckExchange(machine, pair, 0, (0, winnerData, FrameTime(0, winnerData)), (1, retryData, FrameTime(1, retryData)));

                void Arm(int node) => pair.Arm(node, (uint)node, node == 0 ? winnerData : retryData);
            }

            static ulong FrameTime(uint id, byte data) => (ulong)YuntuCANWire.Classic(id, new[] { data }).Length * 2_000;
        }

        private static void CheckExchange(IMachine machine, YuntuCANPair pair, int first,
            (uint Id, byte Payload, ulong Duration) winner, (uint Id, byte Payload, ulong Duration) retry)
        {
            var second = 1 - first;
            var port = (YuntuGPIO)machine[second == 0 ? "sysbus.gpioe" : "sysbus.gpioc"];
            var pin = second == 0 ? 5 : 7;
            var firstEOF = 2_000 + winner.Duration;
            var secondSOF = firstEOF + 6_000; // Three nominal bits of intermission.
            var secondEOF = secondSOF + retry.Duration;
            CheckDelivery(first, winner.Id, winner.Payload, firstEOF, 0);
            pair.AdvanceTo(secondSOF - 1);
            pair.Expect(pair.State(second) != TX && port.IsDrivingHigh(pin), $"CAN{second} waits for the full intermission");
            pair.AdvanceTo(secondSOF);
            pair.Expect(pair.State(second) == TX && !port.IsDrivingHigh(pin) && pair.State(first) == RX,
                $"CAN{second} starts its pending frame immediately after intermission");
            CheckDelivery(second, retry.Id, retry.Payload, secondEOF, 1);
            pair.AdvanceTo(secondEOF + 6_000);
            for(var node = 0; node < 2; node++)
            {
                pair.Expect(pair.Flags(node) == 3 && pair[node].Mailbox0To15.IsSet, $"CAN{node} completes TX and RX with IRQ");
                machine.SystemBus.WriteDoubleWord(YuntuCANPair.Base(node) + 0x30, 3);
                machine.SystemBus.WriteDoubleWord(YuntuCANPair.Base(node) + 0x80, 4u << 24);
            }
            pair.AdvanceTo(secondEOF + 126_000);
            pair.Expect(pair.Sent.Count == 2 && pair.Flags(0) == 0 && pair.Flags(1) == 0, "no duplicate transmission or reception");
            CheckCounters(pair);

            void CheckDelivery(int sender, uint id, byte payload, ulong eof, int previous)
            {
                var receiver = 1 - sender;
                var txFlags = previous == 0 ? 0u : 1u;
                var rxFlags = previous == 0 ? 0u : 2u;
                pair.AdvanceTo(eof - 1);
                pair.Expect(pair.State(receiver) != TX && pair.Sent.Count == previous &&
                    pair.Flags(sender) == txFlags && pair.Flags(receiver) == rxFlags,
                    $"CAN{sender} MB1 remains pending until EOF");
                pair.AdvanceTo(eof);
                pair.Expect(pair.Sent.Count == previous + 1 && pair.Flags(sender) == (txFlags | 2), $"CAN{sender} completes MB1 at EOF");
                var (node, frame) = pair.Sent[^1];
                pair.Expect(node == sender && frame.Id == id && frame.Data.Length == 1 && frame.Data[0] == payload,
                    $"expected CAN{sender} to transmit {id:X3}#{payload:X2}");
                CheckCounters(pair);
                pair.AdvanceTo(eof + 2_020);
                pair.Expect(pair.Flags(receiver) == rxFlags, $"CAN{receiver} MB0 waits for the host copy");
                pair.AdvanceTo(eof + 2_021);
                pair.Expect(pair.Flags(receiver) == (rxFlags | 1), $"CAN{receiver} MB0 raises IFLAG after the host copy");
                pair.CheckClassic(receiver, id, payload);
            }
        }

        private static void CheckCounters(YuntuCANPair pair)
            => pair.Expect(pair.Errors(0) == 0 && pair.Errors(1) == 0, "arbitration cannot increment REC or TEC");

        private const uint TX = 1u << 6, RX = 1u << 3;
        // Both one-byte frames occupy 54 stuffed bits at 500 kbit/s.
        private static readonly (uint Id, byte Payload, ulong Duration) Frame123 = (0x123, 0xa5, 108_000);
        private static readonly (uint Id, byte Payload, ulong Duration) Frame023 = (0x023, 0xa5, 108_000);
    }
}
