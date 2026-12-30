using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.IRQControllers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuDebugRegisterTests
    {
        public static void CheckYuntuDebugRegisterTransfers(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            bus.WriteDoubleWord(VectorTable, InitialMSP);
            bus.WriteDoubleWord(VectorTable + 4, ThreadCode | 1);
            cpu.VectorTableOffset = VectorTable;

            cpu.AssembleBlock(ThreadCode, $@"
                ldr r4, =0x{Result:x}
                ldr r1, =0x{DCRDR:x}
                ldr r2, =0x{GuestMailboxValue:x}
                str r2, [r1]
                ldr r1, =0xe000ed88
                ldr r2, =0x00f00000
                str r2, [r1]
                dsb sy
                isb sy
                ldr r1, =0x{InitialS0:x}
                vmov s0, r1
                ldr r1, =0x{InitialS31:x}
                vmov s31, r1
                ldr r1, =0x{InitialFPSCR:x}
                vmsr fpscr, r1
                movs r1, #0
                msr control, r1
                isb sy
                ldr r1, =0x{InitialPSP:x}
                msr psp, r1
                ldr r1, =0x{InitialMSPLIM:x}
                msr msplim, r1
                ldr r1, =0x{InitialPSPLIM:x}
                msr psplim, r1
                movs r1, #1
                str r1, [r4]
                ldr r1, =0x{InitialAPSR:x}
                msr apsr_nzcvq, r1
                ldr r0, =0x{InitialR0:x}
                ldr r12, =0x{InitialR12:x}
                ldr lr, =0x{InitialLR:x}
                ldr r1, =0x{Spin | 1:x}
                bx r1");
            cpu.AssembleBlock(Spin, "b .");
            cpu.AssembleBlock(ResumePC, @"
                str r0, [r4, #4]
                str r12, [r4, #8]
                mov r0, sp
                str r0, [r4, #12]
                str lr, [r4, #16]
                mrs r0, apsr
                ldr r1, =0xf8000000
                ands r0, r1
                str r0, [r4, #20]
                mrs r0, msp
                str r0, [r4, #24]
                mrs r0, psp
                str r0, [r4, #28]
                mrs r0, msplim
                str r0, [r4, #32]
                mrs r0, psplim
                str r0, [r4, #36]
                mrs r0, control
                str r0, [r4, #40]
                mrs r0, faultmask
                str r0, [r4, #44]
                mrs r0, basepri
                str r0, [r4, #48]
                mrs r0, primask
                str r0, [r4, #52]
                vmrs r0, fpscr
                str r0, [r4, #56]
                vmov r0, s0
                str r0, [r4, #60]
                vmov r0, s31
                str r0, [r4, #64]
                movs r0, #2
                str r0, [r4]
            done:
                b done");

            bus.WriteDoubleWord(DHCSR, DebugKey | DebugEnable);
            RunFor(20);
            Equal(1, bus.ReadDoubleWord(Result), "the guest seeded the registers and reached its wait loop");
            Equal(0, bus.ReadDoubleWord(DHCSR) & Halted, "halting debug is enabled while the core runs");
            Equal(GuestMailboxValue, bus.ReadDoubleWord(DCRDR), "privileged firmware can use DCRDR as a mailbox");
            const uint blockedValue = 0xa5a55a5a;
            bus.WriteDoubleWord(DCRDR, blockedValue);
            bus.WriteDoubleWord(DCRSR, RegisterWrite | R0);
            bus.WriteDoubleWord(DCRSR, R12);
            Equal(blockedValue, bus.ReadDoubleWord(DCRDR), "a running core ignores DCRSR reads and writes");
            cpu.IsHalted = true;
            Equal(0, bus.ReadDoubleWord(DHCSR) & Halted, "a host-only pause does not enter architectural Debug state");
            bus.WriteDoubleWord(DCRSR, RegisterWrite | R0);
            bus.WriteDoubleWord(DCRSR, R12);
            Equal(blockedValue, bus.ReadDoubleWord(DCRDR), "a host-only pause does not permit DCRSR transfers");
            cpu.IsHalted = false;

            bus.WriteDoubleWord(DHCSR, DebugKey | DebugEnable | HaltRequest);
            Equal(Halted | RegisterReady, bus.ReadDoubleWord(DHCSR) & (Halted | RegisterReady), "the external halt permits register transfers");

            bus.WriteDoubleWord(DCRSR, R0, cpu);
            Equal(InitialR0, bus.ReadDoubleWord(DCRDR, cpu), "an external transfer carrying a CPU bus context reads R0");
            CheckRead(R0, InitialR0, "R0, unchanged by the running write request");
            CheckRead(R12, InitialR12, "R12");
            CheckRead(SP, InitialMSP, "active SP before selecting PSP");
            CheckRead(LR, InitialLR, "LR");
            CheckRead(PC, Spin, "PC at the wait loop");
            CheckRead(XPSR, InitialAPSR | ThumbState, "xPSR at the external halt", ProgramStatusMask);
            CheckRead(MSP, InitialMSP, "MSP");
            CheckRead(PSP, InitialPSP, "PSP");
            CheckRead(MSPLIM, InitialMSPLIM, "MSPLIM");
            CheckRead(PSPLIM, InitialPSPLIM, "PSPLIM");
            CheckRead(MasksAndControl, 0, "packed CONTROL, FAULTMASK, BASEPRI and PRIMASK");
            CheckRead(FPSCR, InitialFPSCR, "FPSCR");
            CheckRead(S0, InitialS0, "S0");
            CheckRead(S31, InitialS31, "S31");

            WriteAndRead(R0, FinalR0, "R0");
            WriteAndRead(R12, FinalR12, "R12");
            Write(SP, 0x20003103);
            CheckRead(SP, 0x20003100, "active SP clears the two low bits");
            CheckRead(MSP, 0x20003100, "active SP write updates MSP before changing CONTROL");
            WriteAndRead(LR, FinalLR, "LR");
            Write(XPSR, InitialAPSR);
            Write(PC, ResumePC | 1);
            CheckRead(PC, ResumePC, "the debug return address clears bit zero");
            CheckRead(XPSR, InitialAPSR, "writing the return address leaves EPSR.T unchanged", ProgramStatusMask);
            Write(XPSR, FinalAPSR | ThumbState);
            CheckRead(XPSR, FinalAPSR | ThumbState, "xPSR writes update EAPSR", ProgramStatusMask);
            WriteAndRead(MSP, FinalMSP, "MSP");
            WriteAndRead(PSP, FinalPSP, "PSP");
            WriteAndRead(MSPLIM, FinalMSPLIM, "MSPLIM");
            WriteAndRead(PSPLIM, FinalPSPLIM, "PSPLIM");
            WriteAndRead(MasksAndControl, 0x06016001, "packed CONTROL, FAULTMASK, BASEPRI and PRIMASK");
            CheckRead(SP, FinalPSP, "active SP follows CONTROL.SPSEL");
            WriteAndRead(FPSCR, FinalFPSCR, "FPSCR");
            WriteAndRead(S0, FinalS0, "S0");
            WriteAndRead(S31, FinalS31, "S31");

            bus.WriteDoubleWord(DHCSR, DebugKey | DebugEnable);
            RunFor(40);
            Equal(2, bus.ReadDoubleWord(Result), "the guest executed the debugger-selected resume address");
            var snapshot = new (uint Value, string Name)[]
            {
                (FinalR0, "R0"), (FinalR12, "R12"), (FinalPSP, "active SP"), (FinalLR, "LR"), (FinalAPSR, "APSR"),
                (FinalMSP, "MSP"), (FinalPSP, "PSP"), (FinalMSPLIM, "MSPLIM"), (FinalPSPLIM, "PSPLIM"),
                (6, "CONTROL"), (1, "FAULTMASK"), (0x60, "BASEPRI"), (1, "PRIMASK"),
                (FinalFPSCR, "FPSCR"), (FinalS0, "S0"), (FinalS31, "S31"),
            };
            for(var index = 0; index < snapshot.Length; index++)
            {
                Equal(snapshot[index].Value, bus.ReadDoubleWord(Result + (uint)(index + 1) * 4), $"guest sees debugger-written {snapshot[index].Name}");
            }

            Console.WriteLine("ME05 debug register transfer checks passed");
            Environment.ExitCode = 0;

            void CheckRead(uint selector, uint expected, string description, uint mask = uint.MaxValue)
            {
                bus.WriteDoubleWord(DCRSR, selector);
                Equal(RegisterReady, bus.ReadDoubleWord(DHCSR) & RegisterReady, $"read transfer of {description} completes");
                Equal(expected, bus.ReadDoubleWord(DCRDR) & mask, $"DCRDR returns {description}");
            }

            void Write(uint selector, uint value)
            {
                bus.WriteDoubleWord(DCRDR, value);
                bus.WriteDoubleWord(DCRSR, RegisterWrite | selector);
                Equal(RegisterReady, bus.ReadDoubleWord(DHCSR) & RegisterReady, $"write transfer for selector {selector} completes");
            }

            void WriteAndRead(uint selector, uint value, string description)
            {
                Write(selector, value);
                CheckRead(selector, value, description);
            }
        }

        public static void CheckYuntuDebugMaskPreemption(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var nvic = (NVIC)machine["sysbus.nvic"];
            const uint handler = ThreadCode + 0x80;
            const uint irq = 5, vector = 16 + irq, irqBit = 1u << (int)irq;
            const byte priority = 0x60;
            bus.WriteDoubleWord(VectorTable, InitialMSP);
            bus.WriteDoubleWord(VectorTable + 4, ThreadCode | 1);
            bus.WriteDoubleWord(VectorTable + 4 * vector, handler | 1);
            cpu.VectorTableOffset = VectorTable;
            cpu.AssembleBlock(ThreadCode, $@"
                ldr r4, =0x{Result:x}
                movs r0, #1
                b .");
            cpu.AssembleBlock(ResumePC, "str r0, [r4]\nb .");
            cpu.AssembleBlock(handler, @"
                ldr r1, [r4]
                str r1, [r4, #4]
                mrs r1, ipsr
                str r1, [r4, #8]
                ldr r1, [sp, #24]
                str r1, [r4, #12]
                bx lr");
            bus.WriteDoubleWord(Result, 0);
            bus.WriteDoubleWord(Result + 4, uint.MaxValue);
            RunFor(20);
            bus.WriteDoubleWord(DHCSR, DebugKey | DebugEnable | HaltRequest);
            Equal(Halted | RegisterReady, bus.ReadDoubleWord(DHCSR) & (Halted | RegisterReady), "the debugger halts Thread mode");
            bus.WriteDoubleWord(DCRDR, ResumePC | 1);
            bus.WriteDoubleWord(DCRSR, RegisterWrite | PC);
            bus.WriteByte(InterruptPriority + irq, priority);
            bus.WriteDoubleWord(InterruptEnable, irqBit);
            bus.WriteDoubleWord(InterruptPending, irqBit);

            CheckMasks(0, true, "unmasked IRQ5");
            CheckMasks(1, false, "PRIMASK set");
            CheckMasks(0, true, "PRIMASK cleared");
            CheckMasks(1u << 16, false, "FAULTMASK set");
            CheckMasks(0, true, "FAULTMASK cleared");
            CheckMasks((uint)priority << 8, false, "BASEPRI equals IRQ5 priority");
            CheckMasks(0x80u << 8, true, "IRQ5 outranks BASEPRI");
            CheckMasks(1, false, "PRIMASK set before resume");
            CheckMasks(0, true, "PRIMASK cleared before resume");

            bus.WriteDoubleWord(DHCSR, DebugKey | DebugEnable);
            RunFor(20);
            Equal(vector, bus.ReadDoubleWord(Result + 8), "IRQ5 runs on debug exit");
            Equal(ResumePC, bus.ReadDoubleWord(Result + 12), "IRQ5 stacks the first Thread instruction");
            Equal(0, bus.ReadDoubleWord(Result + 4), "IRQ5 observes the untouched Thread marker");
            Equal(1, bus.ReadDoubleWord(Result), "Thread executes its first store after IRQ5 returns");

            Console.WriteLine("ME05 debug mask preemption checks passed");
            Environment.ExitCode = 0;

            void CheckMasks(uint masks, bool preempts, string description)
            {
                bus.WriteDoubleWord(DCRDR, masks);
                bus.WriteDoubleWord(DCRSR, RegisterWrite | MasksAndControl);
                Equal(preempts ? 1u : 0u, nvic.IRQ.IsSet ? 1u : 0u, $"{description} updates IRQ before reading ICSR");
                var state = bus.ReadDoubleWord(ICSR);
                Equal(vector, (state >> 12) & 0x1ff, $"{description} preserves VECTPENDING");
                Equal(preempts ? InterruptPreempt : 0u, state & InterruptPreempt, $"{description} updates ISRPREEMPT");
            }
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

        private const uint VectorTable = 0x20000000, ThreadCode = 0x20000100, Spin = 0x20000200, ResumePC = 0x20000300, Result = 0x20001000;
        private const uint InitialMSP = 0x20003000, InitialPSP = 0x20005000, InitialMSPLIM = 0x20002000, InitialPSPLIM = 0x20004000;
        private const uint FinalMSP = 0x20003200, FinalPSP = 0x20005200, FinalMSPLIM = 0x20002100, FinalPSPLIM = 0x20004100;
        private const uint InitialR0 = 0x11223344, InitialR12 = 0x55667788, InitialLR = 0x20000455, InitialAPSR = 0x20000000;
        private const uint FinalR0 = 0x89abcdef, FinalR12 = 0x01234567, FinalLR = 0x20000499, FinalAPSR = 0xa8000000, ThumbState = 1u << 24;
        private const uint ProgramStatusMask = 0xf90001ff;
        private const uint InitialS0 = 0x3f800000, InitialS31 = 0x40400000, InitialFPSCR = 0x01000000;
        private const uint FinalS0 = 0x40900000, FinalS31 = 0xc0200000, FinalFPSCR = 0x01800000;
        private const uint DHCSR = 0xe000edf0, DCRSR = 0xe000edf4, DCRDR = 0xe000edf8;
        private const uint ICSR = 0xe000ed04, InterruptPreempt = 1u << 23;
        private const uint InterruptEnable = 0xe000e100, InterruptPending = 0xe000e200, InterruptPriority = 0xe000e400;
        private const uint DebugKey = 0xa05f0000, DebugEnable = 1, HaltRequest = 1u << 1, RegisterReady = 1u << 16, Halted = 1u << 17;
        private const uint RegisterWrite = 1u << 16, GuestMailboxValue = 0xa55a1234;
        private const uint R0 = 0, R12 = 12, SP = 13, LR = 14, PC = 15, XPSR = 16, MSP = 17, PSP = 18;
        private const uint MasksAndControl = 20, MSPLIM = 30, PSPLIM = 31, FPSCR = 33, S0 = 64, S31 = 95;
    }
}
