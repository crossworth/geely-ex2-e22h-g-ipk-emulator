using System;
using System.Collections.Generic;
using Antmicro.Renode.Core;
using Antmicro.Renode.Core.CAN;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.CAN;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuFlexCANFDPadTests
    {
        public static void CheckYuntuCANFDPad(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            Configure(machine);

            CheckEdges(machine, DataEdges, () =>
            {
                RunFor(EndOfFrame - 1);
                Expect((bus.ReadDoubleWord(Flags) & 1) == 0, "MB0 completed before EOF");
                RunFor(1);
                Expect((bus.ReadDoubleWord(Flags) & 1) != 0, "MB0 did not complete at EOF");
            });
            Console.WriteLine("CAN0 PE5 follows ISO FD bit rate switching through EOF");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuCANFDTxEOF(this IMachine machine)
            => CheckTxEOF(machine, delayCompensation: false);

        public static void CheckYuntuCANFDDelayCompensation(this IMachine machine)
            => CheckTxEOF(machine, delayCompensation: true);

        private static void CheckTxEOF(IMachine machine, bool delayCompensation)
        {
            Environment.ExitCode = 1;
            const ulong nominalTail = 375, esr = CAN0 + 0x20;
            const uint errorFlags = 0x8010fc06, bit1Error = 1u << 15, errorInterrupt = 1u << 1;
            var bus = machine.SystemBus;
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var port = (YuntuGPIO)machine["sysbus.gpioe"];
            var sent = new List<CANMessageFrame>();
            Configure(machine, delayCompensation: delayCompensation);
            can.SetHostAck(false);
            port.OnGPIO(4, true);
            port.DrivenLowChanged += FollowTX;
            can.FrameSent += sent.Add;
            try
            {
                var edges = new List<ulong>(DataEdges) { EndOfFrame, EndOfFrame + 6 * NominalBit };
                CheckEdges(machine, edges, () =>
                {
                    if(delayCompensation)
                    {
                        RunFor(CRCDelimiterStart);
                        Expect((bus.ReadDoubleWord(FDControl) & 0x3f) == DelayOffset, "TDCVAL must capture the programmed offset");
                        // Cover both the secondary (55,875 ns) and primary (56,125 ns) samples.
                        const ulong pulse = 500;
                        port.OnGPIO(4, false);
                        RunFor(pulse);
                        port.OnGPIO(4, true);
                        Expect(bus.ReadDoubleWord(ECR) == 0 && (bus.ReadDoubleWord(esr) & errorFlags) == 0,
                            "a BRS transmitter with TDC must ignore a dominant CRC delimiter on PE4");
                        RunFor(AckStart - CRCDelimiterStart - pulse);
                    }
                    else
                    {
                        RunFor(AckStart);
                    }
                    Acknowledge();
                    RunFor(7 * NominalBit); // ACK delimiter and the first six EOF bits.
                    port.OnGPIO(4, false);
                    RunFor(NominalBit - nominalTail - 1);
                    Expect(port.IsDrivingHigh(5) && bus.ReadDoubleWord(ECR) == 0 && (bus.ReadDoubleWord(esr) & errorFlags) == 0,
                        "a valid ACK and six recessive EOF bits must leave both counters clear until the final sample");
                    RunFor(1);
                    var status = bus.ReadDoubleWord(esr);
                    Expect((status & errorFlags) == (bit1Error | errorInterrupt) && bus.ReadDoubleWord(ECR) == 8,
                        $"dominant final EOF sample must set nominal BIT1ERR and TEC=8, ESR1={status:x8}");
                    port.OnGPIO(4, true);
                    RunFor(nominalTail + (6 + 8 + 3) * NominalBit - 1);
                    Expect(sent.Count == 0 && bus.ReadDoubleWord(Flags) == 0 && (bus.ReadDoubleWord(Mailbox) & 0x0f000000) == 0x0c000000,
                        "MB0 must remain pending through the active flag, error delimiter and intermission");
                });

                RunFor(1);
                Expect(port.IsDrivingLow(5), "retry SOF must follow the three intermission bits");
                RunFor(AckStart - NominalBit); // The retry starts without an extra arbitration slot.
                Acknowledge();
                RunFor(8 * NominalBit - 1);
                Expect(sent.Count == 0 && bus.ReadDoubleWord(Flags) == 0 && bus.ReadDoubleWord(ECR) == 8,
                    "MB0 must wait for the retry's complete EOF");
                RunFor(1);
                Expect(sent.Count == 1 && sent[0].FDFormat && sent[0].BitRateSwitch && sent[0].Id == 0x123
                    && sent[0].Data.Length == 1 && sent[0].Data[0] == 0xa5 && bus.ReadDoubleWord(Flags) == 1 && bus.ReadDoubleWord(ECR) == 7,
                    "only the valid BRS retry completes MB0 and decrements TEC");
            }
            finally
            {
                can.FrameSent -= sent.Add;
                port.DrivenLowChanged -= FollowTX;
                port.ReleaseExternalInput(4);
                can.SetHostAck(true);
            }
            Console.WriteLine(delayCompensation
                ? "CAN0 FD with TDC ignores the CRC delimiter mismatch and still monitors EOF"
                : "CAN0 FD detects a dominant last EOF bit at nominal rate and retries once");
            Environment.ExitCode = 0;

            void FollowTX(uint _) => port.OnGPIO(4, !port.IsDrivingLow(5));

            void Acknowledge()
            {
                port.OnGPIO(4, false);
                RunFor(NominalBit);
                port.OnGPIO(4, true);
            }
        }

        public static void CheckYuntuCANFDErrorPad(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var bus = machine.SystemBus;
            // A5 vs 25: the first payload bit is sampled at 38,625 ns. The nominal
            // 375 ns tail delays the six-bit active flag until 39,000..51,000 ns.
            CheckCollision("123##525", 0, 38_625, 74_000, 35_750, 37_750, 39_000, 51_000);
            // At TEC=128 our ESI is recessive. The peer drives dominant ESI, and
            // the passive transmitter keeps PE5 recessive from BRS until retry.
            CheckCollision("123##5A5", 128, 36_125, 96_500);
            Console.WriteLine("CAN0 PE5 switches to nominal error timing after FD collisions and stays recessive when passive");
            Environment.ExitCode = 0;

            void CheckCollision(string peer, uint initialTEC, ulong sample, ulong retry, params ulong[] expected)
            {
                Configure(machine, initialTEC);
                CheckEdges(machine, expected, () =>
                {
                    can.QueueReplayFrame(peer);
                    RunFor(sample - 1);
                    Expect(bus.ReadDoubleWord(ECR) == initialTEC, "unexpected error before the conflicting FD sample");
                    RunFor(1);
                    Expect(bus.ReadDoubleWord(ECR) == (8u << 16 | (initialTEC + 8)), "expected a fast transmit bit error");
                    RunFor(retry - sample - 1);
                    Expect((bus.ReadDoubleWord(Flags) & 1) == 0, "the collided MB0 must remain pending");
                });
                RunFor(100_000);
                Expect((bus.ReadDoubleWord(Flags) & 1) != 0, "the FD retry must complete");
            }
        }

        private static void Configure(IMachine machine, uint initialTEC = 0, bool delayCompensation = false)
        {
            const ulong fxosc = 0x4007c018, ipc48 = 0x4007d0c0, pe4 = 0x40016010, pe5 = 0x40016014;
            const uint alt5 = 5u << 8, halt = 1u << 28, noSelfReception = 1u << 17, fdEnable = 1u << 11, iso = 1u << 12;
            const uint rateSwitch = 1u << 31, tdcEnable = 1u << 15;
            var bus = machine.SystemBus;
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            ((CortexM)machine["sysbus.cpu"]).IsHalted = true;
            bus.WriteDoubleWord(ipc48, 1);
            bus.WriteDoubleWord(fxosc, 0x1811);
            RunFor(500_000);
            bus.WriteDoubleWord(pe4, alt5);
            bus.WriteDoubleWord(pe5, alt5);
            can.Reset();
            can.SetHostAck(true);
            var frozen = bus.ReadDoubleWord(CAN0) | fdEnable | noSelfReception;
            bus.WriteDoubleWord(CAN0, frozen);
            bus.WriteDoubleWord(CAN0 + 0x50, 0x802010c2); // 500 kbit/s nominal.
            bus.WriteDoubleWord(CAN0 + 0xc04, 0x00000c21); // 2 Mbit/s data.
            bus.WriteDoubleWord(FDControl, rateSwitch | (delayCompensation ? tdcEnable | (DelayOffset << 8) : 0));
            bus.WriteDoubleWord(CAN0 + 0x34, bus.ReadDoubleWord(CAN0 + 0x34) | iso);
            bus.WriteDoubleWord(ECR, initialTEC);
            bus.WriteDoubleWord(CAN0, frozen & ~halt);
            RunFor(22_000);
        }

        private static void CheckEdges(IMachine machine, IEnumerable<ulong> afterBRS, Action observeFrame)
        {
            var expected = new List<ulong> { 2_000, 8_000, 10_000, 14_000, 16_000, 22_000, 26_000, 30_000, 32_000, 34_000 };
            expected.AddRange(afterBRS);
            var bus = machine.SystemBus;
            var port = (YuntuGPIO)machine["sysbus.gpioe"];
            var high = port.IsDrivingHigh(5);
            Expect(high, "PE5 must be recessive before SOF");
            var start = machine.ClockSource.CurrentValue.Ticks;
            var edges = new List<ulong>();
            port.OutputsChanged += Observe;
            try
            {
                bus.WriteDoubleWord(Mailbox + 4, 0x123u << 18);
                bus.WriteDoubleWord(Mailbox + 8, 0xa5u << 24);
                bus.WriteDoubleWord(Mailbox, 0xcc010000);
                observeFrame();
                Expect(high && edges.Count == expected.Count, $"unexpected PE5 edges: {string.Join(", ", edges)}");
                for(var i = 0; i < edges.Count; i++)
                {
                    Expect(edges[i] == expected[i], $"PE5 edge {i} at {edges[i]} ns, expected {expected[i]} ns");
                }
            }
            finally
            {
                port.OutputsChanged -= Observe;
            }

            void Observe(uint levels)
            {
                var next = (levels & (1u << 5)) != 0;
                if(next != high) edges.Add(machine.ClockSource.CurrentValue.Ticks - start);
                high = next;
            }
        }

        private static void RunFor(ulong ns) => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(ns));

        private static void Expect(bool condition, string message)
        {
            if(!condition) throw new RecoverableException($"CAN0 FD TXD: {message}");
        }

        // ISO 123##1A5, active ESI, no dynamic stuffing, CRC-17 0x10714.
        // Times from MB0 activation include one arbitration slot. BRS spans
        // 34,000..35,750 ns, then 13 data/control and 27 stuffed CRC bits at 500 ns.
        private static readonly ulong[] DataEdges =
        {
            35_750, 37_750, 38_750, 39_250, 39_750, 40_750, 41_250, 41_750, 42_250,
            44_750, 45_750, 47_250, 47_750, 48_750, 49_750, 50_250, 50_750, 52_250,
            53_250, 53_750, 54_250, 54_750, 55_250, 55_750
        };
        private const ulong NominalBit = 2_000, CRCDelimiterStart = 55_750, AckStart = CRCDelimiterStart + 750, EndOfFrame = AckStart + 9 * NominalBit;
        private const uint DelayOffset = 2; // PE clock cycles at 16 MHz.
        private const ulong FDControl = CAN0 + 0xc00;
        private const ulong CAN0 = 0x40030000, Flags = CAN0 + 0x30, Mailbox = CAN0 + 0x80, ECR = CAN0 + 0x1c;
    }
}
