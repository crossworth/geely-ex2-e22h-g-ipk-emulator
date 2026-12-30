using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuDWTNestedExceptionTraceTests
    {
        public static void CheckYuntuDWTNestedExceptionTrace(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var itm = (YuntuITM)machine["sysbus.itm"];
            var entryPackets = new List<byte[]>();
            var manager = EmulationManager.Instance;
            if(!manager.CurrentEmulation.TryGetMachineName(machine, out var machineName))
            {
                throw new RecoverableException("DWT nested exception trace machine has no name");
            }
            var snapshot = Path.Combine(Path.GetTempPath(), $"ipk-dwt-nested-trace-{Guid.NewGuid():N}.save");
            bus.WriteDoubleWord(VectorTable, InitialStack);
            bus.WriteDoubleWord(VectorTable + 4, ThreadCode | 1);
            bus.WriteDoubleWord(VectorTable + 4 * NmiVector, NmiHandler | 1);
            bus.WriteDoubleWord(VectorTable + 4 * SvcVector, SvcHandler | 1);
            bus.WriteDoubleWord(Result + 16, uint.MaxValue);
            cpu.VectorTableOffset = VectorTable;

            cpu.AssembleBlock(ThreadCode, $@"
                ldr r4, =0x{Result:x}
                svc #0
                mrs r0, ipsr
                str r0, [r4, #16]
                b.n .");
            cpu.AssembleBlock(SvcHandler, $@"
                mrs r0, ipsr
                str r0, [r4]
                ldr r1, =0x{ICSR:x}
                ldr r0, =0x{NmiSetPending:x}
                str r0, [r1]
                wait_for_nmi:
                ldr r0, [r4, #4]
                cmp r0, #0
                beq wait_for_nmi
                mrs r0, ipsr
                str r0, [r4, #8]
                bx lr");
            cpu.AssembleBlock(NmiHandler, @"
                mrs r0, ipsr
                str r0, [r4, #4]
                wait_for_host:
                ldr r0, [r4, #12]
                cmp r0, #0
                beq wait_for_host
                bx lr");

            bus.WriteDoubleWord(DEMCR, TraceEnable);
            bus.WriteDoubleWord(DwtControl, ExceptionTraceEnable);
            bus.WriteDoubleWord(ItmTraceControl, ItmEnable | ItmDwtEnable);
            itm.TracePacket += entryPackets.Add;
            try
            {
                RunSlice();
                Equal(SvcVector, bus.ReadDoubleWord(Result), "SVC starts before triggering NMI");
                Equal(NmiVector, bus.ReadDoubleWord(Result + 4), "NMI runs while SVC is active");
                Equal(0, bus.ReadDoubleWord(Result + 8), "SVC has not resumed while NMI waits");
                Equal(InitialStack - 64, (uint)cpu.SP.RawValue, "both exception frames are stacked");
                Equal(2, (uint)entryPackets.Count, "the trace contains two entries before any return");
                CheckPacket(entryPackets[0], new byte[] { 0x0e, SvcVector, 0x10 }, "Enter SVC");
                CheckPacket(entryPackets[1], new byte[] { 0x0e, NmiVector, 0x10 }, "Enter NMI");

                Interlocked.Exchange(ref originalListenerPackets, 0);
                itm.TracePacket += CountOriginalListenerPacket;
                manager.Save(snapshot);
                manager.Load(snapshot);
                if(!manager.CurrentEmulation.TryGetMachineByName(machineName, out var restored))
                {
                    throw new RecoverableException("DWT nested exception trace machine is absent after restoring the snapshot");
                }

                var restoredBus = restored.SystemBus;
                var restoredCpu = (CortexM)restored["sysbus.cpu"];
                var restoredItm = (YuntuITM)restored["sysbus.itm"];
                var returnPackets = new List<byte[]>();
                restoredItm.TracePacket += returnPackets.Add;
                try
                {
                    Equal(NmiVector, restoredBus.ReadDoubleWord(ICSR) & ActiveVectorMask, "the restored NMI is active");
                    Equal(InitialStack - 64, (uint)restoredCpu.SP.RawValue, "the restored guest retains both frames");
                    RunSlice();
                    Equal(0, (uint)returnPackets.Count, "resuming the waiting NMI does not replay either entry packet");

                    restoredBus.WriteDoubleWord(Result + 12, 1);
                    RunSlice();
                    Equal(SvcVector, restoredBus.ReadDoubleWord(Result + 8), "returning from NMI resumes SVC");
                    Equal(0, restoredBus.ReadDoubleWord(Result + 16), "returning from SVC resumes Thread mode");
                    Equal(InitialStack, (uint)restoredCpu.SP.RawValue, "both exception frames are unstacked");
                    Equal(0, (uint)Volatile.Read(ref originalListenerPackets), "the snapshot does not restore the original trace listener");
                    Equal(4, (uint)returnPackets.Count, "the new listener receives only the four exit and return packets");
                    CheckPacket(returnPackets[0], new byte[] { 0x0e, NmiVector, 0x20 }, "Exit NMI");
                    CheckPacket(returnPackets[1], new byte[] { 0x0e, SvcVector, 0x30 }, "Return to SVC");
                    CheckPacket(returnPackets[2], new byte[] { 0x0e, SvcVector, 0x20 }, "Exit SVC");
                    CheckPacket(returnPackets[3], new byte[] { 0x0e, 0, 0x30 }, "Return to Thread");
                }
                finally
                {
                    restoredItm.TracePacket -= returnPackets.Add;
                }
            }
            finally
            {
                itm.TracePacket -= CountOriginalListenerPacket;
                itm.TracePacket -= entryPackets.Add;
                File.Delete(snapshot);
            }

            Console.WriteLine("ME05 DWT nested exception trace checks passed");
            Environment.ExitCode = 0;
        }

        private static void CountOriginalListenerPacket(byte[] packet)
            => Interlocked.Increment(ref originalListenerPackets);

        private static void CheckPacket(byte[] packet, byte[] expected, string description)
        {
            if(!expected.SequenceEqual(packet))
            {
                throw new RecoverableException($"{description}, expected {Convert.ToHexString(expected)}, got {Convert.ToHexString(packet)}");
            }
        }

        private static void RunSlice()
            => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(20u));

        private static void Equal(uint expected, uint actual, string description)
        {
            if(expected != actual)
            {
                throw new RecoverableException($"{description}, expected 0x{expected:x}, got 0x{actual:x}");
            }
        }

        private static int originalListenerPackets;

        private const uint VectorTable = 0x20000000, InitialStack = 0x20003000, Result = 0x20001000;
        private const uint ThreadCode = 0x20000100, SvcHandler = 0x20000200, NmiHandler = 0x20000300;
        private const byte NmiVector = 2, SvcVector = 11;
        private const uint ActiveVectorMask = 0x1ff;
        private const uint ICSR = 0xe000ed04, DEMCR = 0xe000edfc, DwtControl = 0xe0001000, ItmTraceControl = 0xe0000e80;
        private const uint NmiSetPending = 1u << 31, TraceEnable = 1u << 24, ExceptionTraceEnable = 1u << 16;
        private const uint ItmEnable = 1, ItmDwtEnable = 1u << 3;
    }
}
