using System;
using System.Collections.Generic;
using Antmicro.Renode.Core;
using Antmicro.Renode.Core.CAN;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CAN;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuFlexCANPadTests
    {
        public static void CheckYuntuCANTxPad(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const ulong input = 0x40011410, mask = CAN0 + 0x28;
            const uint softwareReset = 2, pullDown = 2, pullUp = 3;
            var bus = machine.SystemBus;
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var port = (YuntuGPIO)machine["sysbus.gpioe"];
            ((CortexM)machine["sysbus.cpu"]).IsHalted = true;
            var sent = new List<CANMessageFrame>();
            var reset = false;
            var interrupts = 0;
            can.SetHostAck(true);
            Configure();
            can.FrameSent += sent.Add;
            can.Mailbox0To15.AddStateChangedHook(RecordInterrupt);
            port.OutputsChanged += ResetOnSOF;
            try
            {
                Arm(bus);
                RunFor(BitTime - 1);
                Expect(!reset && port.IsDrivingHigh(TxPin), "PE5 stays recessive until arbitration starts");
                RunFor(1);
                Expect(reset && bus.ReadDoubleWord(Control) == 0, "the SOF falling edge resets CAN0 synchronously");
                Expect((bus.ReadDoubleWord(input) & TxMask) != 0, "PE5 releases the dominant level during SWREN");
                bus.WriteDoubleWord(TxMux, Alt5 | pullDown);
                Expect((bus.ReadDoubleWord(input) & TxMask) == 0, "PE5 follows the pull-down during SWREN");
                bus.WriteDoubleWord(IPC48, ClockEnable);
                RunFor(Completion);
                Expect(sent.Count == 0 && interrupts == 0 && !can.Mailbox0To15.IsSet && bus.ReadDoubleWord(Flags) == 0,
                    "the abandoned transmission cannot reach the peer or publish an IRQ");

                Configure();
                Arm(bus);
                RunFor(BitTime);
                Expect((bus.ReadDoubleWord(input) & TxMask) == 0, "the replacement frame starts with dominant SOF");
                RunFor(Completion - BitTime - 1);
                Expect(sent.Count == 0 && interrupts == 0 && bus.ReadDoubleWord(Flags) == 0,
                    "the replacement transmission waits for its own EOF");
                RunFor(1);
                CheckSingleFrame(sent);
                Expect(port.IsDrivingHigh(TxPin) && interrupts == 1 && can.Mailbox0To15.IsSet && bus.ReadDoubleWord(Flags) == 1,
                    "PE5 is recessive and only the fresh mailbox completion asserts the IRQ");
            }
            finally
            {
                port.OutputsChanged -= ResetOnSOF;
                can.Mailbox0To15.RemoveStateChangedHook(RecordInterrupt);
                can.FrameSent -= sent.Add;
            }
            Console.WriteLine("CAN0 SWREN on PE5 SOF releases TXD and preserves the next transmission");
            Environment.ExitCode = 0;

            void Configure()
            {
                const uint disable = 1u << 31, peripheralClock = 1u << 13;
                const uint nominalTiming = 0x05320004; // 48 MHz fast bus, 96 cycles per bit.
                bus.WriteDoubleWord(IPC48, ClockEnable);
                bus.WriteDoubleWord(RxMux, Alt5);
                bus.WriteDoubleWord(TxMux, Alt5 | pullDown);
                var frozen = bus.ReadDoubleWord(CAN0) | NoSelfReception;
                bus.WriteDoubleWord(CAN0, frozen | disable);
                bus.WriteDoubleWord(Control, peripheralClock);
                bus.WriteDoubleWord(CAN0, frozen);
                bus.WriteDoubleWord(Control, nominalTiming | peripheralClock);
                bus.WriteDoubleWord(mask, 1);
                bus.WriteDoubleWord(CAN0, frozen & ~Halt);
                RunFor(Integration);
                Expect(port.IsDrivingHigh(TxPin), "CAN0 drives idle PE5 high against its pull-down");
                // A released output cannot produce a dominant SOF against this bias.
                bus.WriteDoubleWord(TxMux, Alt5 | pullUp);
            }

            void ResetOnSOF(uint levels)
            {
                if(reset || (levels & TxMask) != 0) return;
                reset = true;
                bus.WriteDoubleWord(IPC48, ClockEnable | softwareReset);
            }

            void RecordInterrupt(bool high)
            {
                if(high) interrupts++;
            }
        }

        public static void CheckYuntuCANAckPad(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint listenOnly = 1u << 3, rxEmpty = 4u << 24;
            // ACK slot, delimiter and seven EOF bits.
            const ulong ackStart = Completion - 9 * BitTime;
            var bus = machine.SystemBus;
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var port = (YuntuGPIO)machine["sysbus.gpioe"];
            ConfigureCrystalPads(machine);
            CheckReplay(silent: false, interruptRx: false);
            CheckReplay(silent: true, interruptRx: false);
            CheckReplay(silent: false, interruptRx: true);
            Console.WriteLine("CAN0 drives PE5 only during the ACK slot of a valid reception");
            Environment.ExitCode = 0;

            void CheckReplay(bool silent, bool interruptRx)
            {
                can.Reset();
                var frozen = bus.ReadDoubleWord(CAN0) & ~0x7fu;
                bus.WriteDoubleWord(CAN0, frozen);
                bus.WriteDoubleWord(Control, CrystalTiming | (silent ? listenOnly : 0));
                bus.WriteDoubleWord(CAN0 + 0x10, 0x1ffc0000);
                bus.WriteDoubleWord(Mailbox + 4, FrameId << 18);
                bus.WriteDoubleWord(Mailbox, rxEmpty);
                bus.WriteDoubleWord(CAN0, frozen & ~Halt);
                // An independent receiver supplies the bus ACK even in listen-only mode.
                can.SetHostAck(true);
                RunFor(Integration);

                var context = $"CAN0 PE5, listen-only={silent}, RX remux={interruptRx}";
                var acknowledge = !silent && !interruptRx;
                var high = port.IsDrivingHigh(TxPin);
                var edges = 0;
                Expect(high, $"{context}: TXD must be recessive before SOF");
                port.OutputsChanged += Observe;
                try
                {
                    can.QueueReplayFrame("123#A5");
                    RunFor(10 * BitTime);
                    if(interruptRx) bus.WriteDoubleWord(RxMux, GPIOFunction);
                    RunFor(BitTime);
                    if(interruptRx) bus.WriteDoubleWord(RxMux, Alt5);
                    RunFor(ackStart - 11 * BitTime - 1);
                    Expect(high && edges == 0, $"{context}: TXD changed before the ACK slot");
                    RunFor(1);
                    Expect(high == !acknowledge, $"{context}: wrong TXD level at the start of ACK");
                    RunFor(BitTime - 1);
                    Expect(high == !acknowledge, $"{context}: wrong TXD level one ns before the ACK delimiter");
                    RunFor(1);
                    Expect(high, $"{context}: TXD must be recessive at the ACK delimiter");
                    RunFor(12 * BitTime);
                    Expect(edges == (acknowledge ? 2 : 0), $"{context}: unexpected TXD transitions through intermission");
                    Expect(((bus.ReadDoubleWord(Flags) & 1) != 0) == !interruptRx, $"{context}: unexpected MB0 delivery");
                    if(!interruptRx) Expect(bus.ReadDoubleWord(Mailbox + 8) >> 24 == Payload, $"{context}: wrong MB0 payload");
                }
                finally
                {
                    port.OutputsChanged -= Observe;
                }

                void Observe(uint levels)
                {
                    var next = (levels & TxMask) != 0;
                    if(next != high) edges++;
                    high = next;
                }
            }
        }

        public static void CheckYuntuCANTxAckDelimiter(this IMachine machine)
            => CheckTxAckDelimiter(machine, fractional: false);

        public static void CheckYuntuCANTxFractionalErrorFlag(this IMachine machine)
            => CheckTxAckDelimiter(machine, fractional: true);

        private static void CheckTxAckDelimiter(IMachine machine, bool fractional)
        {
            Environment.ExitCode = 1;
            const ulong ecr = CAN0 + 0x1c, esr = CAN0 + 0x20;
            const uint errorMask = 1u << 14, bit1Error = 1u << 15, errorInterrupt = 1u << 1;
            // 123#A5 has 45 bits before ACK. Round once from SOF at either clock rate.
            ulong Boundary(ulong bits) => fractional ? FractionalBoundary(bits) : bits * BitTime;
            var ack = Boundary(45);
            var sample = fractional ? ((47UL * 65 - 15) * 7_000 + 191) / 192 : Boundary(47) - 375;
            var flag = Boundary(47);
            var release = Boundary(47 + 6);
            var retry = Boundary(47 + 6 + 8 + 3);
            var bus = machine.SystemBus;
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var port = (YuntuGPIO)machine["sysbus.gpioe"];
            ConfigureCrystalPads(machine);
            port.OnGPIO(4, true);
            can.SetHostAck(false);
            if(fractional)
            {
                ConfigureFractionalTiming(bus, errorMask);
            }
            else
            {
                bus.WriteDoubleWord(Control, CrystalTiming | errorMask);
            }
            bus.WriteDoubleWord(CAN0, (bus.ReadDoubleWord(CAN0) | NoSelfReception) & ~Halt);
            RunFor(Boundary(11));
            var sent = new List<CANMessageFrame>();
            can.FrameSent += sent.Add;
            try
            {
                Arm(bus);
                RunFor(BitTime + ack);
                // The peer acknowledges, then holds RXD dominant through the delimiter sample.
                port.OnGPIO(4, false);
                RunFor(sample - ack - 1);
                Expect(!can.BusError.IsSet && bus.ReadDoubleWord(ecr) == 0, "ACK itself is not a bit error");
                RunFor(1);
                Expect(can.BusError.IsSet && bus.ReadDoubleWord(ecr) == 8 && (bus.ReadDoubleWord(esr) & bit1Error) != 0,
                    "The dominant ACK delimiter raises BIT1ERR and adds eight to TEC at the sample point");
                bus.WriteDoubleWord(esr, errorInterrupt);
                port.OnGPIO(4, true);
                RunFor(flag - sample - 1);
                Expect(!can.BusError.IsSet && port.IsDrivingHigh(TxPin), "TXD remains recessive through the sample tail");
                RunFor(1);
                Expect(port.IsDrivingLow(TxPin), "The active error flag starts on the following bit");
                RunFor(release - flag - 1);
                Expect(port.IsDrivingLow(TxPin), "The active error flag holds through the sixth bit");
                RunFor(1);
                Expect(port.IsDrivingHigh(TxPin), $"The active error flag ends {release} ns after SOF");
                RunFor(retry - release - 1);
                Expect(sent.Count == 0 && bus.ReadDoubleWord(Flags) == 0 && port.IsDrivingHigh(TxPin),
                    "The failed frame does not complete and retry waits through intermission");
                RunFor(1);
                Expect(port.IsDrivingLow(TxPin), "MB0 retries at the first free slot");
                RunFor(ack);
                port.OnGPIO(4, false);
                RunFor(sample - ack - 1);
                port.OnGPIO(4, true);
                RunFor(Boundary(54) - sample + 1);
                CheckSingleFrame(sent);
                Expect(bus.ReadDoubleWord(Flags) == 1 && bus.ReadDoubleWord(ecr) == 7 && !can.BusError.IsSet,
                    "Releasing RXD just before the retry's delimiter sample completes MB0 once");
            }
            finally
            {
                can.FrameSent -= sent.Add;
            }
            Console.WriteLine("CAN0 samples the ACK delimiter and retries a failed transmission");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuCANTxOverload(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const ulong ecr = CAN0 + 0x1c, esr = CAN0 + 0x20, nextMailbox = Mailbox + 16;
            const uint errorMask = 1u << 14, nextId = 0x12f;
            var bus = machine.SystemBus;
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var port = (YuntuGPIO)machine["sysbus.gpioe"];
            ConfigureCrystalPads(machine);
            port.OnGPIO(4, true);
            can.SetHostAck(false);
            bus.WriteDoubleWord(Control, CrystalTiming | errorMask);
            var frozen = (bus.ReadDoubleWord(CAN0) & ~0x7fu) | NoSelfReception | 1;
            bus.WriteDoubleWord(CAN0, frozen);
            bus.WriteDoubleWord(CAN0, frozen & ~Halt);
            RunFor(Integration);
            var sent = new List<CANMessageFrame>();
            can.FrameSent += sent.Add;
            try
            {
                Check(1);
                Check(2);

                can.Reset();
                ConfigureFractionalTiming(bus, errorMask);
                bus.WriteDoubleWord(CAN0, frozen);
                bus.WriteDoubleWord(ecr, 130); // Remain error-passive after both successful ACKs.
                bus.WriteDoubleWord(CAN0, frozen & ~Halt);
                RunFor(FractionalBoundary(11));
                Check(1, fractionalPassive: true);
            }
            finally
            {
                can.FrameSent -= sent.Add;
                can.SetHostAck(true);
            }
            Console.WriteLine("CAN0 preserves MB0 at EOF and delays MB1 for overload on either of the first two intermission bits");
            Environment.ExitCode = 0;

            void Check(ulong intermissionBit, bool fractionalPassive = false)
            {
                ulong Boundary(ulong bits) => fractionalPassive ? FractionalBoundary(bits) : bits * BitTime;
                const ulong eof = 54;
                var flag = eof + intermissionBit;
                var release = flag + 6;
                var idle = release + 8 + 3;
                sent.Clear();
                bus.WriteDoubleWord(Flags, 3);
                Arm(bus);
                RunFor(BitTime);
                bus.WriteDoubleWord(nextMailbox + 4, nextId << 18);
                bus.WriteDoubleWord(nextMailbox + 8, Payload << 24);
                bus.WriteDoubleWord(nextMailbox, 0x0c010000);
                Acknowledge(eof);
                Expect(sent.Count == 0 && bus.ReadDoubleWord(Flags) == 0, "MB0 waits for the last nanosecond of EOF");
                RunFor(1);
                CheckSingleFrame(sent);
                Expect(bus.ReadDoubleWord(Flags) == 1 && port.IsDrivingHigh(TxPin), "only MB0 completes at EOF");

                if(intermissionBit == 2) RunFor(Boundary(flag - 1) - Boundary(eof));
                port.OnGPIO(4, false);
                RunFor(Boundary(flag) - Boundary(flag - 1) - 1);
                Expect(port.IsDrivingHigh(TxPin), $"PE5 stays recessive through intermission bit {intermissionBit}");
                port.OnGPIO(4, true);
                RunFor(1);
                Expect(port.IsDrivingLow(TxPin), "the local overload flag starts on the next bit");
                RunFor(Boundary(release) - Boundary(flag) - 1);
                Expect(port.IsDrivingLow(TxPin), "PE5 holds all six dominant overload bits");
                RunFor(1);
                Expect(port.IsDrivingHigh(TxPin), "PE5 releases at the start of the overload delimiter");
                RunFor(Boundary(idle) - Boundary(release) - 1);
                CheckSingleFrame(sent);
                Expect(port.IsDrivingHigh(TxPin) && bus.ReadDoubleWord(Flags) == 1,
                    "MB0 stays complete and MB1 waits through eight delimiter and three intermission bits");
                Expect(!can.BusError.IsSet && bus.ReadDoubleWord(ecr) == (fractionalPassive ? 129u : 0u) &&
                    (bus.ReadDoubleWord(esr) & 0xfc06) == 0, "overload raises no protocol error and preserves both counters");
                if(fractionalPassive)
                {
                    // The overload extends the original SOF phase to bit 72. Eight more bits end at 189584 ns.
                    RunFor(Boundary(idle + 8) - Boundary(idle));
                    Expect(port.IsDrivingHigh(TxPin) && bus.ReadDoubleWord(Flags) == 1 && sent.Count == 1,
                        "error-passive MB1 still waits at 189583 ns after MB0 SOF");
                }
                RunFor(1);
                Expect(port.IsDrivingLow(TxPin), "MB1 starts at the first free bit after overload");

                var nextBits = YuntuCANWire.Classic(nextId, new byte[] { (byte)Payload });
                Acknowledge((ulong)nextBits.Length);
                Expect(sent.Count == 1 && bus.ReadDoubleWord(Flags) == 1, "MB1 must reach its own EOF");
                RunFor(1);
                Expect(sent.Count == 2 && sent[1].Id == nextId && sent[1].Data.Length == 1 && sent[1].Data[0] == Payload &&
                    bus.ReadDoubleWord(Flags) == 3 && bus.ReadDoubleWord(ecr) == (fractionalPassive ? 128u : 0u),
                    "MB1 completes once without retrying MB0");
                RunFor(Boundary(fractionalPassive ? 11ul : 3ul));

                void Acknowledge(ulong frameBits)
                {
                    RunFor(Boundary(frameBits - 9));
                    port.OnGPIO(4, false);
                    RunFor(Boundary(frameBits - 8) - Boundary(frameBits - 9));
                    port.OnGPIO(4, true);
                    RunFor(Boundary(frameBits) - Boundary(frameBits - 8) - 1);
                }
            }
        }

        public static void CheckYuntuCANTxMissingAckPassive(this IMachine machine)
            => CheckTxMissingAck(machine, initial: 130, peerFlag: true);

        public static void CheckYuntuCANTxMissingAckIsolated(this IMachine machine)
            => CheckTxMissingAck(machine, initial: 130, peerFlag: false);

        public static void CheckYuntuCANTxMissingAckActive(this IMachine machine)
            => CheckTxMissingAck(machine, initial: 0, peerFlag: true);

        public static void CheckYuntuCANTxMissingAckThreshold(this IMachine machine)
            => CheckTxMissingAck(machine, initial: 120, peerFlag: false);

        private static void CheckTxMissingAck(IMachine machine, uint initial, bool peerFlag)
        {
            Environment.ExitCode = 1;
            const ulong ecr = CAN0 + 0x1c, esr = CAN0 + 0x20;
            const uint errorMask = 1u << 14, ackError = 1u << 13, bit1Error = 1u << 15, errorInterrupt = 1u << 1;
            const uint faultMask = 3u << 4, errorPassive = 1u << 4;
            const ulong sample = 1_625, ackEnd = Completion - 8 * BitTime;
            var passive = initial >= 128;
            var afterAck = passive ? initial : initial + 8;
            var beforeRetry = peerFlag ? afterAck + 8 : afterAck;
            var bus = machine.SystemBus;
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var port = (YuntuGPIO)machine["sysbus.gpioe"];
            ConfigureCrystalPads(machine);
            port.OnGPIO(4, true);
            can.SetHostAck(false);
            bus.WriteDoubleWord(Control, CrystalTiming | errorMask);
            bus.WriteDoubleWord(ecr, initial);
            bus.WriteDoubleWord(CAN0, (bus.ReadDoubleWord(CAN0) | NoSelfReception) & ~Halt);
            RunFor(Integration);
            var sent = new List<CANMessageFrame>();
            can.FrameSent += sent.Add;
            try
            {
                Arm(bus);
                RunFor(ackEnd);
                Expect(can.BusError.IsSet && (bus.ReadDoubleWord(esr) & (ackError | bit1Error)) == ackError
                    && bus.ReadDoubleWord(ecr) == afterAck, "Missing ACK charges only an error-active transmitter immediately");
                bus.WriteDoubleWord(esr, errorInterrupt);
                // The flag uses the state before the ACK error, suspension uses the state after it.
                Expect((bus.ReadDoubleWord(esr) & faultMask) == (afterAck >= 128 ? errorPassive : 0)
                    && (passive ? port.IsDrivingHigh(TxPin) : port.IsDrivingLow(TxPin)),
                    "The error that raises TEC to 128 must still start an active flag");
                RunFor((passive && peerFlag ? 1UL : 6UL) * BitTime - 1);
                Expect(passive ? port.IsDrivingHigh(TxPin) : port.IsDrivingLow(TxPin),
                    "TXD must hold the local error flag");
                RunFor(1);
                Expect(port.IsDrivingHigh(TxPin), "TXD is recessive after the local active flag");
                if(peerFlag)
                {
                    // A peer starts its six-bit flag on our second passive bit, or holds
                    // the bus dominant for eight more bits after our six active bits.
                    port.OnGPIO(4, false);
                    RunFor((passive ? 0UL : 7UL) * BitTime + sample - 1);
                    Expect(bus.ReadDoubleWord(ecr) == afterAck && port.IsDrivingHigh(TxPin),
                        "TEC waits for the first dominant passive sample or the eighth dominant extension sample");
                    RunFor(1);
                    Expect(bus.ReadDoubleWord(ecr) == beforeRetry && !can.BusError.IsSet,
                        "The peer's dominant sample adds eight to TEC without a second error interrupt");
                    RunFor((passive ? 6UL : 1UL) * BitTime - sample);
                    port.OnGPIO(4, true);
                }
                // Count the delimiter, intermission and optional suspension from the last dominant bit.
                RunFor((8UL + 3 + (beforeRetry >= 128 ? 8UL : 0UL)) * BitTime - 1);
                Expect(bus.ReadDoubleWord(ecr) == beforeRetry && (bus.ReadDoubleWord(esr) & bit1Error) == 0
                    && port.IsDrivingHigh(TxPin) && sent.Count == 0 && bus.ReadDoubleWord(Flags) == 0,
                    "TEC must remain stable and MB0 must wait until the end of intermission and suspension");
                RunFor(1);
                Expect(port.IsDrivingLow(TxPin), "MB0 retries on the first eligible bit");
                RunFor(ackEnd - 2 * BitTime); // No arbitration delay on retry, stop at the start of ACK.
                port.OnGPIO(4, false);
                RunFor(BitTime);
                port.OnGPIO(4, true);
                RunFor(8 * BitTime);
                CheckSingleFrame(sent);
                Expect(bus.ReadDoubleWord(Flags) == 1 && bus.ReadDoubleWord(ecr) == beforeRetry - 1 && !can.BusError.IsSet
                    && (bus.ReadDoubleWord(esr) & faultMask) == (beforeRetry - 1 >= 128 ? errorPassive : 0),
                    "The acknowledged retry completes once, decrements TEC and restores Error Active below 128");
            }
            finally
            {
                can.FrameSent -= sent.Add;
            }
            if(initial == 0)
            {
                RunFor(3 * BitTime);
                CheckResetDuringIntermission();
            }
            Console.WriteLine($"CAN0 recovers from missing ACK (initial TEC={initial}, peer flag={peerFlag})");
            Environment.ExitCode = 0;

            void CheckResetDuringIntermission()
            {
                // Prescaler 32 instead of 2 leaves enough time for CAN0 to reintegrate at 500 kbit/s
                // and start receiving a new frame before the old third intermission bit would end.
                const uint slowTiming = 0x1f320004, softwareReset = 2, receiving = 1u << 3;
                const ulong slowBit = 16 * BitTime, slowSample = 16 * sample;
                const ulong oldRelease = 2 * slowBit - slowSample;
                can.Reset();
                can.SetHostAck(false);
                bus.WriteDoubleWord(Control, slowTiming | errorMask);
                bus.WriteDoubleWord(CAN0, (bus.ReadDoubleWord(CAN0) | NoSelfReception) & ~Halt);
                RunFor(11 * slowBit);
                Arm(bus);
                RunFor(BitTime + (46 + 6 + 8 + 1) * slowBit + slowSample);
                Expect(bus.ReadDoubleWord(ecr) == 8 && (bus.ReadDoubleWord(esr) & ackError) != 0 && port.IsDrivingHigh(TxPin),
                    "the unacknowledged MB0 is waiting at the second recessive intermission sample");

                bus.WriteDoubleWord(IPC48, ClockEnable | softwareReset);
                bus.WriteDoubleWord(IPC48, ClockEnable);
                can.SetHostAck(true);
                bus.WriteDoubleWord(Control, CrystalTiming);
                bus.WriteDoubleWord(Mailbox + 4, FrameId << 18);
                bus.WriteDoubleWord(Mailbox, 4u << 24);
                bus.WriteDoubleWord(CAN0, bus.ReadDoubleWord(CAN0) & ~Halt);
                RunFor(Integration);
                can.QueueReplayFrame("123#A5");
                RunFor(oldRelease - Integration - 1);
                Expect((bus.ReadDoubleWord(esr) & receiving) != 0, "the replacement frame is on the wire before the old deadline");
                RunFor(1);
                Expect((bus.ReadDoubleWord(esr) & receiving) != 0, "the cancelled TX intermission cannot end a new reception");
                RunFor(Completion);
                Expect(bus.ReadDoubleWord(Flags) == 1 && bus.ReadDoubleWord(Mailbox + 8) >> 24 == Payload &&
                    bus.ReadDoubleWord(ecr) == 0, "MB0 receives the replacement frame without a stale TX retry");
            }
        }

        public static void CheckYuntuCANArbitrationPad(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const ulong input = 0x40011410;
            const uint pullUp = 3;
            // 023#A5 has CRC-15 0x0b70. Its 42 bits through CRC gain stuff bits at wire indices 5 and 18.
            const ulong ackStart = (1 + 42 + 2 + 1) * BitTime; // Arbitration window, stuffed prefix, CRC delimiter.
            const ulong retryStart = ackStart + (1 + 1 + 7 + 3) * BitTime; // ACK, delimiter, EOF and intermission.
            var bus = machine.SystemBus;
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var port = (YuntuGPIO)machine["sysbus.gpioe"];
            ConfigureCrystalPads(machine);
            bus.WriteDoubleWord(TxMux, Alt5 | pullUp);
            bus.WriteDoubleWord(Control, CrystalTiming);
            bus.WriteDoubleWord(CAN0, (bus.ReadDoubleWord(CAN0) | NoSelfReception) & ~Halt);
            RunFor(Integration);

            var sent = new List<CANMessageFrame>();
            var high = port.IsDrivingHigh(TxPin);
            var edges = 0;
            ulong elapsed = 0;
            Expect(high, "CAN0 drives recessive TXD before arbitration");
            can.SetHostAck(true);
            can.FrameSent += sent.Add;
            port.OutputsChanged += Observe;
            try
            {
                Arm(bus);
                can.QueueReplayFrame("023#A5");
                CheckEdge(BitTime, false, "CAN0 drives dominant SOF alongside the peer");
                CheckEdge(4 * BitTime, true, "after SOF and two shared dominant ID bits, CAN0 loses on ID8");
                CheckEdge(ackStart, false, "CAN0 stays recessive until acknowledging 023#A5");
                CheckEdge(ackStart + BitTime, true, "CAN0 releases TXD at the ACK delimiter");
                CheckEdge(retryStart, false, "MB0 retries immediately after the peer's intermission");
                RunFor(Completion - BitTime - 1);
                Expect(sent.Count == 0 && (bus.ReadDoubleWord(Flags) & 1) == 0,
                    "losing arbitration cannot complete MB0 before the retry reaches EOF");
                RunFor(1);
                CheckSingleFrame(sent);
                Expect((bus.ReadDoubleWord(Flags) & 1) != 0 && port.IsDrivingHigh(TxPin),
                    "the retry completes MB0 with TXD recessive at EOF");
                RunFor(Completion + 3 * BitTime);
                CheckSingleFrame(sent);
            }
            finally
            {
                port.OutputsChanged -= Observe;
                can.FrameSent -= sent.Add;
            }
            Console.WriteLine("CAN0 loses on ID8, acknowledges 023#A5 and retries 123#A5 once on PE5");
            Environment.ExitCode = 0;

            void Observe(uint levels)
            {
                var next = (levels & TxMask) != 0;
                if(next != high) edges++;
                high = next;
            }

            void CheckEdge(ulong deadline, bool expectedHigh, string description)
            {
                RunFor(deadline - elapsed - 1);
                Expect(edges == 0 && high != expectedHigh, $"{description}: unexpected edge before {deadline} ns");
                RunFor(1);
                // A released TXD would also clear the GPIO drive bit, but the pull-up would read high.
                Expect(edges == 1 && high == expectedHigh && ((bus.ReadDoubleWord(input) & TxMask) != 0) == expectedHigh,
                    $"{description}: wrong PE5 drive at {deadline} ns");
                edges = 0;
                elapsed = deadline;
            }
        }

        public static void CheckYuntuCANTransmitRemux(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const ulong status = CAN0 + 0x20;
            const uint transmitting = 1u << 6;
            var bus = machine.SystemBus;
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            ConfigureCrystalPads(machine);
            bus.WriteDoubleWord(Control, CrystalTiming);
            bus.WriteDoubleWord(CAN0, (bus.ReadDoubleWord(CAN0) | NoSelfReception) & ~Halt);
            RunFor(Integration);

            var sent = new List<CANMessageFrame>();
            can.SetHostAck(true);
            can.FrameSent += sent.Add;
            try
            {
                Arm(bus);
                RunFor(40_000);
                Expect((bus.ReadDoubleWord(status) & transmitting) != 0, "CAN0 must be transmitting before PE5 leaves ALT5");
                bus.WriteDoubleWord(TxMux, GPIOFunction);
                RunFor(40_000);
                bus.WriteDoubleWord(TxMux, Alt5);
                RunFor(Completion - 80_000);
                Expect(sent.Count == 0 && (bus.ReadDoubleWord(Flags) & 1) == 0,
                    "restoring PE5 before EOF cannot complete the interrupted CAN0 frame");

                // The pending mailbox must retry without a second guest write.
                RunFor(300_000);
                CheckSingleFrame(sent);
                Expect((bus.ReadDoubleWord(Flags) & 1) != 0, "CAN0 completes MB0 after retry");
            }
            finally
            {
                can.FrameSent -= sent.Add;
            }
            Console.WriteLine("CAN0 retries a classic frame interrupted by PE5 remux");
            Environment.ExitCode = 0;
        }

        private static void ConfigureCrystalPads(IMachine machine)
        {
            ((CortexM)machine["sysbus.cpu"]).IsHalted = true;
            var bus = machine.SystemBus;
            bus.WriteDoubleWord(IPC48, ClockEnable);
            bus.WriteDoubleWord(0x4007c018, 0x1811); // FXOSC
            RunFor(500_000);
            bus.WriteDoubleWord(RxMux, Alt5);
            bus.WriteDoubleWord(TxMux, Alt5);
        }

        private static ulong FractionalBoundary(ulong bits) => (bits * 65 * 7_000 + 191) / 192;

        private static void ConfigureFractionalTiming(IBusController bus, uint errorMask)
        {
            const uint disable = 1u << 31, peripheralClock = 1u << 13, timing = 0x04222003;
            const ulong scu = 0x4007c000;
            bus.WriteDoubleWord(scu + 4, 0x301); // FAST_BUS = PLL / 4.
            bus.WriteDoubleWord(scu + 0x20, 0x000f0611); // FIRC / 7 * 16 / 2.
            bus.WriteDoubleWord(scu, 1);
            RunFor(400_000);
            Expect((bus.ReadDoubleWord(scu + 8) & 0x23) == 0x21, "The fractional PLL is locked and selected");
            var frozen = bus.ReadDoubleWord(CAN0);
            bus.WriteDoubleWord(CAN0, frozen | disable);
            bus.WriteDoubleWord(Control, peripheralClock);
            bus.WriteDoubleWord(CAN0, frozen);
            bus.WriteDoubleWord(Control, timing | errorMask); // 65 cycles per bit at 192 MHz / 7.
        }

        private static void Arm(IBusController bus)
        {
            bus.WriteDoubleWord(Mailbox + 4, FrameId << 18);
            bus.WriteDoubleWord(Mailbox + 8, Payload << 24);
            bus.WriteDoubleWord(Mailbox, 0x0c010000); // MB0, classic data frame, DLC 1.
        }

        private static void CheckSingleFrame(List<CANMessageFrame> sent)
        {
            Expect(sent.Count == 1, $"expected exactly one CAN0 transmission, got {sent.Count}");
            var frame = sent[0];
            Expect(frame.Id == FrameId && !frame.ExtendedFormat && !frame.RemoteFrame && !frame.FDFormat &&
                frame.Data.Length == 1 && frame.Data[0] == Payload, "the peer receives a classic 123#A5");
        }

        private static void RunFor(ulong nanoseconds)
            => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(nanoseconds));

        private static void Expect(bool condition, string description)
        {
            if(!condition) throw new RecoverableException(description);
        }

        private const ulong CAN0 = 0x40030000, Control = CAN0 + 4, Flags = CAN0 + 0x30, Mailbox = CAN0 + 0x80;
        private const ulong IPC48 = 0x4007d0c0, RxMux = 0x40016010, TxMux = RxMux + 4;
        private const int TxPin = 5;
        private const uint TxMask = 1u << TxPin, Alt5 = 5u << 8, GPIOFunction = 1u << 8;
        private const uint ClockEnable = 1, Halt = 1u << 28, NoSelfReception = 1u << 17;
        private const uint CrystalTiming = 0x01320004; // 500 kbit/s from the 16 MHz crystal.
        private const uint FrameId = 0x123, Payload = 0xa5;
        // One arbitration slot and 54 bits through EOF, including stuffing, for 123#A5.
        private const ulong BitTime = 2_000, Integration = 11 * BitTime, Completion = (1 + 54) * BitTime;
    }
}
