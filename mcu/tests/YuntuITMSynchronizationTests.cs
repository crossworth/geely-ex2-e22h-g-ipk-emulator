using System;
using System.Collections.Generic;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuITMSynchronizationTests
    {
        public static void CheckYuntuITMSynchronization(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var itm = (YuntuITM)machine["sysbus.itm"];
            var scu = (YuntuSystemClock)machine["sysbus.scu"];
            var packets = new List<string>();

            const uint systemClock = 0x4007c000;
            const uint demcr = 0xe000edfc, traceEnable = 1u << 24;
            const uint dwtControl = 0xe0001000, cycleCount = dwtControl + 4;
            const uint cycleEnable = 1, syncTapBit24 = 1u << 10;
            const uint itmControl = 0xe0000e80, itmEnable = 1, syncEnable = 1 << 2;

            cpu.IsHalted = true;
            bus.WriteDoubleWord(systemClock, 3); // 12 MHz SIRC.
            bus.WriteDoubleWord(systemClock + 4, 0x000b0300); // 1 MHz core.
            Equal(1_000_000, (uint)scu.CoreClockFrequency, "each core cycle takes one microsecond");

            itm.TracePacket += CapturePacket;
            try
            {
                bus.WriteDoubleWord(itmControl, itmEnable | syncEnable);
                RunFor(1);
                Equal(0, (uint)packets.Count, "preconfiguring the ITM with TRCENA clear emits no packet");
                bus.WriteDoubleWord(demcr, traceEnable);
                RunFor(1);
                CheckSyncPacket("enabling TRCENA starts the preconfigured ITM synchronization stream");

                packets.Clear();
                bus.WriteDoubleWord(itmControl, 0);
                bus.WriteDoubleWord(itmControl, itmEnable | syncEnable);
                RunFor(1);
                CheckSyncPacket("enabling the ITM with SYNCENA emits a startup packet with TXENA clear");

                CheckTapEdge(0x00fffffd, 3, "the rising edge of CYCCNT bit 24");
                CheckTapEdge(0x01fffffe, 2, "the falling edge of CYCCNT bit 24");

                packets.Clear();
                bus.WriteDoubleWord(dwtControl, 0);
                bus.WriteDoubleWord(cycleCount, 0x02fffffe);
                bus.WriteDoubleWord(dwtControl, cycleEnable);
                RunFor(2);
                Equal(0, (uint)packets.Count, "SYNCTAP zero suppresses requests while the counter runs");
                Equal(0x03000000, bus.ReadDoubleWord(cycleCount), "the counter crosses the disabled tap boundary");

                bus.WriteDoubleWord(itmControl, itmEnable);
                bus.WriteDoubleWord(dwtControl, syncTapBit24);
                bus.WriteDoubleWord(cycleCount, 0x03fffffe);
                bus.WriteDoubleWord(dwtControl, syncTapBit24 | cycleEnable);
                RunFor(2);
                Equal(0, (uint)packets.Count, "SYNCENA clear suppresses output when the selected tap changes");
                Equal(0x04000000, bus.ReadDoubleWord(cycleCount), "the counter crosses the tap with SYNCENA clear");

                CheckDebugExit();
            }
            finally
            {
                itm.TracePacket -= CapturePacket;
            }

            Console.WriteLine("ME05 ITM synchronization checks passed");
            Environment.ExitCode = 0;

            void CapturePacket(byte[] packet) => packets.Add(Convert.ToHexString(packet));

            void CheckTapEdge(uint seed, uint cycles, string description)
            {
                packets.Clear();
                bus.WriteDoubleWord(dwtControl, syncTapBit24);
                bus.WriteDoubleWord(cycleCount, seed);
                bus.WriteDoubleWord(dwtControl, syncTapBit24 | cycleEnable);
                RunFor(cycles - 1);
                Equal(0, (uint)packets.Count, $"{description} emits no packet one cycle early");
                RunFor(1);
                CheckSyncPacket($"{description} emits a packet before reading CYCCNT");
                Equal(seed + cycles, bus.ReadDoubleWord(cycleCount), $"{description} occurs at the expected count");
            }

            void CheckDebugExit()
            {
                const uint vectorTable = 0x20000000, loop = 0x20000100;
                const uint dhcsr = 0xe000edf0, debugKey = 0xa05f0000;
                const uint debugEnable = 1, haltRequest = 1u << 1, halted = 1u << 17;

                bus.WriteDoubleWord(dwtControl, 0);
                bus.WriteDoubleWord(itmControl, itmEnable | syncEnable);
                RunFor(1);
                packets.Clear();

                bus.WriteDoubleWord(vectorTable, 0x20003000);
                bus.WriteDoubleWord(vectorTable + 4, loop | 1);
                cpu.VectorTableOffset = vectorTable;
                cpu.AssembleBlock(loop, "b.n .");
                cpu.IsHalted = false;
                RunFor(20);
                Equal(loop, (uint)cpu.PC.RawValue, "the guest runs outside Debug state before the halt request");
                Equal(0, (uint)packets.Count, "releasing a host pause emits no synchronization packet");

                bus.WriteDoubleWord(dhcsr, debugKey | debugEnable | haltRequest);
                RunFor(1);
                Equal(halted, bus.ReadDoubleWord(dhcsr) & halted, "the keyed halt enters architectural Debug state");
                Equal(0, (uint)packets.Count, "entering Debug state emits no synchronization packet");

                bus.WriteDoubleWord(dhcsr, debugKey | debugEnable);
                RunFor(1);
                Equal(0, bus.ReadDoubleWord(dhcsr) & halted, "the keyed resume leaves architectural Debug state");
                CheckSyncPacket("leaving Debug state emits one synchronization packet with SYNCTAP disabled");
            }

            void CheckSyncPacket(string description)
            {
                // Armv8-M Architecture Reference Manual, F1.2.16 Synchronization packet.
                if(packets.Count != 1 || packets[0] != "000000000080")
                {
                    throw new RecoverableException($"{description}: expected [000000000080], got [{string.Join(", ", packets)}]");
                }
            }
        }

        private static void RunFor(ulong microseconds)
            => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(microseconds));

        private static void Equal(uint expected, uint actual, string description)
        {
            if(expected != actual)
            {
                throw new RecoverableException($"{description}: expected 0x{expected:x}, got 0x{actual:x}");
            }
        }
    }
}
