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
    public static class YuntuITMTimestampTests
    {
        public static void CheckYuntuITMTimestamps(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var itm = (YuntuITM)machine["sysbus.itm"];
            var packets = new List<string>();

            const uint scu = 0x4007C000, demcr = 0xE000EDFC, traceEnable = 1u << 24;
            const uint stimulus = 0xE0000000, ter = 0xE0000E00, tcr = 0xE0000E80;
            const uint itmEnable = 1, timestampEnable = 2, hardwareEnable = 8, asyncEnable = 16, prescale = 3 << 8;
            const uint localTimestamping = itmEnable | timestampEnable | hardwareEnable | prescale;
            const uint dwtControl = 0xE0001000, cycleCount = dwtControl + 4, cycleEnable = 1, cycleEventEnable = 1u << 22;
            const ulong refreshNanoseconds = 2_000_000_000;

            cpu.IsHalted = true;
            bus.WriteDoubleWord(scu, 3); // SIRC at 12 MHz.
            bus.WriteDoubleWord(scu + 4, 0x000B0300); // Divide the core clock by 12.
            bus.WriteDoubleWord(ter, 1);
            bus.WriteDoubleWord(tcr, localTimestamping);
            RunFor(10_000);
            bus.WriteDoubleWord(demcr, traceEnable);

            itm.TracePacket += Capture;
            try
            {
                bus.WriteByte(stimulus, 0x42);
                CheckPackets("0142");
                RunFor(3_000);
                bus.WriteByte(stimulus, 0x10);
                bus.WriteByte(stimulus, 0x11);
                CheckPackets("0110", "30", "0111");
                RunFor(7_000);
                bus.WriteWord(stimulus, 0x1234);
                CheckPackets("023412", "C007");
                RunFor(130_000);
                bus.WriteDoubleWord(stimulus, 0x12345678);
                CheckPackets("0378563412", "C08201");

                bus.WriteDoubleWord(cycleCount, 0);
                bus.WriteDoubleWord(dwtControl, cycleEnable | cycleEventEnable);
                RunFor(64_000);
                CheckPackets("0520", "C040");
                bus.WriteDoubleWord(dwtControl, 0);

                RunFor(1_500);
                bus.WriteDoubleWord(scu + 4, 0x00050300); // Switch to 2 MHz.
                RunFor(250);
                bus.WriteByte(stimulus, 0x20);
                CheckPackets("0120", "20");
                bus.WriteDoubleWord(scu + 4, 0x000B0300);

                bus.WriteDoubleWord(demcr, 0);
                RunFor(refreshNanoseconds);
                bus.WriteByte(stimulus, 0x21);
                CheckPackets();
                bus.WriteDoubleWord(demcr, traceEnable);
                RunFor(refreshNanoseconds - 1);
                CheckPackets();
                RunFor(1);
                CheckPackets("C080897A");
                RunFor(2_000);
                bus.WriteByte(stimulus, 0x22);
                CheckPackets("0122", "20");

                itm.TracePacket -= Capture;
                RunFor(refreshNanoseconds + 5_000);
                itm.TracePacket += Capture;
                CheckPackets();
                bus.WriteByte(stimulus, 0x23);
                CheckPackets("0123", "50");

                bus.WriteDoubleWord(cycleCount, 0);
                bus.WriteDoubleWord(dwtControl, cycleEnable | cycleEventEnable);
                itm.TracePacket -= Capture;
                RunFor(70_000);
                itm.TracePacket += Capture;
                bus.WriteByte(stimulus, 0x27);
                CheckPackets("0127", "60");
                bus.WriteDoubleWord(dwtControl, 0);

                bus.WriteDoubleWord(tcr, localTimestamping | asyncEnable);
                RunFor(10_000);
                bus.WriteByte(stimulus, 0x24);
                CheckPackets("0124");
                bus.WriteDoubleWord(tcr, itmEnable);
                RunFor(10_000);
                bus.WriteByte(stimulus, 0x25);
                CheckPackets("0125");

                CheckGuestStimulus();
            }
            finally
            {
                itm.TracePacket -= Capture;
            }

            Console.WriteLine("ME05 ITM local timestamp checks passed");
            Environment.ExitCode = 0;

            void Capture(byte[] bytes) => packets.Add(Convert.ToHexString(bytes));

            void RunFor(ulong nanoseconds)
                => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(nanoseconds));

            void CheckGuestStimulus()
            {
                const uint vectors = 0x20000000, code = 0x20000100;
                const uint stack = 0x20003000;
                bus.WriteDoubleWord(vectors, stack);
                bus.WriteDoubleWord(vectors + 4, code | 1);
                cpu.VectorTableOffset = vectors;
                cpu.PerformanceInMips = 1;
                cpu.AssembleBlock(code, $@"
                    ldr r0, =0x{stimulus:x}
                    ldr r1, =0x{tcr:x}
                    ldr r2, =0x{localTimestamping:x}
                    movs r3, #0x26
                    str r2, [r1]
                    strb r3, [r0]
                    nop
                    nop
                    nop
                    strb r3, [r0]
                    b.n .");
                cpu.SP = stack;
                cpu.PC = code | 1;
                cpu.IsHalted = false;
                RunFor(1_000_000);
                CheckPackets("0126", "10", "0126", "40");
            }

            void CheckPackets(params string[] expected)
            {
                if(!packets.SequenceEqual(expected))
                {
                    throw new RecoverableException($"Expected packets [{string.Join(", ", expected)}], got [{string.Join(", ", packets)}]");
                }
                packets.Clear();
            }
        }
    }
}
