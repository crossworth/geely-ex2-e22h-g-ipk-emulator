using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuFPBRegistersTests
    {
        public static void CheckYuntuFPBRegisters(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var emulation = EmulationManager.Instance.CurrentEmulation;
            bus.WriteDoubleWord(VectorTable, 0x20003000);
            bus.WriteDoubleWord(VectorTable + 4, ThumbCode | 1);
            cpu.VectorTableOffset = VectorTable;
            cpu.AssembleBlock(ThumbCode, "b.n .");
            emulation.RunFor(TimeInterval.FromMicroseconds(2u));
            cpu.Clocked = false;

            void CheckComparators(bool programmed, string description)
            {
                for(var index = 0u; index < ComparatorCount; index++)
                {
                    var expected = programmed ? ComparatorWord(index) : 0;
                    Equal(expected, bus.ReadDoubleWord(Comp0 + 4 * index), $"{description}, FP_COMP{index}");
                }
            }

            Equal(ControlReset, bus.ReadDoubleWord(Control), "FP_CTRL reports FPBv2 and eight comparators");
            CheckComparators(programmed: false, "initial comparator reset values");

            bus.WriteDoubleWord(Control, Enable);
            Equal(ControlReset, bus.ReadDoubleWord(Control), "KEY is required to enable the FPB");
            bus.WriteDoubleWord(Control, Key | Enable);
            Equal(ControlReset | Enable, bus.ReadDoubleWord(Control), "FP_CTRL enables the FPB and KEY reads as zero");
            bus.WriteDoubleWord(Control, 0);
            Equal(ControlReset | Enable, bus.ReadDoubleWord(Control), "KEY must accompany each write");
            bus.WriteDoubleWord(Control, Key);
            Equal(ControlReset, bus.ReadDoubleWord(Control), "a keyed write can disable the FPB");

            for(var index = 0u; index < ComparatorCount; index++)
            {
                bus.WriteDoubleWord(Comp0 + 4 * index, ComparatorWord(index));
            }
            bus.WriteDoubleWord(Comp0 + 4 * ComparatorCount, uint.MaxValue);
            Equal(0, bus.ReadDoubleWord(Comp0 + 4 * ComparatorCount), "the first unimplemented comparator is RAZ/WI");
            CheckComparators(programmed: true, "independent comparator words");
            bus.WriteDoubleWord(Remap, uint.MaxValue);
            Equal(0, bus.ReadDoubleWord(Remap), "FP_REMAP is RAZ/WI");

            foreach(var (offset, expected) in new (uint, uint)[]
            {
                (0xfbc, 0x47701a03), (0xfcc, 0),
                (0xfd0, 4), (0xfd4, 0), (0xfd8, 0), (0xfdc, 0),
                (0xfe0, 0x21), (0xfe4, 0xbd), (0xfe8, 0x0b), (0xfec, 0),
                (0xff0, 0x0d), (0xff4, 0x90), (0xff8, 0x05), (0xffc, 0xb1),
            })
            {
                bus.WriteDoubleWord(Control + offset, uint.MaxValue);
                Equal(expected, bus.ReadDoubleWord(Control + offset), $"read-only CoreSight identification at 0x{offset:x}");
            }

            bus.WriteDoubleWord(Control, Key | Enable);
            bus.WriteDoubleWord(ResetStatus, bus.ReadDoubleWord(ResetStatus));
            bus.WriteDoubleWord(Aircr, RequestSoftwareReset);
            emulation.RunFor(TimeInterval.FromMicroseconds(5u));
            Equal(SoftwareResetReason, bus.ReadDoubleWord(ResetStatus), "SYSRESETREQ reached the RCU");
            Equal(ControlReset | Enable, bus.ReadDoubleWord(Control), "warm reset preserves FP_CTRL.ENABLE");
            CheckComparators(programmed: true, "warm reset preserves all comparators");

            machine.Reset();
            Equal(1, bus.ReadDoubleWord(ResetStatus), "machine reset models a power-on reset");
            Equal(ControlReset, bus.ReadDoubleWord(Control), "cold reset restores FP_CTRL");
            CheckComparators(programmed: false, "cold reset clears all comparators");

            Console.WriteLine("ME05 FPB registers and reset checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuFPBPrivilegedAccess(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            const uint unprivilegedRead = 0x20000200, handler = 0x20000300, result = 0x20001000;
            const uint shcsr = 0xe000ed24, cfsr = 0xe000ed28, bfar = 0xe000ed38;
            const uint busFaultVector = 5, busFaultEnable = 1u << 17, preciseBusFaultWithAddress = 0x8200;
            bus.WriteDoubleWord(VectorTable, 0x20003000);
            bus.WriteDoubleWord(VectorTable + 4, ThumbCode | 1);
            bus.WriteDoubleWord(VectorTable + 4 * busFaultVector, handler | 1);
            bus.WriteDoubleWord(shcsr, busFaultEnable);
            cpu.VectorTableOffset = VectorTable;

            cpu.AssembleBlock(ThumbCode, $@"
                ldr r4, =0x{result:x}
                ldr r0, =0x{Control:x}
                ldr r2, =0x{unprivilegedRead | 1:x}
                movs r1, #1
                msr control, r1
                isb sy
                bx r2");
            cpu.AssembleBlock(unprivilegedRead, @"
                ldr r1, [r0]
                movs r1, #1
                str r1, [r4, #12]
                b .");
            cpu.AssembleBlock(handler, @"
                mrs r1, ipsr
                str r1, [r4]
                ldr r1, [sp, #24]
                str r1, [r4, #4]
                ldr r1, [r0]
                str r1, [r4, #8]
                b .");

            EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(20u));
            Equal(busFaultVector, bus.ReadDoubleWord(result), "unprivileged FP_CTRL read takes BusFault");
            Equal(preciseBusFaultWithAddress, bus.ReadDoubleWord(cfsr), "the unprivileged read raises a precise data BusFault");
            Equal(Control, bus.ReadDoubleWord(bfar), "BFAR records the FP_CTRL address");
            Equal(unprivilegedRead, bus.ReadDoubleWord(result + 4), "the stack frame identifies the unprivileged LDR");
            Equal(ControlReset, bus.ReadDoubleWord(result + 8), "the privileged handler can read the same FP_CTRL word");
            Equal(0, bus.ReadDoubleWord(result + 12), "the faulting Thread does not reach its continuation");
            Equal(ControlReset, bus.ReadDoubleWord(Control), "the external debugger can read FP_CTRL");

            Console.WriteLine("ME05 FPB privilege checks passed");
            Environment.ExitCode = 0;
        }

        private static uint ComparatorWord(uint index) => (0x81002000 + 2 * index) | (index & 1);

        private static void Equal(uint expected, uint actual, string description)
        {
            if(expected != actual)
            {
                throw new RecoverableException($"{description}, expected 0x{expected:x}, got 0x{actual:x}");
            }
        }

        private const uint Control = 0xe0002000, Remap = Control + 4, Comp0 = Control + 8, ComparatorCount = 8;
        private const uint ControlReset = 0x10000080, Key = 1u << 1, Enable = 1;
        private const uint Aircr = 0xe000ed0c, ResetStatus = 0x4007f000, RequestSoftwareReset = 0x05fa0004;
        private const uint SoftwareResetReason = 1u << 8;
        private const uint VectorTable = 0x20000000, ThumbCode = 0x20000100;
    }
}
