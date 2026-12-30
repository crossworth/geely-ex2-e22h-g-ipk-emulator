using System;
using System.Buffers.Binary;
using System.IO;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.Memory;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuVectorCatchTests
    {
        public static void CheckYuntuFaultVectorCatch(this IMachine machine, bool debugEnabled, bool matchingFlag)
            => CheckFaultVectorCatch(machine, UsageFaultVector, matchingFlag ? CatchStateError : CatchCheckingError, debugEnabled);

        public static void CheckYuntuHardFaultVectorCatch(this IMachine machine)
            => CheckFaultVectorCatch(machine, HardFaultVector, CatchHardError, debugEnabled: true);

        public static void CheckYuntuVectorCatchFaultStatus(this IMachine machine, bool clearPrevious)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            const uint dividePC = 0x20000280, repeatedFaultPC = 0x200002c0;
            const uint cfsr = 0xe000ed28, divideByZero = 1u << 25;
            bus.WriteDoubleWord(VectorTable, InitialStack);
            bus.WriteDoubleWord(VectorTable + 4, ThreadCode | 1);
            bus.WriteDoubleWord(VectorTable + 4 * UsageFaultVector, FaultHandler | 1);
            bus.WriteDoubleWord(DHCSR, DebugKey | DebugEnable);
            bus.WriteDoubleWord(DEMCR, 0);
            cpu.VectorTableOffset = VectorTable;

            cpu.AssembleBlock(ThreadCode, $@"
                ldr r4, =0x{Result:x}
                ldr r0, =0xe000ed24
                ldr r1, =0x40000
                str r1, [r0]
                ldr r0, =0xe000ed14
                ldr r1, [r0]
                movs r2, #0x10
                orrs r1, r2
                str r1, [r0]
                ldr r0, =0x{FaultPC | 1:x}
                bx r0");
            cpu.AssembleBlock(FaultPC, $@"
                udf #0
                movs r0, #1
                str r0, [r4, #8]
            wait_for_divide:
                ldr r0, [r4, #12]
                cmp r0, #0
                beq wait_for_divide
                movs r1, #1
                movs r2, #0
                ldr r0, =0x{dividePC | 1:x}
                bx r0");
            cpu.AssembleBlock(dividePC, $@"
                udiv r3, r1, r2
                movs r0, #2
                str r0, [r4, #8]
            wait_for_repeat:
                ldr r0, [r4, #16]
                cmp r0, #0
                beq wait_for_repeat
                ldr r0, =0x{repeatedFaultPC | 1:x}
                bx r0");
            cpu.AssembleBlock(repeatedFaultPC, @"
                udf #1
                movs r0, #3
                str r0, [r4, #8]
            done:
                b done");
            cpu.AssembleBlock(FaultHandler, $@"
                ldr r0, [r4]
                adds r0, #1
                str r0, [r4]
                ldr r0, [sp, #24]
                str r0, [r4, #4]
                ldr r1, =0x{dividePC:x}
                cmp r0, r1
                bne skip_udf
                adds r0, #4
                b return_to_thread
            skip_udf:
                adds r0, #2
            return_to_thread:
                str r0, [sp, #24]
                bx lr");

            RunFor(20);
            Equal(1, bus.ReadDoubleWord(Result), "UDF entered UsageFault while vector catch was disabled");
            Equal(1, bus.ReadDoubleWord(Result + 8), "the guest returned from the initial UDF");
            Equal(UndefinedInstruction, bus.ReadDoubleWord(cfsr), "UNDEFINSTR remains set after the first fault");

            if(clearPrevious)
            {
                bus.WriteDoubleWord(cfsr, UndefinedInstruction);
                Equal(0, bus.ReadDoubleWord(cfsr), "writing one clears the previous UNDEFINSTR");
            }
            bus.WriteDoubleWord(DEMCR, CatchStateError);
            bus.WriteDoubleWord(Result + 12, 1);
            RunFor(20);
            if(clearPrevious)
            {
                Equal(0, bus.ReadDoubleWord(DHCSR) & Halted, "DIVBYZERO does not catch after UNDEFINSTR is cleared");
                Equal(0, bus.ReadDoubleWord(DFSR), "the nonmatching divide fault does not report a vector catch");
            }
            else
            {
                Equal(HaltRequest | Halted, bus.ReadDoubleWord(DHCSR) & (HaltRequest | Halted), "retained UNDEFINSTR catches the divide fault");
                Equal(VectorCatch, bus.ReadDoubleWord(DFSR), "the divide fault reports a vector catch with UNDEFINSTR retained");
                Equal(FaultHandler, (uint)cpu.PC.RawValue, "the divide fault halts at the fault handler entry");
                Equal(1, bus.ReadDoubleWord(Result), "the divide fault handler has yet to execute");
                bus.WriteDoubleWord(DFSR, VectorCatch);
                bus.WriteDoubleWord(DHCSR, DebugKey | DebugEnable);
                RunFor(20);
            }
            Equal(2, bus.ReadDoubleWord(Result), "the divide fault handler executes");
            Equal(dividePC, bus.ReadDoubleWord(Result + 4), "the divide fault stacks the divide instruction address");
            Equal(2, bus.ReadDoubleWord(Result + 8), "the guest returned from the divide fault");
            Equal(divideByZero | (clearPrevious ? 0 : UndefinedInstruction), bus.ReadDoubleWord(cfsr),
                "CFSR keeps the divide syndrome and any retained UNDEFINSTR");

            bus.WriteDoubleWord(Result + 16, 1);
            RunFor(20);
            Equal(HaltRequest | Halted, bus.ReadDoubleWord(DHCSR) & (HaltRequest | Halted), "another UDF triggers VC_STATERR");
            Equal(VectorCatch, bus.ReadDoubleWord(DFSR), "the repeated UDF reports a vector catch");
            Equal(FaultHandler, (uint)cpu.PC.RawValue, "the repeated UDF halts at the fault handler entry");
            Equal(2, bus.ReadDoubleWord(Result), "the third exception handler has yet to execute");

            bus.WriteDoubleWord(DHCSR, DebugKey | DebugEnable);
            RunFor(20);
            Equal(3, bus.ReadDoubleWord(Result), "the third fault handler executes after resume");
            Equal(repeatedFaultPC, bus.ReadDoubleWord(Result + 4), "the third fault stacks the repeated UDF address");
            Equal(3, bus.ReadDoubleWord(Result + 8), "the guest returned from the repeated UDF");
            Console.WriteLine("ME05 vector catch fault status checks passed");
            Environment.ExitCode = 0;
        }

        private static void CheckFaultVectorCatch(IMachine machine, uint exceptionVector, uint catchFlag, bool debugEnabled)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var escalated = exceptionVector == HardFaultVector;
            bus.WriteDoubleWord(VectorTable, InitialStack);
            bus.WriteDoubleWord(VectorTable + 4, ThreadCode | 1);
            bus.WriteDoubleWord(VectorTable + 4 * exceptionVector, FaultHandler | 1);
            cpu.VectorTableOffset = VectorTable;

            bus.WriteDoubleWord(DHCSR, DebugEnable);
            Equal(0, bus.ReadDoubleWord(DHCSR) & DebugEnable, "an unkeyed debugger write does not enable halting debug");
            bus.WriteDoubleWord(DHCSR, DebugKey | (debugEnabled ? DebugEnable : 0));
            bus.WriteDoubleWord(DEMCR, catchFlag);

            var guestWrite = DebugKey | (debugEnabled ? 0 : DebugEnable);
            var faultEnable = escalated ? 0 : 1u << 18;
            cpu.AssembleBlock(ThreadCode, $@"
                ldr r4, =0x{Result:x}
                ldr r0, =0x{DHCSR:x}
                ldr r1, =0x{guestWrite:x}
                str r1, [r0]
                ldr r0, =0xe000ed24
                ldr r1, =0x{faultEnable:x}
                str r1, [r0]
                ldr r0, =0x{FaultPC | 1:x}
                bx r0");
            cpu.AssembleBlock(FaultPC, @"
                udf #0
                movs r0, #2
                str r0, [r4, #8]
            done:
                b done");
            cpu.AssembleBlock(FaultHandler, @"
                movs r0, #1
                str r0, [r4]
                ldr r1, [sp, #24]
                str r1, [r4, #4]
                adds r1, #2
                str r1, [sp, #24]
                bx lr");

            RunFor(40);
            var debugState = bus.ReadDoubleWord(DHCSR);
            Equal(debugEnabled ? DebugEnable : 0, debugState & DebugEnable, "a keyed guest write cannot change C_DEBUGEN");
            Equal(UndefinedInstruction, bus.ReadDoubleWord(0xe000ed28) & UndefinedInstruction, "UDF sets the UsageFault syndrome");
            if(escalated)
            {
                Equal(Forced, bus.ReadDoubleWord(HFSR) & (Forced | DebugEvent), "escalation sets HFSR.FORCED");
            }
            if(debugEnabled && catchFlag != CatchCheckingError)
            {
                Equal(HaltRequest | Halted, debugState & (HaltRequest | Halted), "matching vector catch enters the architectural halt");
                Equal(VectorCatch, bus.ReadDoubleWord(DFSR), "vector catch sets DFSR.VCATCH");
                Equal(exceptionVector, bus.ReadDoubleWord(ICSR) & ActiveVectorMask, "the fault exception is active while halted");
                Equal(FaultHandler, (uint)cpu.PC.RawValue, "the halted PC points to the first handler instruction");
                Equal(FaultPC | 1, (uint)cpu.GetRegister(0).RawValue, "the first handler instruction has not changed R0");
                Equal(0, bus.ReadDoubleWord(Result), "the handler has not stored its completion marker");

                bus.WriteDoubleWord(DHCSR, DebugEnable);
                Equal(Halted, bus.ReadDoubleWord(DHCSR) & Halted, "an unkeyed debugger write cannot resume the core");
                bus.WriteDoubleWord(DFSR, VectorCatch);
                Equal(0, bus.ReadDoubleWord(DFSR), "DFSR.VCATCH clears on write one");
                bus.WriteDoubleWord(DHCSR, DebugKey | DebugEnable);
                RunFor(40);
                var resumed = bus.ReadDoubleWord(DHCSR);
                Equal(DebugEnable | RestartSticky, resumed & (DebugEnable | HaltRequest | Halted | RestartSticky),
                    "a keyed resume clears halt and records restart");
                Equal(0, bus.ReadDoubleWord(DHCSR) & RestartSticky, "S_RESTART_ST clears on read");
            }
            else
            {
                Equal(0, debugState & Halted, "vector catch control alone does not halt the core");
                Equal(0, bus.ReadDoubleWord(DFSR), "a disabled or nonmatching catch does not report a debug event");
            }

            Equal(1, bus.ReadDoubleWord(Result), "the fault handler executes");
            Equal(FaultPC, bus.ReadDoubleWord(Result + 4), "the exception frame retains the faulting PC");
            Equal(2, bus.ReadDoubleWord(Result + 8), "exception return resumes after UDF");
            Console.WriteLine(escalated ? "ME05 HardFault vector catch checks passed" : "ME05 fault vector catch checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuResetVectorCatch(this IMachine machine)
            => CheckReset(machine, haltBeforeReset: false);

        public static void CheckYuntuResetWhileHalted(this IMachine machine)
            => CheckReset(machine, haltBeforeReset: true);

        private static void CheckReset(IMachine machine, bool haltBeforeReset)
        {
            Environment.ExitCode = 1;
            const uint pendSVVector = 14, pendSVSet = 1u << 28, maskInterrupts = 1u << 3;
            const uint interruptPreempt = 1u << 23, pendingVectorMask = 0x1ffu << 12;
            const uint resetStatus = 0x4007f000;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var efm = (YuntuEFM)machine["sysbus.efm"];
            var flash = new byte[1024 * 1024];
            Array.Fill(flash, byte.MaxValue);
            BinaryPrimitives.WriteUInt32LittleEndian(flash, InitialStack);
            BinaryPrimitives.WriteUInt32LittleEndian(flash.AsSpan(4), ThreadCode | 1);
            BinaryPrimitives.WriteUInt32LittleEndian(flash.AsSpan((int)pendSVVector * 4), FaultHandler | 1);
            // Bus writes stage data for flash programming. Load the synthetic image directly.
            var path = Path.GetTempFileName();
            try
            {
                File.WriteAllBytes(path, flash);
                efm.LoadProgramFlash(path);
            }
            finally
            {
                File.Delete(path);
            }
            Equal(InitialStack, bus.ReadDoubleWord(0), "PFlash contains the synthetic initial MSP");
            Equal(ThreadCode | 1, bus.ReadDoubleWord(4), "PFlash contains the synthetic reset vector");
            cpu.VectorTableOffset = 0;
            cpu.AssembleBlock(ThreadCode, $@"
                ldr r0, =0x{Result:x}
                movs r1, #1
                str r1, [r0]
            done:
                b done");

            RunFor(20);
            Equal(1, bus.ReadDoubleWord(Result), "the reset vector runs without vector catch");
            bus.WriteDoubleWord(Result, 0);
            if(haltBeforeReset)
            {
                cpu.AssembleBlock(FaultHandler, $@"
                    ldr r0, =0x{Result:x}
                    mrs r1, ipsr
                    str r1, [r0, #4]
                    bx lr");
                bus.WriteDoubleWord(DHCSR, DebugKey | DebugEnable | HaltRequest);
                Equal(Halted, bus.ReadDoubleWord(DHCSR) & Halted, "the debugger stops the core before SYSRESETREQ");
                bus.WriteDoubleWord(DHCSR, DebugKey | DebugEnable | HaltRequest | maskInterrupts);
                bus.WriteDoubleWord(ICSR, pendSVSet);
                Equal(pendSVSet, bus.ReadDoubleWord(ICSR) & (pendSVSet | pendingVectorMask | interruptPreempt),
                    "PendSV is pending and masked before reset");
            }
            else
            {
                bus.WriteDoubleWord(DHCSR, DebugKey | DebugEnable);
                bus.WriteDoubleWord(DEMCR, CatchCoreReset);
            }
            bus.WriteDoubleWord(DCRDR, 0xa55aa55a);
            bus.WriteDoubleWord(resetStatus, bus.ReadDoubleWord(resetStatus));
            bus.WriteDoubleWord(0xe000ed0c, 0x05fa0004);
            RunFor(40);

            Equal(1u << 8, bus.ReadDoubleWord(resetStatus), "SYSRESETREQ caused an RCU software reset");
            // The RCU runs the reset at the synchronization boundary. Allow the new CPU slice.
            RunFor(40);
            Equal(0, bus.ReadDoubleWord(DCRDR), "the modeled warm reset initializes DCRDR");
            var debugState = bus.ReadDoubleWord(DHCSR);
            if(haltBeforeReset)
            {
                Equal(DebugEnable | maskInterrupts | ResetSticky, debugState & (DebugEnable | maskInterrupts | ResetSticky | HaltRequest | Halted),
                    "SYSRESETREQ releases the halt and retains C_DEBUGEN and C_MASKINTS");
                Equal(1, bus.ReadDoubleWord(Result), "the reset handler runs in the first CPU slice after reset");
                Equal(0, bus.ReadDoubleWord(ICSR) & pendSVSet, "reset clears the old PendSV request");
                bus.WriteDoubleWord(ICSR, pendSVSet);
                RunFor(20);
                Equal(0, bus.ReadDoubleWord(Result + 4), "the retained mask prevents PendSV from running");
                bus.WriteDoubleWord(DHCSR, DebugKey | DebugEnable | HaltRequest | maskInterrupts);
                Equal(pendSVSet, bus.ReadDoubleWord(ICSR) & (pendSVSet | pendingVectorMask | interruptPreempt),
                    "the new request survives while masked");
                bus.WriteDoubleWord(DHCSR, DebugKey | DebugEnable | HaltRequest);
                Equal(interruptPreempt | (pendSVVector << 12), bus.ReadDoubleWord(ICSR) & (interruptPreempt | pendingVectorMask),
                    "PendSV is ready to run on debug exit");
                bus.WriteDoubleWord(DHCSR, DebugKey | DebugEnable);
                RunFor(20);
                Equal(pendSVVector, bus.ReadDoubleWord(Result + 4), "PendSV ran after unmasking");
                Equal(0, bus.ReadDoubleWord(ICSR) & (ActiveVectorMask | pendSVSet), "PendSV returned to Thread mode");
                Console.WriteLine("ME05 reset during debug halt checks passed");
                Environment.ExitCode = 0;
                return;
            }
            Equal(CatchCoreReset, bus.ReadDoubleWord(DEMCR), "the warm reset keeps VC_CORERESET armed");
            Equal(DebugEnable | HaltRequest | Halted | ResetSticky, debugState & (DebugEnable | HaltRequest | Halted | ResetSticky),
                "the warm reset retains C_DEBUGEN and halts with S_RESET_ST set");
            Equal(0, bus.ReadDoubleWord(DHCSR) & ResetSticky, "S_RESET_ST clears on read");
            Equal(VectorCatch, bus.ReadDoubleWord(DFSR), "reset catch sets DFSR.VCATCH");
            Equal(ThreadCode, (uint)cpu.PC.RawValue, "the reset vector PC is loaded before the halt");
            Equal(InitialStack, (uint)cpu.SP.RawValue, "the reset vector MSP is loaded before the halt");
            Equal(0, bus.ReadDoubleWord(ICSR) & ActiveVectorMask, "the core is in Thread mode at the reset entry");
            Equal(0, bus.ReadDoubleWord(Result), "the reset handler does not execute before the halt");

            bus.WriteDoubleWord(DHCSR, DebugKey | DebugEnable);
            RunFor(40);
            Equal(1, bus.ReadDoubleWord(Result), "resuming the reset catch executes the reset handler");
            Equal(0, bus.ReadDoubleWord(DHCSR) & Halted, "the reset catch does not fire again after resume");
            Console.WriteLine("ME05 reset vector catch checks passed");
            Environment.ExitCode = 0;
        }

        private static void RunFor(uint microseconds)
            => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(microseconds));

        private static void Equal(uint expected, uint actual, string description)
        {
            if(expected != actual)
            {
                throw new RecoverableException($"{description}, expected 0x{expected:x}, got 0x{actual:x}");
            }
        }

        private const uint VectorTable = 0x20000000, ThreadCode = 0x20000100, FaultPC = 0x20000200, FaultHandler = 0x20000300;
        private const uint Result = 0x20001000, InitialStack = 0x20003000, HardFaultVector = 3, UsageFaultVector = 6;
        private const uint ActiveVectorMask = 0x1ff;
        private const uint DCRDR = 0xe000edf8;
        private const uint DHCSR = 0xe000edf0, DEMCR = 0xe000edfc, HFSR = 0xe000ed2c, DFSR = 0xe000ed30, ICSR = 0xe000ed04;
        private const uint DebugKey = 0xa05f0000, DebugEnable = 1, HaltRequest = 1u << 1, Halted = 1u << 17;
        private const uint ResetSticky = 1u << 25, RestartSticky = 1u << 26;
        private const uint CatchCoreReset = 1, CatchCheckingError = 1u << 6, CatchStateError = 1u << 7, CatchHardError = 1u << 10;
        private const uint Forced = 1u << 30, DebugEvent = 1u << 31;
        private const uint VectorCatch = 1u << 3, UndefinedInstruction = 1u << 16;
    }
}
