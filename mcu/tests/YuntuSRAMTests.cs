using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuSRAMTests
    {
        public static void CheckYuntuSRAM(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            cpu.IsHalted = true;
            bus.WriteDoubleWord(VectorTable, 0x20003000);
            bus.WriteDoubleWord(VectorTable + 4, ThumbCode | 1);
            bus.WriteDoubleWord(0x20000800, 0x4770202a);
            // The second routine's MOVW crosses a TLib page at 0x20000c00.
            bus.WriteWord(0x20000bfe, 0xf240);
            bus.WriteDoubleWord(0x20000c00, 0x47700001);
            cpu.AssembleBlock(ThumbCode, @"
ldr r4, =0x20000800
ldr r5, =0x20000700
adds r6, r4, #1
blx r6
str r0, [r5, #0]
movs r0, #19
strb r0, [r4]
dsb sy
isb sy
blx r6
str r0, [r5, #4]
ldr r0, =0x2039
strh r0, [r4]
dsb sy
isb sy
blx r6
str r0, [r5, #8]
ldr r0, =0x47702055
str r0, [r4]
dsb sy
isb sy
blx r6
str r0, [r5, #12]
ldr r4, =0x20000bfe
adds r6, r4, #1
blx r6
str r0, [r5, #16]
movs r0, #63
strh r0, [r4, #2]
dsb sy
isb sy
blx r6
str r0, [r5, #20]
ldr r4, =0x20000800
adds r6, r4, #1
wait_for_host:
ldr r0, [r5, #28]
cmp r0, #0
beq wait_for_host
blx r6
str r0, [r5, #24]
done:
b done
");
            cpu.VectorTableOffset = VectorTable;
            cpu.IsHalted = false;
            EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMilliseconds(1u));

            for(var i = 0; i < ExpectedResults.Length; i++)
            {
                var result = bus.ReadDoubleWord(ResultAddress + (uint)(4 * i));
                if(result != ExpectedResults[i])
                {
                    throw new RecoverableException($"SRAM code execution result {i}: expected {ExpectedResults[i]}, got {result}");
                }
            }

            bus.WriteWord(0x20000800, 0x2062);
            bus.WriteDoubleWord(ResultAddress + 28, 1);
            EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(100u));
            var hostPatchedResult = bus.ReadDoubleWord(ResultAddress + 24);
            if(hostPatchedResult != 0x62)
            {
                throw new RecoverableException($"SRAM host write left stale translated code: got {hostPatchedResult}");
            }
            Console.WriteLine("SRAM code changes executed");
            Environment.ExitCode = 0;
        }

        private const uint VectorTable = 0x20000000, ThumbCode = 0x20000100, ResultAddress = 0x20000700;
        private static readonly uint[] ExpectedResults = { 42, 19, 57, 85, 1, 63 };
    }
}
