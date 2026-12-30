using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuCRCTests
    {
        public static void CheckYuntuCRC(this IMachine machine)
        {
            Environment.ExitCode = 1;
            CheckRegisters(machine.SystemBus);
            CheckCortexMStores(machine);
            Console.WriteLine("IPK CRC checks passed");
            Environment.ExitCode = 0;
        }

        private static void CheckRegisters(IBusController bus)
        {
            CheckResetRegisters(bus);
            bus.WriteDoubleWord(ClockControl, ClockEnable);

            Configure(bus, 1, 0);
            foreach(ushort word in new ushort[] { 0x1234, 0x5678, 0x5a5a, 0xa5a5 })
            {
                bus.WriteWord(Data, word);
            }
            Equal(bus.ReadDoubleWord(Result), 0x4bdc, "YTM32 CRC16 example");

            Configure(bus, 2, uint.MaxValue);
            foreach(var word in new uint[] { 0x12345678, 0x56781234, 0x55aa55aa, 0xa5a5a5a5 })
            {
                bus.WriteDoubleWord(Data, word);
            }
            Equal(bus.ReadDoubleWord(Result), 0x57738169, "YTM32 CRC32 example");

            Configure(bus, 0, 0);
            FeedMixedWidths(bus);
            Equal(bus.ReadDoubleWord(Result), 0xe, "CRC4");
            Configure(bus, 0x40, 0x123b);
            Equal(bus.ReadDoubleWord(Result), 4, "inverted CRC4 seed");
            FeedMixedWidths(bus);
            Equal(bus.ReadDoubleWord(Result), 2, "inverted CRC4");

            Configure(bus, 1, 0);
            FeedMixedWidths(bus);
            Equal(bus.ReadDoubleWord(Result), 0x31c3, "CRC16 with mixed transfer widths");
            Configure(bus, 0x31, 0);
            FeedMixedWidths(bus);
            Equal(bus.ReadDoubleWord(Result), 0x2189, "reflected CRC16");
            Configure(bus, 0x71, 0x24acffff);
            Equal(bus.ReadDoubleWord(Seed), 0x24acffff, "full-width CRC16 seed register");
            Equal(bus.ReadDoubleWord(Result), 0, "reflected and inverted CRC16 seed");
            FeedMixedWidths(bus);
            Equal(bus.ReadDoubleWord(Result), 0x906e, "reflected and inverted CRC16");

            Configure(bus, 2, uint.MaxValue);
            bus.WriteDoubleWord(Data, 0x31323334);
            Equal(bus.ReadDoubleWord(Result), 0xa695c4aa, "CRC32 partial accumulator");
            bus.WriteDoubleWord(Control, 0x62);
            Equal(bus.ReadDoubleWord(Result), 0xaadc569a, "reflected and inverted CRC32 read");
            Equal(bus.ReadDoubleWord(Result), 0xaadc569a, "repeated CRC32 read");
            bus.WriteDoubleWord(Control, 2);
            bus.WriteWord(Data, 0x3536);
            bus.WriteByte(Data, 0x37);
            bus.WriteWord(Data, 0x3839);
            Equal(bus.ReadDoubleWord(Result), 0x0376e6e7, "reading RESULT preserved the accumulator");

            Configure(bus, 0x72, uint.MaxValue);
            FeedMixedWidths(bus);
            Equal(bus.ReadDoubleWord(Result), CRC32CheckValue, "IEEE CRC32");
            Equal(bus.ReadWord(Result + 2), 0xcbf4, "RESULT high halfword read");
            Equal(bus.ReadByte(Result), 0x26, "RESULT low byte read");
            Equal(bus.ReadDoubleWord(Data), 0, "write-only DATA read");
            bus.WriteDoubleWord(Result, 0);
            Equal(bus.ReadDoubleWord(Result), CRC32CheckValue, "read-only RESULT write");

            bus.WriteDoubleWord(ClockControl, 0);
            Configure(bus, 0, 0);
            FeedMixedWidths(bus);
            Equal(bus.ReadDoubleWord(Result), CRC32CheckValue, "clock gate blocks writes");
            bus.WriteDoubleWord(ClockControl, ClockEnable);
            Equal(bus.ReadDoubleWord(Result), CRC32CheckValue, "state retained after reopening clock gate");
            bus.WriteDoubleWord(ClockControl, ClockEnable | SoftwareReset);
            CheckResetRegisters(bus);
            bus.WriteDoubleWord(ClockControl, ClockEnable);
            Configure(bus, 2, uint.MaxValue);
            FeedMixedWidths(bus);
            Equal(bus.ReadDoubleWord(Result), 0x0376e6e7, "CRC32 after software reset");
        }

        private static void CheckCortexMStores(IMachine machine)
        {
            const uint handler = 0x20000200, observations = 0x20000300, faultStatus = 0xe000ed28;
            const uint unread = 0xa5;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            bus.WriteDoubleWord(ClockControl, ClockEnable);
            Configure(bus, 0x72, uint.MaxValue);
            bus.WriteDoubleWord(ClockControl, 0);
            bus.WriteDoubleWord(VectorTable, 0x20003000);
            bus.WriteDoubleWord(VectorTable + 4, ThumbCode | 1);
            bus.WriteDoubleWord(VectorTable + 12, handler | 1);
            bus.WriteDoubleWord(observations, 0);
            cpu.AssembleBlock(ThumbCode, $@"
ldr r0, ={Data}
ldr r2, ={observations}
movs r1, #{unread}
ldr.n r1, [r0, #4]
str r1, [r2, #4]
movs r1, #0x37
strb.n r1, [r0]
ldr r2, ={ClockControl}
movs r1, #{ClockEnable}
str r1, [r2]
movw r1, #0x3334
movt r1, #0x3132
str r1, [r0]
movw r1, #0x3536
strh r1, [r0]
movs r1, #0x37
strb r1, [r0]
movw r1, #0x3839
strh r1, [r0]
ldr r1, [r0, #4]
b .
");
            cpu.AssembleBlock(handler, $@"
ldr r0, ={observations}
ldr r1, [r0]
adds r1, #1
str r1, [r0]
lsls r1, r1, #4
adds r0, r0, r1
mrs r1, ipsr
str r1, [r0]
ldr r2, ={faultStatus}
ldr r1, [r2, #16]
str r1, [r0, #8]
ldr r1, [r2]
str r1, [r0, #4]
str r1, [r2]
ldr r1, [sp, #24]
adds r1, #2
str r1, [sp, #24]
bx lr");
            cpu.VectorTableOffset = VectorTable;
            cpu.IsHalted = false;
            EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(100));

            Equal(bus.ReadDoubleWord(observations), 2, "a load and a byte store to CRC0 with IPC101 closed both fault");
            CheckFault(observations + 16, Result, "load from CRC0.RESULT");
            CheckFault(observations + 32, Data, "byte store to CRC0.DATA");
            Equal(bus.ReadDoubleWord(observations + 4), unread, "the faulting load leaves its destination register unchanged");
            Equal(bus.ReadDoubleWord(ClockControl), ClockEnable, "the guest reopens the CRC0 bus clock");
            Equal(cpu.GetRegister(1).RawValue, CRC32CheckValue,
                "the faulting store leaves the accumulator unchanged and mixed-width stores succeed after reopening");

            void CheckFault(ulong record, ulong address, string operation)
            {
                Equal(bus.ReadDoubleWord(record), 3, $"{operation} raises HardFault");
                Equal(bus.ReadDoubleWord(record + 4) & 0xff00, 0x8200, $"{operation} causes a precise BusFault");
                Equal(bus.ReadDoubleWord(record + 8), address, $"BFAR identifies the address for {operation}");
            }
        }

        private static void CheckResetRegisters(IBusController bus)
        {
            Equal(bus.ReadDoubleWord(Control), 0, "CONTROL reset value");
            Equal(bus.ReadDoubleWord(Seed), 0, "SEED reset value");
            Equal(bus.ReadDoubleWord(Data), 0, "DATA reset value");
            Equal(bus.ReadDoubleWord(Result), 0, "RESULT reset value");
        }

        private static void Configure(IBusController bus, uint control, uint seed)
        {
            bus.WriteDoubleWord(Control, control);
            bus.WriteDoubleWord(Seed, seed);
        }

        private static void FeedMixedWidths(IBusController bus)
        {
            bus.WriteDoubleWord(Data, 0x31323334);
            bus.WriteWord(Data, 0x3536);
            bus.WriteByte(Data, 0x37);
            bus.WriteWord(Data, 0x3839);
        }

        private static void Equal(ulong actual, ulong expected, string operation)
        {
            if(actual != expected)
            {
                throw new RecoverableException($"{operation}: expected 0x{expected:x}, got 0x{actual:x}");
            }
        }

        private const ulong Control = 0x40065000, Seed = Control + 4, Data = Control + 8, Result = Control + 12;
        private const ulong ClockControl = 0x4007d194;
        private const uint ClockEnable = 1, SoftwareReset = 2;
        private const uint CRC32CheckValue = 0xcbf43926;
        private const uint VectorTable = 0x20000000, ThumbCode = 0x20000100;
    }
}
