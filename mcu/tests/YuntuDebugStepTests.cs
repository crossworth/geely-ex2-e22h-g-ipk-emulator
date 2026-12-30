using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.IRQControllers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuDebugStepTests
    {
        public static void CheckYuntuDebugSingleStep(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var nvic = (NVIC)machine["sysbus.nvic"];
            bus.WriteDoubleWord(VectorTable, 0x20003000);
            bus.WriteDoubleWord(VectorTable + 4, ThreadCode | 1);
            cpu.VectorTableOffset = VectorTable;

            cpu.AssembleBlock(ThreadCode, $@"
                cpsid i
                ldr r4, =0x{Result:x}
                movs r0, #0
                movs r1, #0
                ldr r2, =0x{WaitLoop | 1:x}
                bx r2");
            cpu.AssembleBlock(WaitLoop, "b.n .");
            cpu.AssembleBlock(StepCode, @"
                movs r0, #1
                movw r1, #0x1234
                wfi
                wfe
                sev
                wfe
                wfe
                str r0, [r4]
                b.n .");

            RunSlice();
            Equal(WaitLoop, (uint)cpu.PC.RawValue, "guest reaches the wait loop");
            bus.WriteDoubleWord(DHCSR, DebugKey | DebugEnable | HaltRequest);
            Equal(DebugStopped, bus.ReadDoubleWord(DHCSR) & DebugStopped, "keyed halt enters Debug state");
            Equal(HaltedEvent, bus.ReadDoubleWord(DFSR), "keyed halt records DFSR.HALTED");
            cpu.PC = StepCode | 1;

            Step(StepCode + 2, "16-bit MOVS");
            Equal(1, (uint)cpu.GetRegister(0).RawValue, "MOVS executes before stopping");
            Equal(0, (uint)cpu.GetRegister(1).RawValue, "the following MOVW does not execute yet");

            Step(StepCode + 6, "32-bit MOVW");
            Equal(0x1234, (uint)cpu.GetRegister(1).RawValue, "MOVW executes before stopping");

            Step(StepCode + 8, "WFI");
            Equal(0, bus.ReadDoubleWord(DHCSR) & Sleeping, "the chosen WFI step behavior does not enter sleep");
            Equal(0, nvic.InSleep.IsSet ? 1u : 0, "stepping WFI leaves the processor sleep signal clear");

            Step(StepCode + 10, "WFE without an event");
            Equal(0, nvic.InSleep.IsSet ? 1u : 0, "a WFE step without an event leaves the processor awake");
            Step(StepCode + 12, "SEV");
            Step(StepCode + 14, "WFE with a latched event");
            Equal(0, nvic.InSleep.IsSet ? 1u : 0, "a WFE step with an event leaves the processor awake");
            Equal(0, bus.ReadDoubleWord(Result), "the wait instructions do not execute the following store");

            bus.WriteDoubleWord(DFSR, HaltedEvent);
            bus.WriteDoubleWord(DHCSR, DebugKey | DebugEnable);
            RunSlice();
            // The native sleep notification is emitted on the next attempt to execute.
            RunSlice();
            Equal(0, bus.ReadDoubleWord(Result), "the unstepped WFE waits because the stepped WFE consumed SEV");
            Equal(1, nvic.InSleep.IsSet ? 1u : 0, "ordinary WFE enters sleep");
            Equal(DebugEnable, bus.ReadDoubleWord(DHCSR) & (DebugStopped | StepRequest), "normal resume clears step and halt controls");
            Equal(0, bus.ReadDoubleWord(DFSR), "normal resume does not report another halt event");

            bus.WriteDoubleWord(DHCSR, DebugKey | DebugEnable | HaltRequest);
            Step(StepCode + 18, "store after the debugger halts the sleeping core");
            Equal(1, bus.ReadDoubleWord(Result), "the debugger wakes WFE and steps the following store");
            Equal(0, nvic.InSleep.IsSet ? 1u : 0, "the resumed step clears the sleep notification");

            Console.WriteLine("ME05 single-step debug checks passed");
            Environment.ExitCode = 0;

            void Step(uint expectedPC, string instruction)
            {
                bus.WriteDoubleWord(DFSR, HaltedEvent);
                bus.WriteDoubleWord(DHCSR, DebugKey | DebugEnable | StepRequest);
                RunSlice();
                Equal(expectedPC, (uint)cpu.PC.RawValue, $"{instruction} selects the next instruction address");
                Equal(DebugStopped | StepRequest, bus.ReadDoubleWord(DHCSR) & (DebugStopped | StepRequest),
                    $"{instruction} reenters Debug state and preserves C_STEP");
                Equal(HaltedEvent, bus.ReadDoubleWord(DFSR), $"{instruction} sets a fresh DFSR.HALTED");
            }
        }

        private static void RunSlice()
            => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(10u));

        private static void Equal(uint expected, uint actual, string description)
        {
            if(expected != actual)
            {
                throw new RecoverableException($"{description}, expected 0x{expected:x}, got 0x{actual:x}");
            }
        }

        private const uint VectorTable = 0x20000000, ThreadCode = 0x20000100, WaitLoop = 0x20000200, StepCode = 0x20000220;
        private const uint Result = 0x20001000, DHCSR = 0xe000edf0, DFSR = 0xe000ed30;
        private const uint DebugKey = 0xa05f0000, DebugEnable = 1, HaltRequest = 1u << 1, StepRequest = 1u << 2;
        private const uint Halted = 1u << 17, Sleeping = 1u << 18, HaltedEvent = 1;
        private const uint DebugStopped = DebugEnable | HaltRequest | Halted;
    }
}
