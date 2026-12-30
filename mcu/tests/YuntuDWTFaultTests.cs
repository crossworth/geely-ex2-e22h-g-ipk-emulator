using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuDWTFaultTests
    {
        public static void CheckYuntuDWTFaultedDataAccess(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            bus.WriteDoubleWord(VectorTable, 0x20006000);
            bus.WriteDoubleWord(VectorTable + 4, ThumbCode | 1);
            bus.WriteDoubleWord(VectorTable + 0x10, MemManageHandler | 1);
            cpu.VectorTableOffset = VectorTable;

            cpu.AssembleBlock(ThumbCode, $@"
                ldr r4, =0x{Result:x}
                ldr r0, =0xe000ed90
                movs r1, #15
                str r1, [r0, #8]
                ldr r1, =0x{ProtectedWord | 5:x}
                str r1, [r0, #12]
                ldr r1, =0x{ProtectedWord | 1:x}
                str r1, [r0, #16]
                movs r1, #0xff
                str r1, [r0, #48]
                ldr r2, =0xe000ed24
                ldr r1, =0x10000
                str r1, [r2]
                movs r1, #5
                str r1, [r0, #4]
                dsb sy
                isb sy

                ldr r2, =0x{ProtectedWord:x}
                ldr r1, =0x{WrittenValue:x}
                str r1, [r2]

                ldr r0, =0x{Function2:x}
                ldr r1, [r0]
                str r1, [r4, #24]
                ldr r1, [r0, #16]
                str r1, [r4, #28]
            done:
                b done");

            cpu.AssembleBlock(MemManageHandler, $@"
                mrs r0, ipsr
                str r0, [r4]
                ldr r0, =0xe000ed28
                ldr r3, [r0]
                str r3, [r4, #4]
                ldr r3, [r0, #12]
                str r3, [r4, #8]
                ldr r3, [r2]
                str r3, [r4, #12]
                ldr r0, =0x{Function2:x}
                ldr r3, [r0]
                str r3, [r4, #16]
                ldr r3, [r0, #16]
                str r3, [r4, #20]

                ldr r0, =0xe000eda0
                movs r3, #0
                str r3, [r0]
                dsb sy
                isb sy
                bx lr");

            bus.WriteDoubleWord(0xe000edfc, 1u << 24);
            bus.WriteDoubleWord(Function2 - 8, ProtectedWord);
            bus.WriteDoubleWord(Function3 - 8, WrittenValue);
            bus.WriteDoubleWord(Function2, DataAddressWrite);
            bus.WriteDoubleWord(Function3, LinkedDataValue);

            // A host write to the same address with the same value is outside the CPU's DWT.
            bus.WriteDoubleWord(ProtectedWord, WrittenValue);
            Equal(Function2ID | DataAddressWrite, bus.ReadDoubleWord(Function2), "host write leaves address MATCHED clear");
            Equal(Function3ID | LinkedDataValue, bus.ReadDoubleWord(Function3), "host write leaves linked value MATCHED clear");
            bus.WriteDoubleWord(ProtectedWord, InitialValue);

            // The handler disables the region and returns to retry the original STR.
            EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(1000));
            Equal(4, bus.ReadDoubleWord(Result), "the denied STR takes MemManage");
            Equal(0x82, bus.ReadDoubleWord(Result + 4), "CFSR records a data access violation and valid MMFAR");
            Equal(ProtectedWord, bus.ReadDoubleWord(Result + 8), "MMFAR records the protected word");
            Equal(InitialValue, bus.ReadDoubleWord(Result + 12), "the denied STR leaves memory unchanged");
            Equal(Function2ID | DataAddressWrite, bus.ReadDoubleWord(Result + 16), "the denied STR leaves address MATCHED clear");
            Equal(Function3ID | LinkedDataValue, bus.ReadDoubleWord(Result + 20), "the denied STR leaves linked value MATCHED clear");
            Equal(Function2ID | DataAddressWrite | Matched, bus.ReadDoubleWord(Result + 24), "the retried STR matches the address");
            Equal(Function3ID | LinkedDataValue | Matched, bus.ReadDoubleWord(Result + 28), "the retried STR matches the linked value");
            Equal(WrittenValue, bus.ReadDoubleWord(ProtectedWord), "the retried STR updates memory");

            Console.WriteLine("ME05 DWT faults and host access checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuDWTPartialDataAccess(this IMachine machine, bool busFault)
            => CheckPartialDataAccess(machine, busFault, haltOnFirstAccess: false);

        public static void CheckYuntuDWTPartialDataHalt(this IMachine machine)
            => CheckPartialDataAccess(machine, busFault: false, haltOnFirstAccess: true);

        private static void CheckPartialDataAccess(IMachine machine, bool busFault, bool haltOnFirstAccess)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var vector = busFault ? 5u : 4u;
            var initialSecondValue = busFault ? 0u : InitialValue;
            bus.WriteDoubleWord(VectorTable, 0x20006000);
            bus.WriteDoubleWord(VectorTable + 4, ThumbCode | 1);
            bus.WriteDoubleWord(VectorTable + 4 * vector, MemManageHandler | 1);
            bus.WriteDoubleWord(FirstWord, InitialValue);
            bus.WriteDoubleWord(ProtectedWord, initialSecondValue);
            cpu.VectorTableOffset = VectorTable;

            var protection = busFault ? string.Empty : $@"
                ldr r0, =0xe000ed90
                movs r1, #15
                str r1, [r0, #8]
                ldr r1, =0x{ProtectedWord | 5:x}
                str r1, [r0, #12]
                ldr r1, =0x{ProtectedWord | 1:x}
                str r1, [r0, #16]
                movs r1, #0xff
                str r1, [r0, #48]
                movs r1, #5
                str r1, [r0, #4]
                dsb sy
                isb sy";
            cpu.AssembleBlock(ThumbCode, $@"
                ldr r4, =0x{Result:x}
                ldr r0, =0xe000ed24
                ldr r1, ={1u << (busFault ? 17 : 16)}
                str r1, [r0]
                {protection}
                ldr r0, =0x{WrittenValue:x}
                ldr r1, =0x{SecondWrittenValue:x}
                ldr r2, =0x{FirstWord:x}
                ldr r3, =0x{TransferPC | 1:x}
                bx r3");

            var transfer = busFault ? "ldmia r2!, {r0, r1}" : "stmia r2!, {r0, r1}";
            cpu.AssembleBlock(TransferPC, $@"
                {transfer}
                movs r0, #1
                str r0, [r4, #28]
                b .");

            cpu.AssembleBlock(MemManageHandler, $@"
                mrs r0, ipsr
                str r0, [r4]
                ldr r0, =0xe000ed28
                ldr r1, [r0]
                str r1, [r4, #4]
                ldr r1, [r0, #{(busFault ? 16 : 12)}]
                str r1, [r4, #8]
                ldr r1, [sp, #24]
                str r1, [r4, #12]
                dsb sy
                ldr r0, =0x{Function1:x}
                ldr r1, [r0]
                str r1, [r4, #16]
                ldr r1, [r0, #16]
                str r1, [r4, #20]
                ldr r1, [r0, #32]
                str r1, [r4, #24]
                b .");

            var addressMatch = busFault ? DataAddressRead : DataAddressWrite;
            var firstMatch = addressMatch | (haltOnFirstAccess ? DebugEvent : 0);
            bus.WriteDoubleWord(0xe000edfc, 1u << 24);
            bus.WriteDoubleWord(Function1 - 8, FirstWord);
            bus.WriteDoubleWord(Function2 - 8, ProtectedWord);
            bus.WriteDoubleWord(Function3 - 8, busFault ? initialSecondValue : SecondWrittenValue);
            bus.WriteDoubleWord(Function1, firstMatch);
            bus.WriteDoubleWord(Function2, addressMatch);
            bus.WriteDoubleWord(Function3, LinkedDataValue);

            if(haltOnFirstAccess)
            {
                bus.WriteDoubleWord(DHCSR, DebugKey | DebugEnable);
            }

            if(busFault)
            {
                bus.WriteDoubleWord(EccClock, 1);
                bus.WriteDoubleWord(UpperInjectAddress, ProtectedWord);
                bus.WriteDoubleWord(UpperDataBits, 3);
                bus.WriteDoubleWord(EccChannelEnable, 2);
                bus.WriteDoubleWord(EccGlobalEnable, 1);
            }

            var emulation = EmulationManager.Instance.CurrentEmulation;
            var runSlice = TimeInterval.FromMicroseconds(100u);
            emulation.RunFor(runSlice);

            if(haltOnFirstAccess)
            {
                Equal(HaltRequest | Halted, bus.ReadDoubleWord(DHCSR) & (HaltRequest | Halted), "the DWT enters Debug state");
                Equal(DwtTrap, bus.ReadDoubleWord(DFSR), "the completed store sets DFSR.DWTTRAP");
                Equal(vector, bus.ReadDoubleWord(ICSR) & 0x1ff, "the MemManage exception is active at the halt");
                Equal(MemManageHandler, (uint)cpu.PC.RawValue, "the halt preserves the MemManage handler entry PC");
                Equal(0, bus.ReadDoubleWord(Result), "the fault handler has yet to execute");
                bus.WriteDoubleWord(DHCSR, DebugKey | DebugEnable);
                emulation.RunFor(runSlice);
                Equal(0, bus.ReadDoubleWord(DHCSR) & Halted, "a keyed resume lets the fault handler proceed");
            }

            Equal(vector, bus.ReadDoubleWord(Result), "the second access enters its fault handler");
            Equal(busFault ? 0x8200u : 0x82u, bus.ReadDoubleWord(Result + 4), "CFSR records a precise data fault");
            Equal(ProtectedWord, bus.ReadDoubleWord(Result + 8), "the fault address identifies the second access");
            Equal(TransferPC, bus.ReadDoubleWord(Result + 12), "the fault frame identifies the multi-access instruction");
            Equal(Function1ID | firstMatch | Matched, bus.ReadDoubleWord(Result + 16), "the completed first access sets MATCHED");
            if(busFault)
            {
                // Arm specifies no load value match on BusFault and leaves address matching UNKNOWN.
                bus.WriteDoubleWord(EccChannelEnable, 0);
            }
            else
            {
                Equal(Function2ID | addressMatch, bus.ReadDoubleWord(Result + 20), "the MPU-denied access does not match its address");
                Equal(WrittenValue, bus.ReadDoubleWord(FirstWord), "the first store commits before the second access fails");
            }
            Equal(Function3ID | LinkedDataValue, bus.ReadDoubleWord(Result + 24), "the failed access does not match its linked value");
            Equal(0, bus.ReadDoubleWord(Result + 28), "the instruction following the fault has not executed");
            Equal(initialSecondValue, bus.ReadDoubleWord(ProtectedWord), "the second word retains its initial value");

            Console.WriteLine(haltOnFirstAccess ? "ME05 DWT partial data halt checks passed" : "ME05 DWT partial data access checks passed");
            Environment.ExitCode = 0;
        }

        private static void Equal(uint expected, uint actual, string description)
        {
            if(expected != actual)
            {
                throw new RecoverableException($"{description}, expected 0x{expected:x}, got 0x{actual:x}");
            }
        }

        private const uint VectorTable = 0x20000000, ThumbCode = 0x20000100, MemManageHandler = 0x20000300;
        private const uint TransferPC = 0x20000200, Result = 0x20001000, ProtectedWord = 0x20002000, FirstWord = ProtectedWord - 4;
        private const uint InitialValue = 0x11223344, WrittenValue = 0xa1b2c3d4, SecondWrittenValue = 0x55667788;
        private const uint Function1 = 0xe0001038, Function2 = 0xe0001048, Function3 = 0xe0001058;
        private const uint Function1ID = 0xd0000000, Function2ID = 0x50000000, Function3ID = 0xf0000000, Matched = 1u << 24;
        private const uint Word = 2u << 10, DataAddressWrite = Word | 5, DataAddressRead = Word | 6, LinkedDataValue = Word | 11;
        private const uint EccClock = 0x4007d000 + 114 * 4, EccGlobalEnable = 0x40072000, EccChannelEnable = 0x40072004;
        private const uint UpperInjectAddress = 0x40072020, UpperDataBits = 0x40072028;
        private const uint DHCSR = 0xe000edf0, DFSR = 0xe000ed30, ICSR = 0xe000ed04;
        private const uint DebugKey = 0xa05f0000, DebugEnable = 1, HaltRequest = 1u << 1, Halted = 1u << 17;
        private const uint DebugEvent = 1u << 4, DwtTrap = 1u << 2;
    }
}
