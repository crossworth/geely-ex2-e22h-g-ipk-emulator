using System;
using System.Collections.Generic;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.IRQControllers;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuDWTPostCounterTests
    {
        public static void CheckYuntuDWTPostCounter(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var nvic = (NVIC)machine["sysbus.nvic"];
            var itm = (YuntuITM)machine["sysbus.itm"];
            var packets = new List<byte[]>();

            bus.WriteDoubleWord(SystemClock, 3); // 12 MHz SIRC.
            bus.WriteDoubleWord(SystemClock + 4, 0x000b0300); // 1 MHz core.
            bus.WriteDoubleWord(VectorTable, 0x20003000);
            bus.WriteDoubleWord(VectorTable + 4, ThumbCode | 1);
            cpu.VectorTableOffset = VectorTable;
            cpu.PerformanceInMips = 1;
            cpu.AssembleBlock(ThumbCode, "wfi\nb .");
            machine.ScheduleAction(TimeInterval.FromMicroseconds(20u), _ => { });
            RunFor(50);
            Equal(1, nvic.InSleep.IsSet ? 1u : 0u, "the guest reached regular WFI sleep");

            itm.TracePacket += packets.Add;
            try
            {
                bus.WriteDoubleWord(Demcr, TraceEnable);
                bus.WriteDoubleWord(ItmControl, ItmEnable | TxEnable);

                ConfigurePostCounter(1, 2, enableWithPostInit: 9);
                Equal(9u << 5, bus.ReadDoubleWord(DwtControl) & PostInitMask, "POSTINIT stores the value written with CYCEVTENA");
                bus.WriteDoubleWord(DwtControl, CycleCounterEnable | CycleEventEnable | (2u << 1));
                Equal(9u << 5, bus.ReadDoubleWord(DwtControl) & PostInitMask, "POSTINIT ignores writes while CYCEVTENA was set");
                RunFor(63);
                Equal(0, (uint)packets.Count, "no packet before the first CYCCNT[6] edge");
                RunFor(1);
                Equal(0, (uint)packets.Count, "the first rising edge decrements the previous POSTINIT of one");
                RunFor(63);
                Equal(0, (uint)packets.Count, "no packet one cycle before the falling edge");
                RunFor(1);
                ExpectPacketCount(1, "the falling edge at 128 underflows POSTCNT");
                Equal(128, bus.ReadDoubleWord(CycleCount), "CYCCNT reaches the falling edge");
                RunFor(191);
                Equal(1, (uint)packets.Count, "POSTPRESET of two delays the next event until the third edge");
                RunFor(1);
                ExpectPacketCount(2, "the third edge after reload emits at CYCCNT = 320");
                Equal(320, bus.ReadDoubleWord(CycleCount), "CYCCNT reaches the post-reload deadline");

                CheckPacketGate(TxEnable, "ITMENA");
                CheckPacketGate(ItmEnable, "TXENA");

                packets.Clear();
                ConfigurePostCounter(0, 0);
                RunFor(63);
                bus.WriteDoubleWord(Demcr, 0);
                RunFor(3);
                Equal(0, (uint)packets.Count, "TRCENA clear suppresses cycle packets");
                Equal(63, bus.ReadDoubleWord(CycleCount), "TRCENA clear pauses CYCCNT");
                bus.WriteDoubleWord(Demcr, TraceEnable);
                bus.WriteDoubleWord(DwtControl, CycleEventEnable);
                RunFor(3);
                Equal(0, (uint)packets.Count, "CYCCNTENA clear stops POSTCNT");
                Equal(63, bus.ReadDoubleWord(CycleCount), "CYCCNTENA clear keeps the counter before the tap edge");
                bus.WriteDoubleWord(DwtControl, CycleEventEnable | CycleCounterEnable);
                RunFor(1);
                ExpectPacketCount(1, "resuming CYCCNT emits at the preserved edge");

                packets.Clear();
                ConfigurePostCounter(0, 0, tap: CycleTapSelect);
                RunFor(1023);
                Equal(0, (uint)packets.Count, "CYCTAP selects bit 10 rather than bit 6");
                RunFor(1);
                ExpectPacketCount(1, "the first bit-10 edge emits at CYCCNT = 1024");
                Equal(1024, bus.ReadDoubleWord(CycleCount), "CYCCNT reaches the bit-10 edge");

                packets.Clear();
                ConfigurePostCounter(1, 2);
                bus.WriteDoubleWord(CycleCount, 128);
                Equal(0, (uint)packets.Count, "a write between equal tap levels does not replay the skipped edges");
                bus.WriteDoubleWord(CycleCount, 320);
                Equal(0, (uint)packets.Count, "a write changing the tap level consumes only one tick");
                bus.WriteDoubleWord(CycleCount, 384);
                ExpectPacketCount(1, "the following falling transition from a CYCCNT write produces one event");

                packets.Clear();
                ConfigurePostCounter(0, 2);
                RunFor(64);
                ExpectPacketCount(1, "the listener sees the first underflow at CYCCNT = 64");
                RunFor(96); // Detach at 160, after the tick at 128 has decremented the reload value.
                itm.TracePacket -= packets.Add;
                try
                {
                    RunFor(540); // Cross underflows at 256, 448 and 640 while detached.
                }
                finally
                {
                    itm.TracePacket += packets.Add;
                }

                Equal(1, (uint)packets.Count, "reconnecting at CYCCNT = 700 does not replay missed packets");
                RunFor(131);
                Equal(1, (uint)packets.Count, "the original countdown produces no packet through CYCCNT = 831");
                RunFor(1);
                ExpectPacketCount(2, "the reconnected listener sees exactly one packet at CYCCNT = 832");
                Equal(832, bus.ReadDoubleWord(CycleCount), "the reconnect preserves the counter-relative deadline");
            }
            finally
            {
                itm.TracePacket -= packets.Add;
            }

            Console.WriteLine("ME05 DWT POSTCNT checks passed");
            Environment.ExitCode = 0;

            void ConfigurePostCounter(uint initial, uint reload, uint tap = 0, uint? enableWithPostInit = null)
            {
                bus.WriteDoubleWord(DwtControl, 0);
                bus.WriteDoubleWord(CycleCount, 0);
                var counterConfig = CycleCounterEnable | tap | (reload << 1);
                bus.WriteDoubleWord(DwtControl, counterConfig | (initial << 5));
                bus.WriteDoubleWord(DwtControl, counterConfig | CycleEventEnable | ((enableWithPostInit ?? initial) << 5));
            }

            void CheckPacketGate(uint control, string disabledGate)
            {
                packets.Clear();
                bus.WriteDoubleWord(ItmControl, control);
                ConfigurePostCounter(0, 1);
                RunFor(64);
                Equal(0, (uint)packets.Count, $"{disabledGate} clear suppresses the packet at the first edge");
                Equal(64, bus.ReadDoubleWord(CycleCount), $"CYCCNT still counts with {disabledGate} clear");
                bus.WriteDoubleWord(ItmControl, ItmEnable | TxEnable);
                RunFor(64);
                Equal(0, (uint)packets.Count, $"the reload from the edge while {disabledGate} was clear consumes the next tick");
                RunFor(63);
                Equal(0, (uint)packets.Count, "reenabling the ITM does not emit an early packet");
                RunFor(1);
                ExpectPacketCount(1, $"the next underflow after reenabling {disabledGate} emits a packet");
            }

            void ExpectPacketCount(uint expected, string description)
            {
                Equal(expected, (uint)packets.Count, description);
                var packet = packets[packets.Count - 1];
                Equal(2, (uint)packet.Length, "the Cycle event has a one-byte payload");
                Equal(0x05, packet[0], "the header identifies an Event Counter packet");
                Equal(0x20, packet[1], "the payload reports only the Cycle event");
            }
        }

        private static void RunFor(ulong microseconds)
            => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(microseconds));

        private static void Equal(uint expected, uint actual, string description)
        {
            if(expected != actual)
            {
                throw new RecoverableException($"{description}, expected 0x{expected:x}, got 0x{actual:x}");
            }
        }

        private const uint VectorTable = 0x20000000, ThumbCode = 0x20000100, SystemClock = 0x4007c000;
        private const uint DwtControl = 0xe0001000, CycleCount = DwtControl + 4, Demcr = 0xe000edfc, ItmControl = 0xe0000e80;
        private const uint TraceEnable = 1u << 24, CycleEventEnable = 1u << 22, CycleTapSelect = 1u << 9;
        private const uint PostInitMask = 0xfu << 5, CycleCounterEnable = 1, ItmEnable = 1, TxEnable = 1u << 3;
    }
}
