using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.IRQControllers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuLateArrivalTests
    {
        public static void CheckYuntuDebugMonitorLateArrival(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            bus.WriteDoubleWord(VectorTable, InitialMSP);
            bus.WriteDoubleWord(VectorTable + 4, ThreadCode | 1);
            bus.WriteDoubleWord(VectorTable + 4 * MonitorVector, MonitorHandler | 1);
            bus.WriteDoubleWord(VectorTable + 4 * PendSVVector, PendSVHandler | 1);
            bus.WriteDoubleWord(SHPR3, 0x00800020);
            bus.WriteDoubleWord(DHCSR, DebugKey);
            bus.WriteDoubleWord(DEMCR, TraceEnable | MonitorEnable);
            bus.WriteDoubleWord(Comparator0, InitialPSP - 4);
            bus.WriteDoubleWord(Function0, WatchWordWrite);
            cpu.VectorTableOffset = VectorTable;

            cpu.AssembleBlock(ThreadCode, $@"
                ldr r0, =0x{InitialPSP:x}
                msr psp, r0
                movs r0, #2
                msr control, r0
                isb sy
                ldr r4, =0x{Result:x}
                ldr r1, =0x{PendSVSet:x}
                ldr r2, =0x{ICSR:x}
                movs r0, #{ThreadR0}
                str r1, [r2]
                isb sy
                str r0, [r4, #36]
                mrs r0, psp
                str r0, [r4, #32]
            done:
                b done");
            cpu.AssembleBlock(MonitorHandler, $@"
                mrs r0, ipsr
                str r0, [r4]
                mrs r0, psp
                str r0, [r4, #4]
                mrs r0, msp
                str r0, [r4, #8]
                ldr r1, =0x{ICSR:x}
                ldr r0, [r1]
                str r0, [r4, #12]
                ldr r1, =0x{Function0:x}
                ldr r0, [r1]
                str r0, [r4, #16]
                movs r0, #0
                str r0, [r1]
                movs r0, #{MonitorR0}
                bx lr");
            cpu.AssembleBlock(PendSVHandler, @"
                str r0, [r4, #28]
                mrs r0, ipsr
                str r0, [r4, #20]
                mrs r0, psp
                str r0, [r4, #24]
                bx lr");

            EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(40u));

            Equal(MonitorVector, bus.ReadDoubleWord(Result), "the watchpoint invokes DebugMonitor");
            Equal(InitialPSP - 32, bus.ReadDoubleWord(Result + 4), "DebugMonitor uses the frame from the original Thread context");
            Equal(InitialMSP, bus.ReadDoubleWord(Result + 8), "late arrival does not stack a second frame on MSP");
            var monitorICSR = bus.ReadDoubleWord(Result + 12);
            Equal(MonitorVector | ReturnToBase | PendSVSet, monitorICSR & (ActiveVectorMask | ReturnToBase | PendSVSet),
                "DebugMonitor is the only active handler and the original PendSV remains pending");
            Equal(PendSVVector, (monitorICSR >> 12) & 0x1ff, "DebugMonitor sees the displaced PendSV in VECTPENDING");
            Equal(Matched, bus.ReadDoubleWord(Result + 16) & Matched, "the hardware stack access matches the DWT comparator");
            Equal(PendSVVector, bus.ReadDoubleWord(Result + 20), "the original PendSV runs after DebugMonitor");
            Equal(InitialPSP - 32, bus.ReadDoubleWord(Result + 24), "PendSV uses the same frame");
            Equal(MonitorR0, bus.ReadDoubleWord(Result + 28), "PendSV sees the live R0 left by DebugMonitor during tail-chaining");
            Equal(InitialPSP, bus.ReadDoubleWord(Result + 32), "the final unstack restores the original Thread PSP");
            Equal(ThreadR0, bus.ReadDoubleWord(Result + 36), "the final unstack restores the original Thread R0");
            Equal(0, bus.ReadDoubleWord(ICSR) & (ActiveVectorMask | PendSVSet), "both exceptions complete");
            Console.WriteLine("ME05 DebugMonitor late arrival checks passed");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuExternalIRQLateArrival(this IMachine machine, bool sameGroup)
        {
            Environment.ExitCode = 1;
            const uint svcHandler = 0x20000200, irqHandler = 0x20000300;
            const uint stackBase = 0x21000000, stackSize = 0x200, psp = stackBase + stackSize;
            const uint svcResult = Result, irqResult = Result + 32, threadResult = Result + 64;
            const uint svcMarker = 43, irqMarker = 50;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var nvic = (YuntuNVIC)machine["sysbus.nvic"];
            var stack = new StackProbe(stackSize, () =>
            {
                nvic.OnGPIO(0, true);
                nvic.OnGPIO(0, false);
            });
            bus.Register(stack, new BusRangeRegistration(stackBase, stackSize));

            bus.WriteDoubleWord(VectorTable, InitialMSP);
            bus.WriteDoubleWord(VectorTable + 4, ThreadCode | 1);
            bus.WriteDoubleWord(VectorTable + 4 * SVCVector, svcHandler | 1);
            bus.WriteDoubleWord(VectorTable + 4 * ExternalIRQ0Vector, irqHandler | 1);
            // With three implemented priority bits, PRIGROUP=5 uses bit 5 for subpriority.
            bus.WriteDoubleWord(AIRCR, 0x05fa0500);
            bus.WriteDoubleWord(SHPR2, 0xa0000000);
            bus.WriteDoubleWord(IPR0, sameGroup ? 0x80u : 0x40u);
            bus.WriteDoubleWord(ISER0, 1);
            cpu.VectorTableOffset = VectorTable;
            cpu.AssembleBlock(ThreadCode, $@"
                ldr r0, =0x{psp:x}
                msr psp, r0
                movs r0, #2
                msr control, r0
                isb sy
                ldr r4, =0x{threadResult:x}
                adr.w r5, resume
                str r5, [r4, #8]
                movs r0, #{ThreadR0}
                svc #0
            resume:
                str r0, [r4]
                mrs r0, psp
                str r0, [r4, #4]
            done:
                b done");
            AssembleObservedHandler(cpu, svcHandler, svcResult, ISPR0, svcMarker);
            AssembleObservedHandler(cpu, irqHandler, irqResult, SHCSR, irqMarker);

            EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(40u));

            Equal(8, stack.WriteCount, "hardware writes one eight-word Thread frame");
            Equal(stackSize - 4, stack.FirstWriteOffset, "IRQ0 is raised during the first stacking write");
            Equal(bus.ReadDoubleWord(threadResult + 8), stack.ReadDoubleWord(stackSize - 8),
                "the saved PC points to the instruction after SVC");
            var svcICSR = bus.ReadDoubleWord(svcResult + 4);
            var irqICSR = bus.ReadDoubleWord(irqResult + 4);
            Equal(SVCVector | ReturnToBase, svcICSR & (ActiveVectorMask | ReturnToBase),
                "SVC runs with no other active exception");
            Equal(ExternalIRQ0Vector | ReturnToBase, irqICSR & (ActiveVectorMask | ReturnToBase),
                "IRQ0 runs with no other active exception");
            Equal(sameGroup ? ExternalIRQ0Vector : 0u, (svcICSR >> 12) & 0x1ff, "VECTPENDING on SVC entry");
            Equal(sameGroup ? 0u : SVCVector, (irqICSR >> 12) & 0x1ff, "VECTPENDING on IRQ0 entry");
            Equal(psp - 32, bus.ReadDoubleWord(svcResult + 12), "SVC uses the original Thread frame");
            Equal(psp - 32, bus.ReadDoubleWord(irqResult + 12), "IRQ0 uses the original Thread frame");
            Equal(InitialMSP, bus.ReadDoubleWord(svcResult + 16), "SVC has no nested MSP frame");
            Equal(InitialMSP, bus.ReadDoubleWord(irqResult + 16), "IRQ0 has no nested MSP frame");
            Equal(sameGroup ? 1u : 0u, bus.ReadDoubleWord(svcResult + 8) & 1, "IRQ0 pending state on SVC entry");
            Equal(sameGroup ? 0u : SVCPended, bus.ReadDoubleWord(irqResult + 8) & (SVCPended | SVCActive),
                "the original SVC stays pending and inactive when IRQ0 arrives late");
            Equal(sameGroup ? ThreadR0 : irqMarker, bus.ReadDoubleWord(svcResult), "live SVC entry R0 follows the handler order");
            Equal(sameGroup ? svcMarker : ThreadR0, bus.ReadDoubleWord(irqResult), "live IRQ0 entry R0 follows the handler order");
            Equal(ThreadR0, bus.ReadDoubleWord(threadResult), "exception return restores the original Thread R0");
            Equal(psp, bus.ReadDoubleWord(threadResult + 4), "exception return restores the original Thread PSP");
            Equal(0, bus.ReadDoubleWord(ICSR) & ActiveVectorMask, "both exceptions complete");
            Equal(0, bus.ReadDoubleWord(SHCSR) & (SVCPended | SVCActive), "SVC is inactive and no longer pending");
            Equal(0, bus.ReadDoubleWord(ISPR0) & 1, "IRQ0 is no longer pending");
            Console.WriteLine("ME05 external IRQ late arrival checks passed");
            Environment.ExitCode = 0;
        }

        private static void AssembleObservedHandler(CortexM cpu, uint address, uint result, uint pendingRegister, uint marker)
        {
            cpu.AssembleBlock(address, $@"
                ldr r1, =0x{result:x}
                str r0, [r1]
                ldr r2, =0x{ICSR:x}
                ldr r0, [r2]
                str r0, [r1, #4]
                ldr r2, =0x{pendingRegister:x}
                ldr r0, [r2]
                str r0, [r1, #8]
                mrs r0, psp
                str r0, [r1, #12]
                mrs r0, msp
                str r0, [r1, #16]
                movs r0, #{marker}
                bx lr");
        }

        private sealed class StackProbe : IDoubleWordPeripheral
        {
            public StackProbe(uint size, Action raiseIRQ)
            {
                words = new uint[size / 4];
                this.raiseIRQ = raiseIRQ;
            }

            public uint FirstWriteOffset { get; private set; }
            public uint WriteCount { get; private set; }

            public uint ReadDoubleWord(long offset) => words[offset / 4];

            public void WriteDoubleWord(long offset, uint value)
            {
                words[offset / 4] = value;
                if(WriteCount++ == 0)
                {
                    FirstWriteOffset = (uint)offset;
                    raiseIRQ();
                }
            }

            public void Reset()
            {
                Array.Clear(words, 0, words.Length);
                FirstWriteOffset = 0;
                WriteCount = 0;
            }

            private readonly uint[] words;
            private readonly Action raiseIRQ;
        }

        private static void Equal(uint expected, uint actual, string description)
        {
            if(actual != expected)
            {
                throw new RecoverableException($"{description}: expected 0x{expected:X8}, got 0x{actual:X8}");
            }
        }

        private const uint VectorTable = 0x20000000, ThreadCode = 0x20000100, MonitorHandler = 0x20000200, PendSVHandler = 0x20000300;
        private const uint Result = 0x20001000, InitialPSP = 0x20004200, InitialMSP = 0x20005200;
        private const uint MonitorVector = 12, PendSVVector = 14, MonitorR0 = 39, ThreadR0 = 17;
        private const uint ICSR = 0xe000ed04, SHPR3 = 0xe000ed20, DHCSR = 0xe000edf0, DEMCR = 0xe000edfc;
        private const uint PendSVSet = 1u << 28, ReturnToBase = 1u << 11, ActiveVectorMask = 0x1ff;
        private const uint DebugKey = 0xa05f0000, TraceEnable = 1u << 24, MonitorEnable = 1u << 16;
        private const uint Comparator0 = 0xe0001020, Function0 = 0xe0001028, Matched = 1u << 24, WatchWordWrite = 0x815;
        private const uint SVCVector = 11, ExternalIRQ0Vector = 16, SVCPended = 1u << 15, SVCActive = 1u << 7;
        private const uint AIRCR = 0xe000ed0c, SHPR2 = 0xe000ed1c, SHCSR = 0xe000ed24;
        private const uint ISER0 = 0xe000e100, ISPR0 = 0xe000e200, IPR0 = 0xe000e400;
    }
}
