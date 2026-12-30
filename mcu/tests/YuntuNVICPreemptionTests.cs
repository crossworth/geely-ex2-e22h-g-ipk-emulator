using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuNVICPreemptionTests
    {
        public static void CheckYuntuNVICHandlerPreemption(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint vectors = 0x20000000, thread = 0x20000400, irq0Handler = 0x20000500, irq1Handler = 0x20000600;
            const uint resume = 0x20000700, result = 0x20001000, stack = 0x20003000;
            const uint aircr = 0xe000ed0c, icsr = 0xe000ed04, dhcsr = 0xe000edf0;
            const uint enable = 0xe000e100, pending = 0xe000e200, clearPending = 0xe000e280, priorities = 0xe000e400;
            const uint debugKey = 0xa05f0000, debugEnable = 1, halt = 2, halted = 1u << 17;
            const uint isrPreempt = 1u << 23, activeMask = 0x1ff, pendingMask = 0x1ffu << 12;
            const uint irq0Vector = 16, irq1Vector = 17;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            bus.WriteDoubleWord(vectors, stack);
            bus.WriteDoubleWord(vectors + 4, thread | 1);
            bus.WriteDoubleWord(vectors + irq0Vector * 4, irq0Handler | 1);
            bus.WriteDoubleWord(vectors + irq1Vector * 4, irq1Handler | 1);
            cpu.VectorTableOffset = vectors;
            cpu.AssembleBlock(thread, "b .");
            cpu.AssembleBlock(irq0Handler, $@"
                ldr r1, =0x{result:x}
                mrs r0, ipsr
                str r0, [r1]
                b .");
            cpu.AssembleBlock(resume, "mrs r0, ipsr\nstr r0, [r1, #4]\nbx lr");
            // The stacked return PC identifies the exact instruction interrupted in IRQ0.
            cpu.AssembleBlock(irq1Handler, @"
                mrs r0, ipsr
                str r0, [r1, #8]
                ldr r0, [sp, #24]
                str r0, [r1, #12]
                bx lr");
            RunSlice();

            // PRIGROUP=5 leaves bit 5 as the subpriority of the three implemented priority bits.
            bus.WriteDoubleWord(aircr, 0x05fa0500);
            bus.WriteDoubleWord(priorities, 0x8060);
            bus.WriteDoubleWord(enable, 3);
            bus.WriteDoubleWord(pending, 1);
            RunSlice();
            Equal(irq0Vector, bus.ReadDoubleWord(result), "IRQ0 entered");
            bus.WriteDoubleWord(dhcsr, debugKey | debugEnable | halt);
            Equal(halted, bus.ReadDoubleWord(dhcsr) & halted, "the debugger halted IRQ0");
            cpu.PC = resume | 1;
            bus.WriteDoubleWord(pending, 1);
            Equal(irq0Vector | (irq0Vector << 12), bus.ReadDoubleWord(icsr) & (activeMask | pendingMask | isrPreempt),
                "a second IRQ0 is pending but cannot preempt itself");
            bus.WriteDoubleWord(clearPending, 1);
            bus.WriteDoubleWord(pending, 2);
            CheckPreemption(0, "lower group priority cannot preempt IRQ0");
            bus.WriteByte(priorities + 1, 0x40);
            CheckPreemption(0, "higher subpriority in the same group cannot preempt IRQ0");
            bus.WriteByte(priorities + 1, 0x20);
            CheckPreemption(isrPreempt, "higher group priority can preempt IRQ0");

            bus.WriteDoubleWord(dhcsr, debugKey | debugEnable);
            RunSlice();
            Equal(irq1Vector, bus.ReadDoubleWord(result + 8), "IRQ1 entered");
            Equal(resume, bus.ReadDoubleWord(result + 12), "IRQ1 ran before the first resumed IRQ0 instruction");
            Equal(irq0Vector, bus.ReadDoubleWord(result + 4), "IRQ0 resumed after IRQ1 returned");
            Equal(0, bus.ReadDoubleWord(icsr) & activeMask, "both handlers returned to Thread mode");
            Equal(0, bus.ReadDoubleWord(pending) & 3, "neither IRQ remains pending");
            Console.WriteLine("ME05 handler preemption checks passed");
            Environment.ExitCode = 0;

            void CheckPreemption(uint expected, string description)
            {
                Equal(2, bus.ReadDoubleWord(pending) & 3, "IRQ1 remains pending while halted");
                Equal(irq0Vector | (irq1Vector << 12) | expected,
                    bus.ReadDoubleWord(icsr) & (activeMask | pendingMask | isrPreempt), description);
            }

            static void RunSlice() => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(20u));

            static void Equal(uint expected, uint actual, string description)
            {
                if(actual != expected)
                {
                    throw new RecoverableException($"{description}, expected 0x{expected:x}, got 0x{actual:x}");
                }
            }
        }
    }
}
