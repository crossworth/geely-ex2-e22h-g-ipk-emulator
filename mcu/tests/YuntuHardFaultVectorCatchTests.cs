using System;
using System.Collections.Generic;
using System.Linq;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuHardFaultVectorCatchTests
    {
        public static void CheckYuntuHardFaultVectorCatchStickySyndromes(this IMachine machine, bool clearForced, bool catchVectorError)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var itm = (YuntuITM)machine["sysbus.itm"];
            var tracePackets = new List<string>();
            var supervisorVectorAddress = VectorTable + 4 * SupervisorCallVector;
            bus.WriteDoubleWord(VectorTable, InitialStack);
            bus.WriteDoubleWord(VectorTable + 4, ThreadCode | 1);
            bus.WriteDoubleWord(VectorTable + 4 * HardFaultVector, HardFaultHandler | 1);
            bus.WriteDoubleWord(supervisorVectorAddress, SupervisorCallHandler | 1);

            cpu.VectorTableOffset = VectorTable;
            cpu.AssembleBlock(ThreadCode, $@"
                ldr r4, =0x{Result:x}
                udf #0
                movs r0, #1
                str r0, [r4, #4]
            wait_for_svc:
                ldr r0, [r4, #8]
                cmp r0, #0
                beq wait_for_svc
                svc #0
                movs r0, #2
                str r0, [r4, #4]
            done:
                b done");
            cpu.AssembleBlock(HardFaultHandler, $@"
                ldr r0, [r4]
                adds r0, #1
                str r0, [r4]
                cmp r0, #1
                bne disarm_injection
                ldr r1, [sp, #24]
                adds r1, #2
                str r1, [sp, #24]
                bx lr
            disarm_injection:
                ldr r1, =0x{EMUChannelEnable:x}
                movs r0, #0
                str r0, [r1]
                bx lr");
            cpu.AssembleBlock(SupervisorCallHandler, @"
                mrs r0, ipsr
                str r0, [r4, #12]
                bx lr");

            bus.WriteDoubleWord(DHCSR, DebugKey | DebugEnable);
            RunFor();
            Equal(1, bus.ReadDoubleWord(Result), "the initial UDF escalates and its HardFault handler executes");
            Equal(1, bus.ReadDoubleWord(Result + 4), "the guest returns from the initial HardFault");
            Equal(Forced, bus.ReadDoubleWord(HFSR), "HFSR.FORCED remains set after exception return");

            if(clearForced)
            {
                bus.WriteDoubleWord(HFSR, Forced);
                Equal(0, bus.ReadDoubleWord(HFSR), "FORCED clears on write one");
            }

            // TLib reads exception vectors physically. Use the SRAM bus path for this page so
            // the EMU can reject just the SVC vector word while the replacement vector remains readable.
            var vectorPage = new Antmicro.Renode.Core.Range(VectorTable, cpu.PageSize);
            cpu.SetMappedMemoryEnabled(vectorPage, false);
            bus.WriteDoubleWord(EMUClock, 1);
            bus.WriteDoubleWord(EMUUpperInjectAddress, supervisorVectorAddress);
            bus.WriteDoubleWord(EMUUpperDataBits, 3);
            bus.WriteDoubleWord(EMUChannelEnable, EMUUpperBank);
            bus.WriteDoubleWord(EMUGlobalEnable, 1);
            bus.WriteDoubleWord(DwtControl, ExceptionTraceEnable);
            bus.WriteDoubleWord(ItmTraceControl, ItmEnable | ItmDwtEnable);
            bus.WriteDoubleWord(DEMCR, TraceEnable | (catchVectorError ? CatchInterruptError : CatchHardError));
            bus.WriteDoubleWord(Result + 8, 1);

            RunWithTrace();
            Equal((clearForced ? 0 : Forced) | VectorTableFault, bus.ReadDoubleWord(HFSR),
                "the failed SVC vector fetch adds HFSR.VECTTBL");
            Equal(supervisorVectorAddress, bus.ReadDoubleWord(EMUUpperErrorAddress), "the EMU rejected the SVC vector word");
            if(!clearForced || catchVectorError)
            {
                Equal(HaltRequest | Halted, bus.ReadDoubleWord(DHCSR) & (HaltRequest | Halted), "a matching HFSR bit enables HardFault catch");
                Equal(VectorCatch, bus.ReadDoubleWord(DFSR), "HardFault vector catch records DFSR.VCATCH");
                Equal(HardFaultVector, bus.ReadDoubleWord(ICSR) & 0x1ff, "the replacement HardFault is active");
                Equal(HardFaultHandler, (uint)cpu.PC.RawValue, "the catch pauses before the replacement handler");
                Equal(1, bus.ReadDoubleWord(Result), "the replacement HardFault handler has yet to execute");
                Equal(0, bus.ReadDoubleWord(Result + 12), "the SVC handler has yet to execute");
                CheckTrace("at vector catch, only the replacement HardFault has entered", "0E0310");

                bus.WriteDoubleWord(DHCSR, DebugKey | DebugEnable);
                RunWithTrace();
            }
            else
            {
                Equal(0, bus.ReadDoubleWord(DHCSR) & Halted, "VC_HARDERR does not catch VECTTBL with FORCED cleared");
                Equal(0, bus.ReadDoubleWord(DFSR) & VectorCatch, "the unmatched HardFault never records a vector catch");
            }
            Equal(2, bus.ReadDoubleWord(Result), "the replacement HardFault handler executes");
            Equal(SupervisorCallVector, bus.ReadDoubleWord(Result + 12), "the retried SVC vector is readable");
            Equal(2, bus.ReadDoubleWord(Result + 4), "the guest resumes after SVC");
            CheckTrace("HardFault enters first, then tail-chains to the retried SVC before returning to Thread",
                "0E0310", "0E0320", "0E0B10", "0E0B20", "0E0030");
            Console.WriteLine("ME05 HardFault sticky vector catch checks passed");
            Environment.ExitCode = 0;

            void CaptureTracePacket(byte[] packet) => tracePackets.Add(Convert.ToHexString(packet));

            void RunWithTrace()
            {
                itm.TracePacket += CaptureTracePacket;
                try
                {
                    RunFor();
                }
                finally
                {
                    itm.TracePacket -= CaptureTracePacket;
                }
            }

            void CheckTrace(string description, params string[] expected)
            {
                if(!expected.SequenceEqual(tracePackets))
                {
                    throw new RecoverableException($"{description}: expected [{string.Join(", ", expected)}], got [{string.Join(", ", tracePackets)}]");
                }
            }
        }

        private static void RunFor()
            => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(40u));

        private static void Equal(uint expected, uint actual, string description)
        {
            if(actual != expected)
            {
                throw new RecoverableException($"{description}: expected 0x{expected:X8}, got 0x{actual:X8}");
            }
        }

        private const uint VectorTable = 0x20000000, ThreadCode = 0x20001000, HardFaultHandler = 0x20001100;
        private const uint SupervisorCallHandler = 0x20001200, InitialStack = 0x20003000, Result = 0x20004000;
        private const uint HardFaultVector = 3, SupervisorCallVector = 11;
        private const uint EMUClock = 0x4007d000 + 114 * 4, EMUGlobalEnable = 0x40072000, EMUChannelEnable = 0x40072004;
        private const uint EMUUpperInjectAddress = 0x40072020, EMUUpperDataBits = 0x40072028, EMUUpperErrorAddress = 0x40072120;
        private const uint EMUUpperBank = 2;
        private const uint ICSR = 0xe000ed04, HFSR = 0xe000ed2c, DFSR = 0xe000ed30, DHCSR = 0xe000edf0, DEMCR = 0xe000edfc;
        private const uint DwtControl = 0xe0001000, ItmTraceControl = 0xe0000e80;
        private const uint ExceptionTraceEnable = 1u << 16, TraceEnable = 1u << 24, ItmEnable = 1, ItmDwtEnable = 1u << 3;
        private const uint DebugKey = 0xa05f0000, DebugEnable = 1, HaltRequest = 2, Halted = 1u << 17;
        private const uint VectorTableFault = 1u << 1, VectorCatch = 1u << 3, Forced = 1u << 30;
        private const uint CatchInterruptError = 1u << 9, CatchHardError = 1u << 10;
    }
}
