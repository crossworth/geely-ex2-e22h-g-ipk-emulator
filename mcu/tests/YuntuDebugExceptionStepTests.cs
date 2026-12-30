using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuDebugExceptionStepTests
    {
        public static void CheckYuntuDebugExceptionStep(this IMachine machine, bool nmiPending)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var vector = nmiPending ? NmiVector : SupervisorCallVector;
            bus.WriteDoubleWord(VectorTable, InitialStack);
            bus.WriteDoubleWord(VectorTable + 4, BootCode | 1);
            bus.WriteDoubleWord(VectorTable + 4 * vector, Handler | 1);
            cpu.VectorTableOffset = VectorTable;

            cpu.AssembleBlock(BootCode, $@"
                movs r0, #{Marker}
                ldr r1, =0x{Result:x}
                b .");
            var firstInstruction = nmiPending ? string.Empty : "svc #0x31";
            cpu.AssembleBlock(ThreadCode, $@"
                {firstInstruction}
                str r0, [r1]
                b .");
            cpu.AssembleBlock(Handler, @"
                str r0, [r1, #4]
                bx lr");

            RunForSlice();
            bus.WriteDoubleWord(DHCSR, DebugKey | DebugEnable | HaltRequest);
            Equal(DebugEnabledAndHalted, bus.ReadDoubleWord(DHCSR) & DebugEnabledAndHalted,
                "the debugger halts Thread mode before issuing the step");
            Equal(Marker, (uint)cpu.GetRegister(0).RawValue, "the Thread startup initialized the test registers");
            cpu.PC = ThreadCode | 1;

            if(nmiPending)
            {
                bus.WriteDoubleWord(ICSR, NmiPendingSet);
                Equal(NmiPendingSet, bus.ReadDoubleWord(ICSR) & NmiPendingSet,
                    "the NMI is pending before leaving Debug state");
            }

            void Step()
            {
                bus.WriteDoubleWord(DFSR, HaltedEvent);
                bus.WriteDoubleWord(DHCSR, DebugKey | DebugEnable | StepEnable);
                RunForSlice();
                Equal(DebugEnabledAndHalted, bus.ReadDoubleWord(DHCSR) & DebugEnabledAndHalted,
                    "the step reenters Debug state");
                Equal(HaltedEvent, bus.ReadDoubleWord(DFSR), "the step records DFSR.HALTED");
            }

            Step();
            Equal(vector, bus.ReadDoubleWord(ICSR) & ActiveVectorMask, "the exception is active at the halt");
            Equal(Handler, (uint)cpu.PC.RawValue, "the first step halts at the handler entry");
            Equal(StackFrame, (uint)cpu.SP.RawValue, "the entry pushes one basic stack frame");
            var stackedPC = nmiPending ? ThreadCode : ThreadCode + 2;
            Equal(stackedPC, bus.ReadDoubleWord(StackFrame + 24), "the frame contains the Thread return PC");
            Equal(ThumbState, bus.ReadDoubleWord(StackFrame + 28) & (ThumbState | ActiveVectorMask),
                "the frame records Thumb Thread mode");
            Equal(0, bus.ReadDoubleWord(Result), "the Thread store has not executed");
            Equal(0, bus.ReadDoubleWord(Result + 4), "the first handler store has not executed");

            Step();
            Equal(vector, bus.ReadDoubleWord(ICSR) & ActiveVectorMask, "the same exception remains active");
            Equal(Handler + 2, (uint)cpu.PC.RawValue, "the second step advances by one Thumb instruction");
            Equal(StackFrame, (uint)cpu.SP.RawValue, "the handler store preserves the exception frame");
            Equal(stackedPC, bus.ReadDoubleWord(StackFrame + 24), "the frame retains the Thread return PC");
            Equal(0, bus.ReadDoubleWord(Result), "the Thread store remains pending");
            Equal(Marker, bus.ReadDoubleWord(Result + 4), "the second step executes the first handler store");

            if(nmiPending)
            {
                bus.WriteDoubleWord(SCR, SleepOnExit);
                Equal(SleepOnExit, bus.ReadDoubleWord(SCR) & SleepOnExit, "sleep-on-exit is enabled before BX LR");
            }

            Step();
            Equal(0, bus.ReadDoubleWord(ICSR) & ActiveVectorMask, "BX LR completes the return to Thread mode");
            Equal(stackedPC, (uint)cpu.PC.RawValue, "the third step halts at the stacked return PC");
            Equal(InitialStack, (uint)cpu.SP.RawValue, "exception return restores the original MSP");
            Equal(0, bus.ReadDoubleWord(Result), "the resumed Thread store has not executed");

            if(nmiPending)
            {
                Step();
                Equal(stackedPC + 2, (uint)cpu.PC.RawValue, "the next step proceeds after sleep-on-exit");
                Equal(Marker, bus.ReadDoubleWord(Result), "the Thread store executes once the debugger steps it");
            }

            Console.WriteLine(nmiPending ? "ME05 NMI halting step checks passed" : "ME05 SVC halting step checks passed");
            Environment.ExitCode = 0;
        }

        private static void RunForSlice()
            => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(20u));

        private static void Equal(uint expected, uint actual, string description)
        {
            if(expected != actual)
            {
                throw new RecoverableException($"{description}, expected 0x{expected:x}, got 0x{actual:x}");
            }
        }

        private const uint VectorTable = 0x20000000, BootCode = 0x20000100, ThreadCode = 0x20000200, Handler = 0x20000300;
        private const uint InitialStack = 0x20003000, StackFrame = InitialStack - 32, Result = 0x20001000, Marker = 0x35;
        private const uint DHCSR = 0xe000edf0, DFSR = 0xe000ed30, ICSR = 0xe000ed04, SCR = 0xe000ed10;
        private const uint DebugKey = 0xa05f0000, DebugEnable = 1, HaltRequest = 1u << 1, StepEnable = 1u << 2, Halted = 1u << 17;
        private const uint DebugEnabledAndHalted = DebugEnable | HaltRequest | Halted;
        private const uint HaltedEvent = 1, ThumbState = 1u << 24, ActiveVectorMask = 0x1ff, SleepOnExit = 1u << 1;
        private const uint NmiVector = 2, SupervisorCallVector = 11, NmiPendingSet = 1u << 31;
    }
}
