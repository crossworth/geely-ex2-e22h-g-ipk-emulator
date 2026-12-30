using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuDebugInterruptMaskTests
    {
        public static void CheckYuntuDebugInterruptMask(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            bus.WriteDoubleWord(VectorTable, InitialStack);
            bus.WriteDoubleWord(VectorTable + 4, BootCode | 1);
            cpu.VectorTableOffset = VectorTable;

            cpu.AssembleBlock(BootCode, $@"
                ldr r1, =0x{Result:x}
                movs r0, #{ThreadMarker}
                b .");
            cpu.AssembleBlock(StepCode, "str r0, [r1]\nb.n .");
            InstallHandler(NmiVector, 4);
            InstallHandler(ExternalVector, 8);
            InstallHandler(SysTickVector, 12);
            InstallHandler(PendSvVector, 16);
            RunSlice();

            bus.WriteDoubleWord(DHCSR, DebugKey | DebugEnable | HaltRequest);
            Equal(Halted, bus.ReadDoubleWord(DHCSR) & Halted, "the debugger halts Thread mode before setting C_MASKINTS");
            Equal(0, bus.ReadDoubleWord(ICSR) & InterruptPreempt, "no exception is waiting on debug exit");
            cpu.PC = StepCode | 1;
            bus.WriteDoubleWord(SystemHandlerPriority3, LowerSystemHandlerPriorities);
            bus.WriteDoubleWord(InterruptPending, ExternalBit);
            Equal(ExternalPending, bus.ReadDoubleWord(ICSR) & (ExternalPending | InterruptPreempt | PendingVectorMask),
                "a disabled request cannot preempt on debug exit");
            bus.WriteDoubleWord(InterruptEnable, ExternalBit);
            Equal(InterruptPreempt, bus.ReadDoubleWord(ICSR) & InterruptPreempt, "enabling the pending IRQ permits preemption");
            bus.WriteDoubleWord(ICSR, AllSystemPending);
            Equal(ExternalVector, PendingVector(), "the highest priority pending interrupt is eligible before masking");

            bus.WriteDoubleWord(DHCSR, DebugKey | DebugEnable | HaltRequest | MaskInterrupts);
            Equal(Halted | MaskInterrupts, bus.ReadDoubleWord(DHCSR) & (Halted | MaskInterrupts),
                "the debugger sets C_MASKINTS while halted");
            Equal(0, bus.ReadDoubleWord(ICSR) & InterruptPreempt, "C_MASKINTS blocks the pending interrupts on debug exit");
            CheckMaskedPending();

            bus.WriteDoubleWord(DHCSR, DebugKey | DebugEnable | StepRequest | MaskInterrupts);
            RunSlice();
            Equal(Halted | MaskInterrupts, bus.ReadDoubleWord(DHCSR) & (Halted | MaskInterrupts),
                "the masked single-step returns to Debug state");
            Equal(StepCode + 2, (uint)cpu.PC.RawValue, "the single-step executes the Thread store");
            Equal(ThreadMarker, bus.ReadDoubleWord(Result), "the Thread store runs with maskable interrupts pending");
            CheckMaskedPending();

            bus.WriteDoubleWord(ICSR, NmiPendingSet);
            Equal(NmiVector, PendingVector(), "NMI stays eligible while C_MASKINTS is set");
            Equal(InterruptPreempt, bus.ReadDoubleWord(ICSR) & InterruptPreempt, "NMI will preempt even with C_MASKINTS");
            bus.WriteDoubleWord(DHCSR, DebugKey | DebugEnable | MaskInterrupts);
            RunSlice();
            Equal(MaskInterrupts, bus.ReadDoubleWord(DHCSR) & (Halted | MaskInterrupts),
                "continuous execution retains C_MASKINTS");
            Equal(NmiVector, bus.ReadDoubleWord(Result + 4), "NMI runs and records its exception number");
            Equal(StepCode + 2, (uint)cpu.PC.RawValue, "NMI returns to the Thread loop");
            CheckMaskedPending();
            Equal(0, bus.ReadDoubleWord(Result + 8), "the masked external handler has not executed");
            Equal(0, bus.ReadDoubleWord(Result + 12), "the masked SysTick handler has not executed");
            Equal(0, bus.ReadDoubleWord(Result + 16), "the masked PendSV handler has not executed");

            bus.WriteDoubleWord(DHCSR, DebugKey | DebugEnable | HaltRequest | MaskInterrupts);
            bus.WriteDoubleWord(DHCSR, DebugKey | DebugEnable | HaltRequest);
            Equal(Halted, bus.ReadDoubleWord(DHCSR) & (Halted | MaskInterrupts),
                "the debugger clears C_MASKINTS while halted");
            Equal(ExternalVector, PendingVector(), "clearing C_MASKINTS restores interrupt eligibility");
            Equal(InterruptPreempt, bus.ReadDoubleWord(ICSR) & InterruptPreempt, "unmasking restores preemption on debug exit");
            bus.WriteDoubleWord(DHCSR, DebugKey | DebugEnable);
            RunSlice();
            Equal(ExternalVector, bus.ReadDoubleWord(Result + 8), "the latched external interrupt is delivered");
            Equal(SysTickVector, bus.ReadDoubleWord(Result + 12), "the latched SysTick is delivered");
            Equal(PendSvVector, bus.ReadDoubleWord(Result + 16), "the latched PendSV is delivered");
            Equal(0, bus.ReadDoubleWord(ICSR) & (AllSystemPending | ExternalPending | PendingVectorMask),
                "handler entry clears each pending latch");

            Console.WriteLine("ME05 C_MASKINTS checks passed");
            Environment.ExitCode = 0;

            void InstallHandler(uint vector, uint resultOffset)
            {
                var handler = HandlerBase + vector * 16;
                bus.WriteDoubleWord(VectorTable + vector * 4, handler | 1);
                cpu.AssembleBlock(handler, $"mrs r0, ipsr\nstr r0, [r1, #{resultOffset}]\nbx lr");
            }

            uint PendingVector() => (bus.ReadDoubleWord(ICSR) & PendingVectorMask) >> 12;

            void CheckMaskedPending()
            {
                Equal(AllSystemPending | ExternalPending,
                    bus.ReadDoubleWord(ICSR) & (AllSystemPending | ExternalPending | PendingVectorMask),
                    "ICSR preserves the pending latches without advertising a masked exception");
                Equal(ExternalBit, bus.ReadDoubleWord(InterruptPending) & ExternalBit, "the external pending bit remains latched");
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

        private const uint VectorTable = 0x20000000, BootCode = 0x20000100, StepCode = 0x20000200, HandlerBase = 0x20000300;
        private const uint InitialStack = 0x20003000, Result = 0x20001000, ThreadMarker = 0x35;
        private const uint DHCSR = 0xe000edf0, ICSR = 0xe000ed04, SystemHandlerPriority3 = 0xe000ed20;
        private const uint LowerSystemHandlerPriorities = 0x80800000;
        private const uint InterruptEnable = 0xe000e100, InterruptPending = 0xe000e200;
        private const uint DebugKey = 0xa05f0000, DebugEnable = 1, HaltRequest = 1u << 1, StepRequest = 1u << 2;
        private const uint MaskInterrupts = 1u << 3, Halted = 1u << 17;
        private const uint NmiVector = 2, PendSvVector = 14, SysTickVector = 15, ExternalVector = 21;
        private const uint ExternalBit = 1u << ((int)ExternalVector - 16), ExternalPending = 1u << 22;
        private const uint NmiPendingSet = 1u << 31, AllSystemPending = (1u << 28) | (1u << 26);
        private const uint PendingVectorMask = 0x1ffu << 12, InterruptPreempt = 1u << 23;
    }
}
