using System;
using System.Collections.Generic;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.CAN;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuFlexCANTimerReadTests
    {
        public static void CheckYuntuFlexCANGuestFlagReads(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint entry = 0x20001000, rxMux = 0x40016010, rxEmpty = 4u << 24;
            const uint mask1 = 0x28, mask2 = 0x24, flags1 = 0x30, flags2 = 0x2c;
            const uint mb0 = CanBase + 0x80, mb34 = mb0 + 34 * 16, flag0 = 1, flag34 = 1u << 2;
            var bus = machine.SystemBus;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            var can = (YuntuFlexCAN)machine["sysbus.can0"];
            var emulation = EmulationManager.Instance.CurrentEmulation;
            cpu.IsHalted = true;
            ConfigureClock(machine);
            bus.WriteDoubleWord(rxMux, 5u << 8); // CAN0_RX on PE4.
            var frozen = (bus.ReadDoubleWord(CanBase) & ~0x7fu) | 63;
            bus.WriteDoubleWord(CanBase, frozen);
            bus.WriteDoubleWord(CanBase + 0x10, 0x1ffc0000); // Match all standard identifier bits.
            bus.WriteDoubleWord(mb0 + 4, 0x721u << 18);
            bus.WriteDoubleWord(mb0, rxEmpty);
            bus.WriteDoubleWord(mb34 + 4, 0x456u << 18);
            bus.WriteDoubleWord(mb34, rxEmpty);
            bus.WriteDoubleWord(CanBase, frozen & ~Halt);
            emulation.RunFor(TimeInterval.FromMicroseconds(22)); // Eleven recessive bits.
            can.QueueReplayFrame("721#0322F19500000000");
            can.QueueReplayFrame("456#A5");
            emulation.RunFor(TimeInterval.FromMicroseconds(600));
            if(bus.ReadDoubleWord(CanBase + flags1) != flag0 || bus.ReadDoubleWord(CanBase + flags2) != flag34 ||
                can.Mailbox0To15.IsSet || can.Mailbox32To47.IsSet)
            {
                throw new RecoverableException("CAN0 must receive MB0 and MB34 with both interrupts masked");
            }

            // At 10 MIPS, unmask each pending mailbox and acknowledge it independently.
            cpu.AssembleBlock(entry, $@"
cpsid i
movw r0, #{CanBase & 0xffff}
movt r0, #{CanBase >> 16}
movs r1, #{flag0}
movs r2, #{flag34}
.rept 19
nop
.endr
str.n r1, [r0, #{mask1}]
nop
ldr.n r3, [r0, #{flags1}]
nop
str.n r2, [r0, #{mask2}]
nop
ldr.n r4, [r0, #{flags2}]
nop
str.n r1, [r0, #{flags1}]
nop
ldr.n r5, [r0, #{flags1}]
nop
ldr.n r6, [r0, #{flags2}]
nop
str.n r2, [r0, #{flags2}]
nop
ldr.n r7, [r0, #{flags2}]
wfi
b .");
            cpu.PerformanceInMips = 10;
            cpu.SP = 0x20003000;
            cpu.PC = entry | 1;
            var reads = new List<(ulong Time, long Register, uint Value)>();
            var edges = new List<(ulong Time, int Mailbox, bool High)>();
            var start = machine.ClockSource.CurrentValue.Ticks;
            void RecordLowIRQ(bool high) => edges.Add((machine.ClockSource.CurrentValue.Ticks - start, 0, high));
            void RecordHighIRQ(bool high) => edges.Add((machine.ClockSource.CurrentValue.Ticks - start, 34, high));
            uint RecordRead(uint value, long offset)
            {
                if(offset == flags1 || offset == flags2) reads.Add((machine.ClockSource.CurrentValue.Ticks - start, offset, value));
                return value;
            }

            bus.SetHookAfterPeripheralRead<uint>(can, RecordRead);
            can.Mailbox0To15.AddStateChangedHook(RecordLowIRQ);
            can.Mailbox32To47.AddStateChangedHook(RecordHighIRQ);
            try
            {
                cpu.IsHalted = false;
                emulation.RunFor(TimeInterval.FromMicroseconds(10));
            }
            finally
            {
                cpu.IsHalted = true;
                can.Mailbox0To15.RemoveStateChangedHook(RecordLowIRQ);
                can.Mailbox32To47.RemoveStateChangedHook(RecordHighIRQ);
                bus.SetHookAfterPeripheralRead<uint>(can, null);
            }

            if(edges.Count != 4 || edges[0] != (2_400UL, 0, true) || edges[1] != (2_800UL, 34, true) ||
                edges[2] != (3_200UL, 0, false) || edges[3] != (3_800UL, 34, false))
            {
                throw new RecoverableException($"CAN0 mailbox IRQs must follow IMASK and W1C stores at 2400, 2800, 3200 and 3800 ns, got {string.Join(", ", edges)}");
            }
            if(reads.Count != 5 || reads[0] != (2_600UL, flags1, flag0) || reads[1] != (3_000UL, flags2, flag34) ||
                reads[2] != (3_400UL, flags1, 0u) || reads[3] != (3_600UL, flags2, flag34) || reads[4] != (4_000UL, flags2, 0u))
            {
                throw new RecoverableException($"CAN0 guest IFLAG loads must sample MB0 and MB34 at 2600, 3000, 3400, 3600 and 4000 ns, got {string.Join(", ", reads)}");
            }
            Console.WriteLine("CAN0 guest IFLAG1 and IFLAG2 reads follow the mailbox IRQ transitions");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuFlexCANGuestTimerRead(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint vectors = 0x20000000, entry = 0x20000100, observations = 0x20000500;
            const uint timer = CanBase + 8, notReady = 1u << 27;
            const int instructionsBetweenReads = 40;
            var bus = machine.SystemBus;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];

            cpu.IsHalted = true;
            ConfigureClock(machine);
            bus.WriteDoubleWord(timer, 0xfffe);
            bus.WriteDoubleWord(CanBase, bus.ReadDoubleWord(CanBase) & ~Halt);
            if((bus.ReadDoubleWord(CanBase) & notReady) != 0)
            {
                throw new RecoverableException("CAN0 must be ready for the nominal TIMER read test");
            }

            cpu.AssembleBlock(entry, $@"
cpsid i
movw r0, #{timer & 0xffff}
movt r0, #{timer >> 16}
movw r1, #{observations & 0xffff}
movt r1, #{observations >> 16}
nop
ldr.n r2, [r0]
.rept {instructionsBetweenReads - 1}
nop
.endr
ldr.n r3, [r0]
str r2, [r1]
str r3, [r1, #4]
wfi
b .");
            bus.WriteDoubleWord(vectors, 0x20003000);
            bus.WriteDoubleWord(vectors + 4, entry | 1);
            bus.WriteDoubleWord(observations, uint.MaxValue);
            bus.WriteDoubleWord(observations + 4, uint.MaxValue);
            cpu.VectorTableOffset = vectors;
            cpu.PerformanceInMips = 10;
            cpu.IsHalted = false;
            try
            {
                EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(20));
            }
            finally
            {
                cpu.IsHalted = true;
            }

            var first = bus.ReadDoubleWord(observations);
            var second = bus.ReadDoubleWord(observations + 4);
            // The first load and the intervening instructions take 4 us, or two nominal CAN bits.
            if(first > ushort.MaxValue || second > ushort.MaxValue || unchecked((ushort)(second - first)) != 2)
            {
                throw new RecoverableException($"CAN0 TIMER advances two nominal bits between guest loads: first 0x{first:x}, second 0x{second:x}");
            }
            Console.WriteLine("CAN0 guest TIMER reads follow the nominal bit clock");
            Environment.ExitCode = 0;
        }

        private static void ConfigureClock(IMachine machine)
        {
            const uint ipcClock = 0x4007d0c0, fxosc = 0x4007c018;
            const uint nominalTiming = 0x01320004; // 16 MHz / (2 * 16 time quanta) = 500 kbit/s.
            var bus = machine.SystemBus;
            bus.WriteDoubleWord(fxosc, 0x1811);
            EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(500));
            bus.WriteDoubleWord(ipcClock, 1);
            bus.WriteDoubleWord(CanBase + 4, nominalTiming);
        }

        private const uint CanBase = 0x40030000, Halt = 1u << 28;
    }
}
