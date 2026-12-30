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
    public static class YuntuDWTDataTransferTraceTests
    {
        public static void CheckYuntuDWTPartialLoadTrace(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            bus.WriteDoubleWord(VectorTable, InitialStack);
            bus.WriteDoubleWord(VectorTable + 4, BootCode | 1);
            bus.WriteDoubleWord(VectorTable + 4 * BusFaultVector, Handler | 1);
            bus.WriteDoubleWord(FirstWord, FirstValue);
            bus.WriteDoubleWord(FaultWord, 0x55667788);
            cpu.VectorTableOffset = VectorTable;

            cpu.AssembleBlock(BootCode, $@"
                ldr r4, =0x{Result:x}
                ldr r0, =0x{SHCSR:x}
                ldr r1, =0x{BusFaultEnable:x}
                str r1, [r0]
                ldr r2, =0x{FirstWord:x}
                ldr r3, =0x{InstructionPC | 1:x}
                bx r3");
            cpu.AssembleBlock(InstructionPC, @"
                ldmia r2!, {r0, r1}
                movs r0, #1
                str r0, [r4, #16]
                b.n .");
            cpu.AssembleBlock(Handler, $@"
                mrs r0, ipsr
                str r0, [r4]
                ldr r0, =0x{CFSR:x}
                ldr r1, [r0]
                str r1, [r4, #4]
                ldr r0, =0x{BFAR:x}
                ldr r1, [r0]
                str r1, [r4, #8]
                ldr r1, [sp, #24]
                str r1, [r4, #12]
                b.n .");

            bus.WriteDoubleWord(Comparator1, FirstWord);
            bus.WriteDoubleWord(Function1, TraceWordReadWithPC);
            bus.WriteDoubleWord(Comparator2, FaultWord);
            bus.WriteDoubleWord(Function2, TraceWordReadValue);

            bus.WriteDoubleWord(EccClock, 1);
            bus.WriteDoubleWord(UpperInjectAddress, FaultWord);
            bus.WriteDoubleWord(UpperDataBits, 3);
            bus.WriteDoubleWord(EccChannelEnable, 2);
            bus.WriteDoubleWord(EccGlobalEnable, 1);

            var packets = RunWithTrace(machine);
            Equal(BusFaultVector, bus.ReadDoubleWord(Result), "the second LDM transfer reaches BusFault");
            Equal(0x8200, bus.ReadDoubleWord(Result + 4), "CFSR records PRECISERR and BFARVALID");
            Equal(FaultWord, bus.ReadDoubleWord(Result + 8), "BFAR identifies the second word");
            Equal(InstructionPC, bus.ReadDoubleWord(Result + 12), "the fault frame keeps the LDM address");
            Equal(0, bus.ReadDoubleWord(Result + 16), "the instruction following the fault has not executed");
            Equal(Matched, bus.ReadDoubleWord(Function1) & Matched, "the first transfer matched comparator 1");
            CheckPackets(packets, "5700020020", "9744332211");

            Console.WriteLine("ME05 DWT partial load trace checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuDWTStackingTrace(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            bus.WriteDoubleWord(VectorTable, InitialStack);
            bus.WriteDoubleWord(VectorTable + 4, BootCode | 1);
            bus.WriteDoubleWord(VectorTable + 4 * SvcVector, Handler | 1);
            bus.WriteDoubleWord(Comparator1, FrameBase);
            bus.WriteDoubleWord(Function1, TraceWordWriteWithPC);
            cpu.VectorTableOffset = VectorTable;

            cpu.AssembleBlock(BootCode, $@"
                ldr r4, =0x{Result:x}
                ldr r0, =0x{FirstValue:x}
                ldr r3, =0x{InstructionPC | 1:x}
                bx r3");
            cpu.AssembleBlock(InstructionPC, "svc #0\nb.n .");
            cpu.AssembleBlock(Handler, "mrs r0, ipsr\nstr r0, [r4]\nb.n .");

            var packets = RunWithTrace(machine);
            Equal(SvcVector, bus.ReadDoubleWord(Result), "the SVC handler runs after stacking");
            Equal(FrameBase, (uint)cpu.SP.RawValue, "the basic exception frame remains stacked");
            Equal(FirstValue, bus.ReadDoubleWord(FrameBase), "the watched store writes the saved R0");
            Equal(InstructionPC + 2, bus.ReadDoubleWord(FrameBase + 24), "SVC stacks the next Thread PC");
            // Armv8-M RSFSC uses the stacked return address in a hardware exception-entry PC packet.
            CheckPackets(packets, "5702020020", "9F44332211");

            Console.WriteLine("ME05 DWT exception stacking trace checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuDWTUnstackingTrace(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            bus.WriteDoubleWord(VectorTable, InitialStack);
            bus.WriteDoubleWord(VectorTable + 4, BootCode | 1);
            bus.WriteDoubleWord(VectorTable + 4 * SvcVector, Handler | 1);
            bus.WriteDoubleWord(Comparator1, FrameBase);
            bus.WriteDoubleWord(Function1, TraceWordReadWithPC);
            cpu.VectorTableOffset = VectorTable;

            cpu.AssembleBlock(BootCode, $@"
                ldr r4, =0x{Result:x}
                ldr r0, =0x{FirstValue:x}
                ldr r3, =0x{InstructionPC | 1:x}
                bx r3");
            cpu.AssembleBlock(InstructionPC, "svc #0\nstr r0, [r4]\nb.n .");
            cpu.AssembleBlock(Handler, "movs r0, #0\nbx lr");

            var packets = RunWithTrace(machine);
            Equal(InitialStack, (uint)cpu.SP.RawValue, "exception return restores the stack pointer");
            Equal(FirstValue, bus.ReadDoubleWord(Result), "Thread mode sees the unstacked R0 value");
            // The 16-bit MOVS precedes the BX LR that triggers the traced read.
            CheckPackets(packets, "5702030020", "9744332211");

            Console.WriteLine("ME05 DWT exception unstacking trace checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuDWTLazyPreservationTrace(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            bus.WriteDoubleWord(VectorTable, InitialStack);
            bus.WriteDoubleWord(VectorTable + 4, BootCode | 1);
            bus.WriteDoubleWord(VectorTable + 4 * SvcVector, Handler | 1);
            bus.WriteDoubleWord(S0Slot, StackSentinel);
            bus.WriteDoubleWord(Comparator1, S0Slot);
            bus.WriteDoubleWord(Function1, TraceWordWriteWithPC);
            cpu.VectorTableOffset = VectorTable;

            cpu.AssembleBlock(BootCode, $@"
                .fpu fpv5-sp-d16
                ldr r4, =0x{Result:x}
                ldr r0, =0x{CPACR:x}
                ldr r1, =0x00f00000
                str r1, [r0]
                ldr r0, =0x{FPCCR:x}
                ldr r1, =0xc0000000
                str r1, [r0]
                dsb sy
                isb sy
                ldr r0, =0x{FirstValue:x}
                vmov s0, r0
                svc #0
                vmov r0, s0
                str r0, [r4]
                b.n .");
            cpu.AssembleBlock(Handler, $@"
                ldr r0, =0x{FPCCR:x}
                ldr r1, [r0]
                str r1, [r4, #4]
                ldr r0, =0x{S0Slot:x}
                ldr r1, [r0]
                str r1, [r4, #8]
                ldr r0, =0x{HandlerS0:x}
                ldr r3, =0x{PreservePC | 1:x}
                bx r3");
            cpu.AssembleBlock(PreservePC, ".fpu fpv5-sp-d16\nvmov s0, r0\nbx lr");

            var packets = RunWithTrace(machine);
            Equal(1, bus.ReadDoubleWord(Result + 4) & 1, "FPCCR.LSPACT is set before the handler uses FP");
            Equal(StackSentinel, bus.ReadDoubleWord(Result + 8), "the S0 stack slot is untouched before VMOV");
            Equal(FirstValue, bus.ReadDoubleWord(S0Slot), "VMOV causes the hardware spill of the interrupted S0");
            Equal(0, bus.ReadDoubleWord(FPCCR) & 1, "completed preservation clears FPCCR.LSPACT");
            Equal(FirstValue, bus.ReadDoubleWord(Result), "exception return restores Thread S0");
            CheckPackets(packets, "5740030020", "9F44332211");

            Console.WriteLine("ME05 DWT lazy FP preservation trace checks passed");
            Environment.ExitCode = 0;
        }

        private static List<string> RunWithTrace(IMachine machine)
        {
            var bus = machine.SystemBus;
            var itm = (YuntuITM)machine["sysbus.itm"];
            var packets = new List<string>();
            bus.WriteDoubleWord(DEMCR, TraceEnable);
            bus.WriteDoubleWord(ItmTraceControl, ItmEnable | ItmDwtEnable);
            itm.TracePacket += CapturePacket;
            try
            {
                EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(100u));
                return packets;
            }
            finally
            {
                itm.TracePacket -= CapturePacket;
            }

            void CapturePacket(byte[] packet) => packets.Add(Convert.ToHexString(packet));
        }

        private static void CheckPackets(List<string> packets, params string[] expected)
        {
            if(!expected.SequenceEqual(packets))
            {
                throw new RecoverableException($"DWT trace, expected [{string.Join(", ", expected)}], got [{string.Join(", ", packets)}]");
            }
        }

        private static void Equal(uint expected, uint actual, string description)
        {
            if(expected != actual)
            {
                throw new RecoverableException($"{description}, expected 0x{expected:x}, got 0x{actual:x}");
            }
        }

        private const uint VectorTable = 0x20000000, BootCode = 0x20000100, InstructionPC = 0x20000200, Handler = 0x20000300;
        private const uint Result = 0x20001000, InitialStack = 0x20006000, FaultWord = 0x20002000, FirstWord = FaultWord - 4;
        private const uint FrameBase = InitialStack - 32, FirstValue = 0x11223344;
        private const uint PreservePC = Handler + 0x40, S0Slot = InitialStack - 0x48;
        private const uint CPACR = 0xe000ed88, FPCCR = 0xe000ef34, HandlerS0 = 0x55667788, StackSentinel = 0x99aabbcc;
        private const uint BusFaultVector = 5, SvcVector = 11, BusFaultEnable = 1u << 17;
        private const uint SHCSR = 0xe000ed24, CFSR = 0xe000ed28, BFAR = 0xe000ed38, DEMCR = 0xe000edfc;
        private const uint Comparator1 = 0xe0001030, Function1 = 0xe0001038, Comparator2 = 0xe0001040, Function2 = 0xe0001048;
        private const uint Word = 2u << 10, TraceValue = 2u << 4, TracePCAndValue = 3u << 4;
        private const uint ReadAddressWithValue = 0xe, WriteAddressWithValue = 0xd;
        private const uint TraceWordReadWithPC = Word | TracePCAndValue | ReadAddressWithValue;
        private const uint TraceWordReadValue = Word | TraceValue | ReadAddressWithValue;
        private const uint TraceWordWriteWithPC = Word | TracePCAndValue | WriteAddressWithValue, Matched = 1u << 24;
        private const uint ItmTraceControl = 0xe0000e80, ItmEnable = 1, ItmDwtEnable = 1u << 3, TraceEnable = 1u << 24;
        private const uint EccClock = 0x4007d000 + 114 * 4, EccGlobalEnable = 0x40072000, EccChannelEnable = 0x40072004;
        private const uint UpperInjectAddress = 0x40072020, UpperDataBits = 0x40072028;
    }
}
