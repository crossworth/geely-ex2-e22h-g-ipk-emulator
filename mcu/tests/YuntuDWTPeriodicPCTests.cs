using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.IRQControllers;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuDWTPeriodicPCTests
    {
        public static void CheckYuntuDWTPeriodicPC(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var nvic = (NVIC)machine["sysbus.nvic"];
            var itm = (YuntuITM)machine["sysbus.itm"];
            var packets = new List<string>();

            bus.WriteDoubleWord(SystemClock, 3); // 12 MHz SIRC.
            bus.WriteDoubleWord(SystemClock + 4, 0x000b0300); // 1 MHz core.
            cpu.PerformanceInMips = 1;
            bus.WriteDoubleWord(VectorTable, InitialStack);
            bus.WriteDoubleWord(VectorTable + 4, ThreadCode | 1);
            bus.WriteDoubleWord(VectorTable + 4 * NmiVector, NmiHandler | 1);
            cpu.VectorTableOffset = VectorTable;
            cpu.AssembleBlock(ThreadCode, "wfi\nb.n .");
            cpu.AssembleBlock(NmiHandler, "bx lr");

            itm.TracePacket += CapturePacket;
            try
            {
                machine.ScheduleAction(TimeInterval.FromMicroseconds(20u), _ => { });
                RunFor(50);
                Equal(1, nvic.InSleep.IsSet ? 1u : 0u, "the guest enters normal WFI sleep");
                bus.WriteDoubleWord(Demcr, TraceEnable);
                bus.WriteDoubleWord(ItmTraceControl, ItmEnable | ItmDwtEnable);

                const uint sleepTiming = (1u << PostInitShift) | (2u << PostPresetShift);
                StartPostCounter(sleepTiming, PcSampleEnable);
                RunFor(127);
                Equal(0, (uint)packets.Count, "POSTINIT=1 delays the first sample until the second bit 6 edge");
                RunFor(1);
                Equal(1, (uint)packets.Count, "the bit 6 falling edge generates the first sample");
                CheckPacket(packets[0], "1500", "the PC sample reports a sleeping processor");
                RunFor(188);
                RunForNanoseconds(500);
                Equal(316, bus.ReadDoubleWord(CycleCount), "the snapshot starts halfway through the 317th cycle");
                Equal(1, (uint)packets.Count, "POSTPRESET=2 delays the next sample for three edges");

                var restored = CheckRestoredWfiDeadline(machine, itm);
                itm.TracePacket -= CapturePacket;
                bus = restored.SystemBus;
                cpu = (CortexM)restored["sysbus.cpu"];
                nvic = (NVIC)restored["sysbus.nvic"];
                itm = (YuntuITM)restored["sysbus.itm"];
                itm.TracePacket += CapturePacket;

                packets.Clear();
                CheckItmGate(ItmDwtEnable, "ITMENA");
                CheckItmGate(ItmEnable, "TXENA");
                bus.WriteDoubleWord(ItmTraceControl, ItmEnable | ItmDwtEnable);
                Equal(0, (uint)packets.Count, "enabling hardware trace does not replay missed samples");
                bus.WriteDoubleWord(Demcr, 0);
                var frozenCount = bus.ReadDoubleWord(CycleCount);
                RunFor(192);
                Equal(frozenCount, bus.ReadDoubleWord(CycleCount), "TRCENA clear freezes CYCCNT");
                Equal(0, (uint)packets.Count, "TRCENA clear suppresses PC samples");

                bus.WriteDoubleWord(Demcr, TraceEnable);
                bus.WriteDoubleWord(DwtControl, sleepTiming | PcSampleEnable);
                RunFor(192);
                Equal(frozenCount, bus.ReadDoubleWord(CycleCount), "CYCCNTENA clear stops CYCCNT");
                Equal(0, (uint)packets.Count, "CYCCNTENA clear stops PC sampling");

                bus.WriteDoubleWord(ICSR, NmiPendingSet);
                RunFor(50);
                Equal(0, nvic.InSleep.IsSet ? 1u : 0u, "NMI wakes WFI and returns to Thread mode");
                Equal(ThreadLoop, (uint)cpu.PC.RawValue, "the guest runs the single-instruction Thumb loop");

                StartPostCounter(CycleTap10, PcSampleEnable | CycleEventEnable);
                RunFor(1023);
                Equal(0, (uint)packets.Count, "CYCTAP=1 waits for the first bit 10 edge");
                RunFor(1);
                Equal(1, (uint)packets.Count, "PCSAMPLENA wins over CYCEVTENA at the rising edge");
                CheckPacket(packets[0], "1702010020", "the awake PC sample contains the Thumb loop address");
                RunFor(1024);
                Equal(2, (uint)packets.Count, "the bit 10 falling edge also produces only a PC sample");
                CheckPacket(packets[1], "1702010020", "the next sample contains the same loop address");

                packets.Clear();
                StartPostCounter(0, CycleEventEnable);
                RunFor(64);
                Equal(1, (uint)packets.Count, "CYCEVTENA alone generates an Event Counter packet");
                CheckPacket(packets[0], "0520", "the Event Counter packet has its Cyc bit set");
            }
            finally
            {
                itm.TracePacket -= CapturePacket;
            }

            Console.WriteLine("ME05 DWT periodic PC sample checks passed");
            Environment.ExitCode = 0;

            void StartPostCounter(uint timing, uint mode)
            {
                // The 0-to-enabled transition loads the POSTINIT value from the preceding write.
                bus.WriteDoubleWord(DwtControl, 0);
                bus.WriteDoubleWord(CycleCount, 0);
                bus.WriteDoubleWord(DwtControl, timing);
                bus.WriteDoubleWord(DwtControl, timing | CycleCounterEnable | mode);
            }

            void CheckItmGate(uint control, string clearedGate)
            {
                bus.WriteDoubleWord(ItmTraceControl, control);
                var before = bus.ReadDoubleWord(CycleCount);
                RunFor(192);
                Equal(before + 192, bus.ReadDoubleWord(CycleCount), $"{clearedGate} clear leaves CYCCNT running");
                Equal(0, (uint)packets.Count, $"{clearedGate} clear suppresses PC samples");
            }

            void CapturePacket(byte[] packet) => packets.Add(Convert.ToHexString(packet));
        }

        private static IMachine CheckRestoredWfiDeadline(IMachine machine, YuntuITM itm)
        {
            var manager = EmulationManager.Instance;
            if(!manager.CurrentEmulation.TryGetMachineName(machine, out var machineName))
            {
                throw new RecoverableException("DWT periodic PC snapshot test machine has no name");
            }
            var snapshot = Path.Combine(Path.GetTempPath(), $"ipk-dwt-periodic-pc-{Guid.NewGuid():N}.save");
            Interlocked.Exchange(ref originalListenerPackets, 0);
            itm.TracePacket += CountOriginalListenerPacket;
            try
            {
                manager.Save(snapshot);
                manager.Load(snapshot);
                if(!manager.CurrentEmulation.TryGetMachineByName(machineName, out var restored))
                {
                    throw new RecoverableException("DWT periodic PC snapshot test machine is absent after restore");
                }

                var restoredBus = restored.SystemBus;
                var restoredItm = (YuntuITM)restored["sysbus.itm"];
                var restoredNvic = (NVIC)restored["sysbus.nvic"];
                var packets = new List<string>();
                restoredItm.TracePacket += CapturePacket;
                try
                {
                    Equal(1, restoredNvic.InSleep.IsSet ? 1u : 0u, "the restored core is still waiting in WFI");
                    Equal(316, restoredBus.ReadDoubleWord(CycleCount), "restoring preserves the integer cycle count");
                    RunForNanoseconds(3499);
                    Equal(0, (uint)packets.Count, "restoring does not emit before the next tap edge");
                    RunForNanoseconds(1);
                    Equal(320, restoredBus.ReadDoubleWord(CycleCount), "the restored fractional cycle reaches the tap edge");
                    Equal(1, (uint)packets.Count, "the restored POSTCNT underflows at the original deadline");
                    CheckPacket(packets[0], "1500", "the restored deadline emits a sleeping PC sample");
                    RunFor(191);
                    Equal(1, (uint)packets.Count, "the reloaded POSTCNT waits for its third tap edge");
                    RunFor(1);
                    Equal(2, (uint)packets.Count, "the next sample uses the restored POSTPRESET interval");
                    CheckPacket(packets[1], "1500", "the next packet still reports WFI sleep");
                    Equal(0, (uint)Volatile.Read(ref originalListenerPackets), "the old listener does not receive restored samples");
                }
                finally
                {
                    restoredItm.TracePacket -= CapturePacket;
                }
                return restored;

                void CapturePacket(byte[] packet) => packets.Add(Convert.ToHexString(packet));
            }
            finally
            {
                itm.TracePacket -= CountOriginalListenerPacket;
                File.Delete(snapshot);
            }
        }

        private static void CountOriginalListenerPacket(byte[] packet)
            => Interlocked.Increment(ref originalListenerPackets);

        private static void RunFor(ulong microseconds)
            => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(microseconds));

        private static void RunForNanoseconds(ulong nanoseconds)
            => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(nanoseconds));

        private static void CheckPacket(string packet, string expected, string description)
        {
            if(packet != expected)
            {
                throw new RecoverableException($"{description}: expected {expected}, got {packet}");
            }
        }

        private static void Equal(uint expected, uint actual, string description)
        {
            if(expected != actual)
            {
                throw new RecoverableException($"{description}: expected 0x{expected:x}, got 0x{actual:x}");
            }
        }

        private static int originalListenerPackets;

        private const uint VectorTable = 0x20000000, ThreadCode = 0x20000100, ThreadLoop = ThreadCode + 2;
        private const uint NmiHandler = 0x20000200, InitialStack = 0x20003000, NmiVector = 2;
        private const uint SystemClock = 0x4007c000, DwtControl = 0xe0001000, CycleCount = DwtControl + 4;
        private const uint ItmTraceControl = 0xe0000e80, ICSR = 0xe000ed04, Demcr = 0xe000edfc;
        private const uint TraceEnable = 1u << 24, PcSampleEnable = 1u << 12, CycleEventEnable = 1u << 22;
        private const uint CycleCounterEnable = 1, CycleTap10 = 1u << 9;
        private const int PostInitShift = 5, PostPresetShift = 1;
        private const uint ItmEnable = 1, ItmDwtEnable = 1u << 3, NmiPendingSet = 1u << 31;
    }
}
