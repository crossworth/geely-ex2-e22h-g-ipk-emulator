using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.IRQControllers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuExceptionEventTests
    {
        public static void CheckYuntuExceptionEntryEvent(this IMachine machine, bool tailChain)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var nvic = (NVIC)machine["sysbus.nvic"];
            bus.WriteDoubleWord(VectorTable, InitialSP);
            bus.WriteDoubleWord(VectorTable + 4, ThreadCode | 1);
            bus.WriteDoubleWord(VectorTable + 4 * SvcVector, SvcHandler | 1);
            bus.WriteDoubleWord(VectorTable + 4 * PendSvVector, PendSvHandler | 1);
            bus.WriteDoubleWord(SCR, 0);
            Equal(0, bus.ReadDoubleWord(SCR) & SevOnPend, "SEVONPEND is clear");
            cpu.VectorTableOffset = VectorTable;

            cpu.AssembleBlock(ThreadCode, $@"
                ldr r4, =0x{Result:x}
                movs r0, #{ThreadValue}
                sev
                wfe
                svc #0
                str r0, [r4, #12]
                b.n .");

            const string ObserveEntryEvent = @"
                wfe
                str r0, [r4, #4]
                wfe
                str r0, [r4, #8]
                b.n .";
            if(tailChain)
            {
                bus.WriteDoubleWord(SHPR2, 0x40000000);
                bus.WriteDoubleWord(SHPR3, 0x00e00000);
                cpu.AssembleBlock(SvcHandler, $@"
                    wfe
                    str r0, [r4]
                    ldr r1, =0x{ICSR:x}
                    ldr r2, =0x{PendSvSet:x}
                    str r2, [r1]
                    movs r0, #{HandlerValue}
                    bx lr");
                cpu.AssembleBlock(PendSvHandler, ObserveEntryEvent);
            }
            else
            {
                cpu.AssembleBlock(SvcHandler, ObserveEntryEvent);
            }

            RunSlice();
            // The sleep signal is published when the core next observes the waiting state.
            RunSlice();
            Equal(tailChain ? PendSvVector : SvcVector, bus.ReadDoubleWord(ICSR) & ActiveVectorMask,
                "the expected exception is active");
            if(tailChain)
            {
                Equal(ThreadValue, bus.ReadDoubleWord(Result), "SVC consumed its own event before pending PendSV");
            }
            Equal(tailChain ? HandlerValue : ThreadValue, bus.ReadDoubleWord(Result + 4),
                "the first WFE consumes the event from exception entry");
            Equal(0, bus.ReadDoubleWord(Result + 8), "the second WFE stops before its store");
            Equal(1, nvic.InSleep.IsSet ? 1u : 0u, "the core is sleeping after the second WFE");
            Equal(0, bus.ReadDoubleWord(Result + 12), "Thread execution has not resumed");
            Equal(FrameBase, (uint)cpu.SP.RawValue, "the original exception frame remains stacked");
            Equal(ThreadValue, bus.ReadDoubleWord(FrameBase), "the frame still contains the interrupted R0");

            Console.WriteLine("Cortex-M33 exception entry event checks passed");
            Environment.ExitCode = 0;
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

        private const uint VectorTable = 0x20000000, ThreadCode = 0x20000100, SvcHandler = 0x20000200, PendSvHandler = 0x20000300;
        private const uint Result = 0x20001000, InitialSP = 0x20003000, FrameBase = InitialSP - 32;
        private const uint ThreadValue = 0x31, HandlerValue = 0x42, SvcVector = 11, PendSvVector = 14;
        private const uint ICSR = 0xe000ed04, SCR = 0xe000ed10, SHPR2 = 0xe000ed1c, SHPR3 = 0xe000ed20;
        private const uint SevOnPend = 1u << 4, PendSvSet = 1u << 28, ActiveVectorMask = 0x1ff;
    }
}
