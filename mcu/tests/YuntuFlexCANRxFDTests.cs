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
    public static class YuntuFlexCANRxFDTests
    {
        public static void CheckYuntuCANRxFD(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const ulong can0 = 0x40030000, can1 = 0x40034000, flags = 0x30;
            const ulong rx = can0 + 0x80, tx = can1 + 0x80 + 40; // MB0 and MB1 with 32-byte payloads.
            const uint ide = 1u << 21, srr = 1u << 22, fdBRS = 3u << 30, fdESI = 5u << 29;
            const ulong nominalBit = 2_000;
            var bus = machine.SystemBus;
            var receiver = (YuntuFlexCAN)machine["sysbus.can0"];
            var sender = (YuntuFlexCAN)machine["sysbus.can1"];
            var portC = (YuntuGPIO)machine["sysbus.gpioc"];
            var portE = (YuntuGPIO)machine["sysbus.gpioe"];
            ((CortexM)machine["sysbus.cpu"]).IsHalted = true;
            bus.WriteDoubleWord(0x4007d0c0, 1); // IPC48
            bus.WriteDoubleWord(0x4007d0d0, 1); // IPC52
            bus.WriteDoubleWord(0x4007c018, 0x1811); // FXOSC
            RunFor(500_000);
            portE.OnGPIO(4, true);
            portC.OnGPIO(6, true);
            bus.WriteDoubleWord(0x40016010, 5u << 8); // PE4 CAN0 RX
            bus.WriteDoubleWord(0x40016014, 5u << 8); // PE5 CAN0 TX
            bus.WriteDoubleWord(0x40014018, 3u << 8); // PC6 CAN1 RX
            bus.WriteDoubleWord(0x4001401c, 3u << 8); // PC7 CAN1 TX
            Configure(can0);
            Configure(can1);
            RunFor(11 * nominalBit);

            // From MB1 activation: one arbitration slot, nominal bits through BRS,
            // then fast bits through the CRC delimiter. The mixed tails cancel.
            // 123##1A5: 17 nominal + 41 fast, no dynamic stuffing, CRC-17 0x10714.
            Check(0x123, false, fdBRS, 1, 56_500, 0x10714, 0xa5000000);
            // 048E3456, 20 bytes: 37 nominal + 214 fast, 17 dynamic stuff bits, CRC-21.
            Check(0x048e3456, true, fdBRS, 11, 183_000, 0xb9e0e,
                0x00010203, 0x04050607, 0x08090a0b, 0x0c0d0e0f, 0x101112ff);
            // Non-ISO FD, recessive ESI, zero bytes and no BRS. There is no stuff-count field.
            foreach(var address in new[] { can0, can1 })
            {
                var normal = bus.ReadDoubleWord(address);
                bus.WriteDoubleWord(address, normal | (1u << 28));
                bus.WriteDoubleWord(address + 0x34, bus.ReadDoubleWord(address + 0x34) & ~(1u << 12));
                bus.WriteDoubleWord(address, normal);
            }
            RunFor(11 * nominalBit);
            Check(0x123, false, fdESI, 0, 92_000, 0x639f);
            Console.WriteLine("CAN1 PC7 delivers ISO FD CRC-17 and CRC-21 frames to CAN0 PE4 with PE5 ACK and MB0 IRQ");
            Environment.ExitCode = 0;

            void Configure(ulong address)
            {
                const uint halt = 1u << 28, noSelfReception = 1u << 17, fdEnable = 1u << 11, iso = 1u << 12;
                var frozen = (bus.ReadDoubleWord(address) & ~0x7fu) | 1 | fdEnable | noSelfReception;
                bus.WriteDoubleWord(address, frozen);
                bus.WriteDoubleWord(address + 0x50, 0x802010c2); // 500 kbit/s nominal.
                bus.WriteDoubleWord(address + 0xc04, 0x00000c21); // 2 Mbit/s data.
                bus.WriteDoubleWord(address + 0xc00, (1u << 31) | (2u << 16));
                bus.WriteDoubleWord(address + 0x34, bus.ReadDoubleWord(address + 0x34) | iso);
                bus.WriteDoubleWord(address + 0x10, 0x1fffffff);
                bus.WriteDoubleWord(address + 0x28, 1);
                bus.WriteDoubleWord(address, frozen & ~halt);
            }

            void Check(uint id, bool extended, uint mode, uint dlc, ulong ack, uint crc, params uint[] words)
            {
                var identifier = extended ? id : id << 18;
                var format = mode | (extended ? ide : 0) | (dlc << 16);
                bus.WriteDoubleWord(rx + 4, identifier);
                bus.WriteDoubleWord(rx, (4u << 24) | (extended ? ide : 0));
                bus.WriteDoubleWord(tx + 4, identifier);
                for(var i = 0; i < words.Length; i++) bus.WriteDoubleWord(tx + 8 + 4u * (uint)i, words[i]);
                var txHigh = portC.IsDrivingHigh(7);
                var ackHigh = portE.IsDrivingHigh(5);
                Expect(txHigh && ackHigh && !receiver.Mailbox0To15.IsSet, "both controllers must be idle");
                var edges = new List<ulong>();
                var interrupts = 0;
                var start = machine.ClockSource.CurrentValue.Ticks;
                sender.SetHostAck(false);
                portC.OutputsChanged += DriveReceiver;
                portE.OutputsChanged += ObserveAck;
                receiver.Mailbox0To15.AddStateChangedHook(ObserveIRQ);
                try
                {
                    bus.WriteDoubleWord(tx, (12u << 24) | format);
                    var eof = ack + 9 * nominalBit;
                    RunFor(eof - 1);
                    Expect(edges.Count == 2 && edges[0] == ack && edges[1] == ack + nominalBit && ackHigh,
                        $"PE5 must ACK at {ack} ns for one nominal bit, observed {string.Join(", ", edges)}");
                    Expect(bus.ReadDoubleWord(can1 + flags) == 0, "MB1 completed before EOF");
                    RunFor(1);
                    Expect(bus.ReadDoubleWord(can1 + flags) == 2 && bus.ReadDoubleWord(can1 + 0xc08) == ((1u << 24) | crc),
                        "MB1 must publish the expected FDCRC at EOF");
                    RunFor(nominalBit + 20);
                    Expect(bus.ReadDoubleWord(can0 + flags) == 0 && interrupts == 0, "MB0 completed before the host copy");
                    RunFor(1);
                    Expect(bus.ReadDoubleWord(can0 + flags) == 1 && interrupts == 1 && receiver.Mailbox0To15.IsSet,
                        "MB0 must signal once at EOF plus one nominal bit and one host cycle");
                    var cs = bus.ReadDoubleWord(rx);
                    Expect((cs & 0xffff0000) == ((2u << 24) | format | (extended ? srr : 0))
                        && bus.ReadDoubleWord(rx + 4) == identifier, $"unexpected received CS=0x{cs:x8} or identifier");
                    for(var i = 0; i < words.Length; i++)
                    {
                        Expect(bus.ReadDoubleWord(rx + 8 + 4u * (uint)i) == words[i], $"wrong payload word {i}");
                    }
                    bus.ReadDoubleWord(can0 + 8); // TIMER unlocks MB0.
                    bus.WriteDoubleWord(can0 + flags, 1);
                    bus.WriteDoubleWord(can1 + flags, 2);
                    RunFor(2 * nominalBit);
                    Expect(edges.Count == 2 && interrupts == 1 && !receiver.Mailbox0To15.IsSet, "duplicate ACK or IRQ");
                }
                finally
                {
                    receiver.Mailbox0To15.RemoveStateChangedHook(ObserveIRQ);
                    portE.OutputsChanged -= ObserveAck;
                    portC.OutputsChanged -= DriveReceiver;
                    sender.SetHostAck(true);
                }

                void DriveReceiver(uint levels)
                {
                    var high = (levels & (1u << 7)) != 0;
                    if(high == txHigh) return;
                    txHigh = high;
                    portE.OnGPIO(4, high);
                }

                void ObserveAck(uint levels)
                {
                    var high = (levels & (1u << 5)) != 0;
                    if(high == ackHigh) return;
                    ackHigh = high;
                    edges.Add(machine.ClockSource.CurrentValue.Ticks - start);
                    portC.OnGPIO(6, high);
                }

                void ObserveIRQ(bool active)
                {
                    if(active) interrupts++;
                }

                void Expect(bool condition, string message)
                {
                    if(!condition) throw new RecoverableException($"CAN1 to CAN0 FD 0x{id:x}: {message}");
                }
            }

            static void RunFor(ulong ns) => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(ns));
        }
    }
}
