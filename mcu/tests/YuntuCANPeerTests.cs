using System;
using System.Buffers.Binary;
using System.Linq;
using Antmicro.Renode.Core;
using Antmicro.Renode.Core.CAN;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.CAN;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuCANPeerTests
    {
        public static void CheckYuntuCANDiagnosticPeer(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            using var peer = Configure(machine, 0x721, 0x729);
            var request = new byte[] { 0x11, 0x22, 0x33, 0x44, 0x00, 0xff, 0x55, 0xaa };
            peer.Exchange(0x721, new[] { request }, 1);
            Expect(peer.Responses.Count == 0 && bus.ReadDoubleWord(Flags) == 1 && can.Mailbox0To15.IsSet,
                "only MB0 signals reception of the peer request");
            Expect(Received(machine, 0x721, request), "MB0 contains the eight request bytes from PE4 under standard ID 721");
            bus.WriteDoubleWord(Flags, 1);
            Expect(!can.Mailbox0To15.IsSet, "the RX interrupt clears before MB1 is armed");

            var response = new byte[] { 0xde, 0xad, 0xbe, 0xef, 0x80, 0xff, 0x00, 0x01 };
            Transmit(machine, 0x729, response);
            EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMilliseconds(1u));
            peer.CheckPending();
            Expect(peer.Responses.Count == 1 && peer.Responses[0].Data.SequenceEqual(response),
                "the peer decodes one exact 729 response from PE5");
            Expect(bus.ReadDoubleWord(Flags) == 2 && can.Mailbox0To15.IsSet && bus.ReadDoubleWord(CAN0 + 0x1c) == 0,
                "the peer acknowledges MB1 without transmission or reception errors");
            Console.WriteLine("CAN0 exchanges a 721 request and a 729 response with the diagnostic peer on PE4 and PE5");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuCANPeerMuxLoss(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const ulong pe5 = 0x40016014;
            var bus = machine.SystemBus;
            var port = (YuntuGPIO)machine["sysbus.gpioe"];
            var emulation = EmulationManager.Instance.CurrentEmulation;
            var request = new byte[8];
            var next = new byte[] { 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88 };
            var duration = Duration(0x721, request);
            using(var peer = Configure(machine, 0x721, 0x729))
            {
                var selected = bus.ReadDoubleWord(pe5);
                var start = machine.ClockSource.CurrentValue.Ticks;
                peer.Send(0x721, request);
                emulation.RunFor(TimeInterval.FromNanoseconds(duration));
                bus.WriteDoubleWord(pe5, 0);
                emulation.RunFor(TimeInterval.FromNanoseconds(1u));
                bus.WriteDoubleWord(pe5, selected);
                emulation.RunFor(TimeInterval.FromNanoseconds(Intermission));
                peer.CheckPending();
                Expect(peer.LastRequestStart.Ticks == start && peer.LastRequestEnd.Ticks == start + duration,
                    "Losing PE5 during intermission preserves the completed request");
                Expect(Received(machine, 0x721, request), "MB0 received the first request");
                Rearm();

                // Lose and restore PE5 between the last EOF sample and the completion callback.
                peer.Send(0x721, request);
                emulation.RunFor(TimeInterval.FromNanoseconds(duration - 2));
                bus.WriteDoubleWord(pe5, 0);
                emulation.RunFor(TimeInterval.FromNanoseconds(1u));
                bus.WriteDoubleWord(pe5, selected);
                emulation.RunFor(TimeInterval.FromNanoseconds(Intermission + 1));
                Expect(peer.LastRequestStart.Ticks == start && peer.LastRequestEnd.Ticks == start + duration,
                    "An interrupted EOF must not replace the previous request timestamps");
                ExpectRejected(peer.CheckPending, "CheckPending must report the interrupted request");
                ExpectRejected(() => peer.Send(0x721, next), "A disconnected peer must reject new requests after remux");
                Expect(port.IsExternalHigh(4), "Rejecting a new request must not replay the interrupted SOF");
                Rearm();
                bus.WriteDoubleWord(0x40016010, (5u << 8) | 3); // Keep RX recessive while replacing the peer.
            }

            using var connected = new YuntuCANPeer(machine, 0x729);
            var restart = machine.ClockSource.CurrentValue.Ticks;
            connected.Exchange(0x721, new[] { next }, 1);
            Expect(connected.LastRequestStart.Ticks == restart && connected.LastRequestEnd.Ticks == restart + Duration(0x721, next)
                && Received(machine, 0x721, next), "The new peer sends only the new request on PE4");
            Rearm();
            connected.Send(0x721, request);
            // After SOF and three recessive ID bits, ID7 would drive PE4 low.
            emulation.RunFor(TimeInterval.FromNanoseconds(4 * BitTime - 1));
            Expect(port.IsExternalHigh(4), "The peer is recessive before ID7");
            bus.WriteDoubleWord(pe5, 0);
            emulation.RunFor(TimeInterval.FromNanoseconds(1u));
            Expect(port.IsExternalHigh(4), "The peer must not drive ID7 after PE5 loses its CAN mux");
            emulation.RunFor(TimeInterval.FromMicroseconds(300u));
            Expect(connected.LastRequestEnd.Ticks == restart + Duration(0x721, next) && connected.Responses.Count == 0,
                "A disconnected peer cannot report a complete frame");
            Console.WriteLine("CAN0 peer aborts interrupted requests on mux loss and preserves completed frames");
            Environment.ExitCode = 0;

            void Rearm()
            {
                bus.WriteDoubleWord(Flags, 1);
                bus.WriteDoubleWord(RX, 4u << 24);
            }

            static void ExpectRejected(Action action, string message)
            {
                try
                {
                    action();
                }
                catch(RecoverableException)
                {
                    return;
                }
                throw new RecoverableException(message);
            }
        }

        public static void CheckYuntuCANDiagnosticArbitration(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var port = (YuntuGPIO)machine["sysbus.gpioe"];
            using var peer = Configure(machine, 0x721, 0x729);
            var first = new byte[] { 0x11, 0x22, 0x33, 0x44, 0x00, 0xff, 0x55, 0xaa };
            var second = new byte[] { 0x12, 0x34, 0x56, 0x78, 0x9a, 0xbc, 0xde, 0xf0 };
            var periodic = new byte[] { 0xde, 0xad, 0xbe, 0xef, 0x80, 0xff, 0x00, 0x01 };
            var firstEOF = Duration(0x721, first);
            var simultaneousSOF = firstEOF + Intermission;
            var periodicEOF = simultaneousSOF + Duration(0x26d, periodic);
            var start = machine.ClockSource.CurrentValue.Ticks;
            var receivedFirst = false;
            var wonID10 = false;
            var sent = 0;
            var sentAtEOF = false;

            // Queue MB1 during the first request. Both nodes start again as intermission ends.
            machine.ScheduleAction(TimeInterval.FromNanoseconds(10 * BitTime), _ => Transmit(machine, 0x26d, periodic));
            machine.ScheduleAction(TimeInterval.FromNanoseconds(firstEOF + 3_000), _ =>
            {
                receivedFirst = bus.ReadDoubleWord(Flags) == 1 && can.Mailbox0To15.IsSet && Received(machine, 0x721, first);
                bus.WriteDoubleWord(Flags, 1);
                bus.WriteDoubleWord(RX, 4u << 24);
            });
            machine.ScheduleAction(TimeInterval.FromNanoseconds(simultaneousSOF + BitTime + SamplePoint), _ =>
            {
                // ID10 is recessive for 721 but dominant for 26D.
                wonID10 = port.IsDrivingLow(5) && !port.IsExternalHigh(4) && (bus.ReadDoubleWord(CAN0 + 0x20) & (1u << 6)) != 0;
            });
            can.FrameSent += Observe;
            try
            {
                peer.Exchange(0x721, new[] { first, second }, 1);
            }
            finally
            {
                can.FrameSent -= Observe;
            }
            Expect(receivedFirst && wonID10, "CAN0 receives the first request and wins ID10 against the second");
            Expect(peer.LastRequestEnd.Ticks == start + periodicEOF + Intermission + Duration(0x721, second),
                "The request timestamp follows the successful retry, including the winning frame and intermission");
            Expect(sent == 1 && sentAtEOF && peer.Responses.Count == 0, "only the periodic 26D completes at the contested slot's EOF");
            Expect(bus.ReadDoubleWord(Flags) == 3 && can.Mailbox0To15.IsSet && Received(machine, 0x721, second),
                "the peer retries its second 721 request after acknowledging 26D");
            Expect(bus.ReadDoubleWord(CAN0 + 0x1c) == 0, "arbitration and retry leave REC and TEC at zero");
            Console.WriteLine("CAN0 wins ID10 with 26D and acknowledges both 721 requests on the diagnostic bus");
            Environment.ExitCode = 0;

            void Observe(CANMessageFrame frame)
            {
                sent++;
                sentAtEOF = machine.ClockSource.CurrentValue.Ticks - start == periodicEOF &&
                    frame.Id == 0x26d && !frame.ExtendedFormat && !frame.FDFormat && !frame.RemoteFrame &&
                    frame.Data.SequenceEqual(periodic);
            }
        }

        public static void CheckYuntuCANLightingArbitration(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint brightness = 0x2a4, lamps = 0x1f0, report = 0x26d;
            const uint receiving = 1u << 3, transmitting = 1u << 6;
            var bus = machine.SystemBus;
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var port = (YuntuGPIO)machine["sysbus.gpioe"];
            using var peer = Configure(machine, brightness, report);
            var level = new byte[] { 0, 0, 0, 0, 8, 0, 0, 0 };
            var lights = new byte[] { 0, 8, 0, 0, 0, 0, 0, 0 };
            var periodic = new byte[] { 0xde, 0xad, 0xbe, 0xef, 8, 0xff, 0, 1 };
            var firstEOF = Duration(brightness, level);
            var simultaneousSOF = firstEOF + Intermission;
            var id9Sample = simultaneousSOF + 2 * BitTime + SamplePoint;
            var winnerEOF = simultaneousSOF + Duration(lamps, lights);
            var retryEOF = winnerEOF + Intermission + Duration(report, periodic);
            var start = machine.ClockSource.CurrentValue.Ticks;
            machine.ScheduleAction(TimeInterval.FromNanoseconds(10 * BitTime), _ => Transmit(machine, report, periodic));
            peer.Send(brightness, level);
            peer.Send(lamps, lights);
            AdvanceTo(firstEOF + 3_000);
            Expect(bus.ReadDoubleWord(Flags) == 1 && can.Mailbox0To15.IsSet && Received(machine, brightness, level),
                "MB0 receives the 2A4 brightness request before arbitration");
            bus.WriteDoubleWord(Flags, 1);
            bus.WriteDoubleWord(RX, 0);
            ArmReceive(machine, lamps);
            Expect(!can.Mailbox0To15.IsSet, "MB0 releases the IRQ before 1F0");

            // 26D and 1F0 both drive ID10 low. Only 1F0 drives ID9 low.
            AdvanceTo(id9Sample - 1);
            Expect(State() == transmitting && port.IsDrivingHigh(5) && !port.IsExternalHigh(4),
                "26D drives recessive PE5 while PE4 sees dominant ID9");
            AdvanceTo(id9Sample);
            Expect(State() == receiving && bus.ReadDoubleWord(Flags) == 0 && !can.Mailbox0To15.IsSet,
                "CAN0 loses ID9 and begins reception without completing MB1");
            AdvanceTo(winnerEOF + 3_000);
            Expect(bus.ReadDoubleWord(Flags) == 1 && can.Mailbox0To15.IsSet && Received(machine, lamps, lights),
                "MB0 receives the winning 1F0 lighting request");
            bus.WriteDoubleWord(Flags, 1);
            Expect(!can.Mailbox0To15.IsSet, "the winner's RX interrupt clears before retry");
            AdvanceTo(retryEOF - 1);
            Expect(bus.ReadDoubleWord(Flags) == 0 && !can.Mailbox0To15.IsSet && peer.Responses.Count == 0,
                "neither the bridge nor MB1 completes before the last EOF bit of the retry");
            AdvanceTo(retryEOF);
            Expect(bus.ReadDoubleWord(Flags) == 2 && can.Mailbox0To15.IsSet && peer.Responses.Count == 1,
                "MB1 and the peer complete at the same EOF");
            AdvanceTo(retryEOF + Intermission + Duration(report, periodic));
            peer.CheckPending();
            Expect(peer.Responses.Count == 1 && peer.Responses[0].Data.SequenceEqual(periodic)
                && peer.Responses[0].Start.Ticks - start == winnerEOF + Intermission &&
                peer.Responses[0].Time.Ticks - start == retryEOF,
                "PE5 carries exactly one 26D response in the first retry slot");
            Expect(bus.ReadDoubleWord(Flags) == 2 && can.Mailbox0To15.IsSet && bus.ReadDoubleWord(CAN0 + 0x1c) == 0,
                "only MB1 signals completion and both error counters remain zero");
            Console.WriteLine("CAN0 loses ID9 to 1F0 after 2A4 and retries 26D once on PE5");
            Environment.ExitCode = 0;

            uint State() => bus.ReadDoubleWord(CAN0 + 0x20) & (receiving | transmitting);
            void AdvanceTo(ulong ticks) => EmulationManager.Instance.CurrentEmulation.RunFor(
                TimeInterval.FromNanoseconds(start + ticks - machine.ClockSource.CurrentValue.Ticks));
        }

        private static ulong Duration(uint id, byte[] data) => (ulong)YuntuCANWire.Classic(id, data).Length * BitTime;

        private static void Transmit(IMachine machine, uint id, byte[] data)
        {
            var bus = machine.SystemBus;
            bus.WriteDoubleWord(TX + 4, id << 18);
            bus.WriteDoubleWord(TX + 8, BinaryPrimitives.ReadUInt32BigEndian(data));
            bus.WriteDoubleWord(TX + 12, BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(4)));
            bus.WriteDoubleWord(TX, 0x0c080000);
        }

        private static YuntuCANPeer Configure(IMachine machine, uint requestId, uint responseId)
        {
            const uint halt = 1u << 28, disableSelfReception = 1u << 17, alt5 = 5u << 8, pullUp = 3;
            var bus = machine.SystemBus;
            var port = (YuntuGPIO)machine["sysbus.gpioe"];
            var emulation = EmulationManager.Instance.CurrentEmulation;
            ((CortexM)machine["sysbus.cpu"]).IsHalted = true;
            bus.WriteDoubleWord(0x4007d0c0, 1); // IPC48
            bus.WriteDoubleWord(0x4007c018, 0x1811); // FXOSC
            emulation.RunFor(TimeInterval.FromMicroseconds(500u));
            port.OnGPIO(4, true);
            bus.WriteDoubleWord(0x40016010, alt5);
            bus.WriteDoubleWord(0x40016014, alt5 | pullUp);
            var frozen = (bus.ReadDoubleWord(CAN0) & ~0x7fu) | disableSelfReception | 1u;
            bus.WriteDoubleWord(CAN0, frozen);
            bus.WriteDoubleWord(CAN0 + 4, 0x01720004); // 500 kbit/s at 16 MHz.
            bus.WriteDoubleWord(CAN0 + 0x10, 0x1ffc0000);
            ArmReceive(machine, requestId);
            bus.WriteDoubleWord(TX, 8u << 24);
            bus.WriteDoubleWord(CAN0 + 0x28, 3);
            bus.WriteDoubleWord(CAN0, frozen & ~halt);
            return new YuntuCANPeer(machine, responseId);
        }

        private static void ArmReceive(IMachine machine, uint id)
        {
            machine.SystemBus.WriteDoubleWord(RX + 4, id << 18);
            machine.SystemBus.WriteDoubleWord(RX, 4u << 24);
        }

        private static bool Received(IMachine machine, uint id, byte[] request)
        {
            var bus = machine.SystemBus;
            var valid = (bus.ReadDoubleWord(RX) & 0xffff0000) == 0x02080000 && bus.ReadDoubleWord(RX + 4) == id << 18 &&
                bus.ReadDoubleWord(RX + 8) == BinaryPrimitives.ReadUInt32BigEndian(request) &&
                bus.ReadDoubleWord(RX + 12) == BinaryPrimitives.ReadUInt32BigEndian(request.AsSpan(4));
            bus.ReadDoubleWord(CAN0 + 8); // TIMER unlocks MB0.
            return valid;
        }

        private static void Expect(bool condition, string message)
        {
            if(!condition) throw new RecoverableException(message);
        }

        private const ulong BitTime = 2_000, Intermission = 3 * BitTime, SamplePoint = 1_625;
        private const ulong CAN0 = 0x40030000, Flags = CAN0 + 0x30, RX = CAN0 + 0x80, TX = CAN0 + 0x90;
    }
}
