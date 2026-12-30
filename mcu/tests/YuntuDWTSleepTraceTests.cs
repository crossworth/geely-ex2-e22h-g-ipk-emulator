using System;
using System.Collections.Generic;
using System.IO;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.IRQControllers;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuDWTSleepTraceTests
    {
        public static void CheckYuntuDWTSleepTrace(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var nvic = (NVIC)machine["sysbus.nvic"];
            var itm = (YuntuITM)machine["sysbus.itm"];
            const uint itmControl = 0xe0000e80;
            const uint itmEnable = 1, dwtPacketsEnable = 1 << 3;
            var packets = new List<byte[]>();

            bus.WriteDoubleWord(SystemClock, 3); // 12 MHz SIRC.
            bus.WriteDoubleWord(SystemClock + 4, 0x000b0300); // 1 MHz core.
            bus.WriteDoubleWord(VectorTable, 0x20003000);
            bus.WriteDoubleWord(VectorTable + 4, ThumbCode | 1);
            cpu.VectorTableOffset = VectorTable;
            cpu.PerformanceInMips = 1;
            cpu.AssembleBlock(ThumbCode, "wfi\nb .");

            bus.WriteDoubleWord(Demcr, TraceEnable);
            bus.WriteDoubleWord(DwtControl, SleepEventEnable);
            itm.TracePacket += packets.Add;
            try
            {
                machine.ScheduleAction(TimeInterval.FromMicroseconds(20u), _ => { });
                RunFor(50);
                Equal(1, nvic.InSleep.IsSet ? 1u : 0u, "the guest is in regular WFI sleep");

                CheckPacketGate(dwtPacketsEnable, "ITMENA");
                CheckPacketGate(itmEnable, "DWTENA");
                bus.WriteDoubleWord(itmControl, itmEnable | dwtPacketsEnable);
                Equal(0, (uint)packets.Count, "enabling both ITM gates does not emit packets from earlier wraps");

                bus.WriteDoubleWord(SleepCount, 0xff);
                bus.WriteDoubleWord(Demcr, 0);
                RunFor(3);
                Equal(0xff, bus.ReadDoubleWord(SleepCount), "TRCENA prevents the counter from wrapping");
                Equal(0, (uint)packets.Count, "TRCENA suppresses trace packets");

                bus.WriteDoubleWord(Demcr, TraceEnable);
                RunFor(1);
                Equal(1, (uint)packets.Count, "the first resumed cycle emits a packet before polling SLEEPCNT");
                CheckSleepOverflowPacket(packets[0]);
                Equal(0, bus.ReadDoubleWord(SleepCount), "the resumed counter wraps to zero");

                packets.Clear();
                RunFor(513);
                Equal(2, (uint)packets.Count, "two further wraps emit distinct packets during the same WFI");
                CheckSleepOverflowPacket(packets[0]);
                CheckSleepOverflowPacket(packets[1]);
                Equal(1, bus.ReadDoubleWord(SleepCount), "two wraps leave the expected counter remainder");

                CheckPendingOverflowSnapshot(machine, itm);
            }
            finally
            {
                itm.TracePacket -= packets.Add;
            }

            Console.WriteLine("ME05 DWT sleep trace checks passed");
            Environment.ExitCode = 0;

            void CheckPacketGate(uint control, string disabledGate)
            {
                bus.WriteDoubleWord(itmControl, control);
                bus.WriteDoubleWord(SleepCount, 0xff);
                RunFor(1);
                Equal(0, bus.ReadDoubleWord(SleepCount), $"the counter wraps with {disabledGate} clear");
                Equal(0, (uint)packets.Count, $"{disabledGate} clear suppresses the packet");
            }
        }

        private static void CheckPendingOverflowSnapshot(IMachine machine, YuntuITM itm)
        {
            machine.SystemBus.WriteDoubleWord(SleepCount, 0xfa);
            RunFor(2);
            Equal(0xfc, machine.SystemBus.ReadDoubleWord(SleepCount), "the snapshot starts four cycles before overflow");

            var manager = EmulationManager.Instance;
            if(!manager.CurrentEmulation.TryGetMachineName(machine, out var machineName))
            {
                throw new RecoverableException("DWT sleep trace snapshot test machine has no name");
            }
            var snapshot = Path.Combine(Path.GetTempPath(), $"ipk-dwt-sleep-trace-{Guid.NewGuid():N}.save");
            // Leave a listener attached during capture so restoring it instead of dropping it fails the test.
            itm.TracePacket += RejectRestoredListener;
            try
            {
                manager.Save(snapshot);
                manager.Load(snapshot);
                if(!manager.CurrentEmulation.TryGetMachineByName(machineName, out var restored))
                {
                    throw new RecoverableException("DWT sleep trace machine is absent after restoring the snapshot");
                }

                var restoredITM = (YuntuITM)restored["sysbus.itm"];
                var restoredNVIC = (NVIC)restored["sysbus.nvic"];
                var restoredPackets = new List<byte[]>();
                restoredITM.TracePacket += restoredPackets.Add;
                try
                {
                    Equal(1, restoredNVIC.InSleep.IsSet ? 1u : 0u, "the restored guest remains in WFI");
                    RunFor(3);
                    Equal(0, (uint)restoredPackets.Count, "the restored deadline emits no packet one cycle early");
                    RunFor(1);
                    Equal(1, (uint)restoredPackets.Count, "the restored deadline emits one packet on the fourth cycle");
                    CheckSleepOverflowPacket(restoredPackets[0]);
                    Equal(0, restored.SystemBus.ReadDoubleWord(SleepCount), "the restored sleep counter wraps to zero");
                    RunFor(5);
                    Equal(1, (uint)restoredPackets.Count, "the restored deadline emits no duplicate packet");
                }
                finally
                {
                    restoredITM.TracePacket -= restoredPackets.Add;
                }
            }
            finally
            {
                itm.TracePacket -= RejectRestoredListener;
                File.Delete(snapshot);
            }
        }

        private static void RejectRestoredListener(byte[] packet)
            => throw new RecoverableException("The ITM snapshot retained the original trace listener");

        private static void CheckSleepOverflowPacket(byte[] packet)
        {
            // Armv8-M Architecture Reference Manual, F1.2.5 Event Counter packet.
            Equal(2, (uint)packet.Length, "the Event Counter packet has a one-byte payload");
            Equal(0x05, packet[0], "the hardware-source header identifies the Event Counter packet");
            Equal(0x04, packet[1], "the payload reports only DWT_SLEEPCNT overflow");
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

        private const uint VectorTable = 0x20000000, ThumbCode = 0x20000100;
        private const uint SystemClock = 0x4007c000;
        private const uint DwtControl = 0xe0001000, SleepCount = DwtControl + 0x10, Demcr = 0xe000edfc;
        private const uint TraceEnable = 1u << 24, SleepEventEnable = 1u << 19;
    }
}
