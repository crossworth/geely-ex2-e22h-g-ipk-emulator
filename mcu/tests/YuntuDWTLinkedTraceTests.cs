using System;
using System.Collections.Generic;
using System.Linq;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuDWTLinkedTraceTests
    {
        public static void CheckYuntuDWTLinkedDataTrace(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var itm = (YuntuITM)machine["sysbus.itm"];
            var packets = new List<string>();

            const uint vectorTable = 0x20000000, thumbCode = 0x20000100, watched = 0x20001400;
            const uint comparator2 = 0xe0001040, function2 = comparator2 + 8;
            const uint comparator3 = 0xe0001050, function3 = comparator3 + 8;
            const uint demcr = 0xe000edfc, traceEnable = 1u << 24, matched = 1u << 24;
            const uint itmControl = 0xe0000e80, itmEnable = 1, txEnable = 1 << 3;
            const uint word = 2u << 10, traceMatchOrValue = 2u << 4, debugEvent = 1u << 4;
            const uint writeAddress = 5, linkedValue = 11, writeAddressWithValue = 13;
            const uint linkedData = 0xaabbccdd, differentData = 0x11223344;

            bus.WriteDoubleWord(vectorTable, 0x20003000);
            bus.WriteDoubleWord(vectorTable + 4, thumbCode | 1);
            cpu.VectorTableOffset = vectorTable;
            bus.WriteDoubleWord(demcr, traceEnable);
            bus.WriteDoubleWord(itmControl, itmEnable | txEnable);
            bus.WriteDoubleWord(comparator2, watched);
            bus.WriteDoubleWord(function2, word | traceMatchOrValue | writeAddressWithValue);
            bus.WriteDoubleWord(comparator3, linkedData);
            bus.WriteDoubleWord(function3, word | traceMatchOrValue | linkedValue);

            itm.TracePacket += CapturePacket;
            try
            {
                // Armv8-M RNTSD and RBSRR put the linked Match before the address comparator's Data Value.
                Store(watched, linkedData, "matching address and value", "7501", "AFDDCCBBAA");
                Equal(matched, ReadMatch(function2), "the lower comparator records the address match");
                Equal(matched, ReadMatch(function3), "the upper comparator records the linked value match");

                Store(watched, differentData, "matching address with different value", "AF44332211");
                Equal(matched, ReadMatch(function2), "the lower comparator still records the address match");
                Equal(0, ReadMatch(function3), "the upper comparator remains clear without the value match");

                Store(watched + 4, linkedData, "matching value at a different address");
                Equal(0, ReadMatch(function2), "the lower comparator excludes the next word");
                Equal(0, ReadMatch(function3), "a matching value alone cannot trigger the linked comparator");

                bus.WriteDoubleWord(function2, word | writeAddress);
                Store(watched, linkedData, "a trigger-only lower comparator supports a linked Match", "7501");
                Equal(matched, ReadMatch(function2), "the trigger-only address comparison matches");
                Equal(matched, ReadMatch(function3), "the linked match needs no halt or monitor enable of its own");

                bus.WriteDoubleWord(function2, word | debugEvent | writeAddress);
                Store(watched, linkedData, "the lower debug action requires halting debug or DebugMonitor");
                Equal(0, ReadMatch(function2), "an unavailable debug action suppresses the lower match");
                Equal(0, ReadMatch(function3), "the linked comparator requires a valid lower match");
            }
            finally
            {
                itm.TracePacket -= CapturePacket;
            }

            Console.WriteLine("ME05 DWT linked data trace checks passed");
            Environment.ExitCode = 0;

            uint ReadMatch(uint function) => bus.ReadDoubleWord(function) & matched;

            void CapturePacket(byte[] packet) => packets.Add(Convert.ToHexString(packet));

            void Store(uint address, uint value, string description, params string[] expectedPackets)
            {
                packets.Clear();
                bus.WriteDoubleWord(address, 0);
                cpu.AssembleBlock(thumbCode, $"ldr r0, =0x{address:x}\nldr r1, =0x{value:x}\nstr r1, [r0]\nb .");
                cpu.PC = thumbCode | 1;
                EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(20u));
                Equal(value, bus.ReadDoubleWord(address), description);
                CheckPackets(packets, description, expectedPackets);
            }
        }

        public static void CheckYuntuDWTInstructionRangeTrace(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var itm = (YuntuITM)machine["sysbus.itm"];
            var packets = new List<string>();

            const uint vectorTable = 0x20000000, thumbCode = 0x20000100, exit = 0x20000300;
            const uint first = 0x20000204, middle = first + 4, last = first + 8;
            const uint comparator0 = 0xe0001020, function0 = comparator0 + 8;
            const uint comparator1 = 0xe0001030, function1 = comparator1 + 8;
            const uint demcr = 0xe000edfc, traceEnable = 1u << 24, matched = 1u << 24;
            const uint itmControl = 0xe0000e80, itmEnable = 1, txEnable = 1 << 3;
            const uint halfword = 1u << 10, traceMatch = 2u << 4, tracePC = 3u << 4;
            const uint instructionAddress = 2, instructionLimit = 3;

            bus.WriteDoubleWord(vectorTable, 0x20003000);
            bus.WriteDoubleWord(vectorTable + 4, thumbCode | 1);
            cpu.VectorTableOffset = vectorTable;
            cpu.AssembleBlock(first - 2, ".rept 7\nbx r0\n.endr");
            cpu.AssembleBlock(exit, "b .");

            bus.WriteDoubleWord(demcr, traceEnable);
            bus.WriteDoubleWord(itmControl, itmEnable | txEnable);
            bus.WriteDoubleWord(comparator0, first);
            bus.WriteDoubleWord(function0, halfword | instructionAddress);
            bus.WriteDoubleWord(comparator1, last);
            bus.WriteDoubleWord(function1, halfword | tracePC | instructionLimit);

            itm.TracePacket += CapturePacket;
            try
            {
                // Both comparators define the range, and the upper comparator requests the long PC packet.
                Replay(first, "the first halfword is inside the range", "5704020020");
                Equal(matched, bus.ReadDoubleWord(function0) & matched, "the lower comparator records the range match");
                Replay(middle, "the PC packet identifies the middle halfword", "5708020020");
                Equal(matched, bus.ReadDoubleWord(function0) & matched, "a branch into the middle records the match");
                Replay(last, "the last halfword is inside the range", "570C020020");
                Equal(matched, bus.ReadDoubleWord(function0) & matched, "the upper limit is inclusive");
                Replay(first - 2, "the halfword just below the range emits no packet");
                Replay(last + 2, "the halfword just above the range emits no packet");
                Equal(0, bus.ReadDoubleWord(function0) & matched, "both outside branches leave the comparator clear");

                bus.WriteDoubleWord(function1, 0);
                bus.WriteDoubleWord(comparator0, middle);
                bus.WriteDoubleWord(function0, halfword | traceMatch | instructionAddress);
                Replay(middle, "the single address emits a Match packet", "4501");
                Replay(first, "the former first address no longer matches");
            }
            finally
            {
                itm.TracePacket -= CapturePacket;
            }

            Console.WriteLine("ME05 DWT instruction range trace checks passed");
            Environment.ExitCode = 0;

            void CapturePacket(byte[] packet) => packets.Add(Convert.ToHexString(packet));

            void Replay(uint target, string description, params string[] expectedPackets)
            {
                packets.Clear();
                cpu.AssembleBlock(thumbCode, $"ldr r0, =0x{exit | 1:x}\nldr r1, =0x{target | 1:x}\nbx r1");
                cpu.PC = thumbCode | 1;
                EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(20u));
                Equal(exit, (uint)cpu.PC.RawValue, "the target returns to the loop outside the watched range");
                CheckPackets(packets, description, expectedPackets);
            }
        }

        private static void CheckPackets(List<string> packets, string description, params string[] expected)
        {
            if(!expected.SequenceEqual(packets))
            {
                throw new RecoverableException($"{description}: expected [{string.Join(", ", expected)}], got [{string.Join(", ", packets)}]");
            }
        }

        private static void Equal(uint expected, uint actual, string description)
        {
            if(expected != actual)
            {
                throw new RecoverableException($"{description}: expected 0x{expected:x}, got 0x{actual:x}");
            }
        }
    }
}
