using System;
using System.IO;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.IRQControllers;
using Antmicro.Renode.Peripherals.Memory;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuCortexMTests
    {
        public static void CheckYuntuCortexMWfe(this IMachine machine)
            => Check(machine, fixture => fixture.CheckWfe(), "WFE pending-transition checks passed");

        public static void CheckYuntuCortexMIdentification(this IMachine machine)
            => Check(machine, fixture => fixture.CheckIdentification(), "Cortex-M33 identification and priority checks passed");

        public static void CheckYuntuNVICInterruptRange(this IMachine machine)
            => Check(machine, fixture => fixture.CheckInterruptRange(), "ME05 NVIC interrupt range checks passed");

        public static void CheckYuntuNVICExternalPending(this IMachine machine)
            => Check(machine, fixture => fixture.CheckExternalPending(), "ME05 NVIC external pending checks passed");

        public static void CheckYuntuNVICPendingWhileActive(this IMachine machine)
            => Check(machine, fixture => fixture.CheckPendingWhileActive(), "ME05 NVIC pending vector during handler checks passed");

        public static void CheckYuntuNVICSystemPendingClear(this IMachine machine)
            => Check(machine, fixture => fixture.CheckSystemPendingClear(), "ME05 NVIC system pending clear checks passed");

        public static void CheckYuntuNVICExternalInterruptReturn(this IMachine machine)
            => Check(machine, fixture => fixture.CheckExternalInterruptReturn(), "ME05 NVIC external interrupt return checks passed");

        public static void CheckYuntuExternalNMI(this IMachine machine)
            => Check(machine, fixture => fixture.CheckExternalNMI(machine), "ME05 PD3 external NMI checks passed");

        public static void CheckYuntuFPUInterrupt(this IMachine machine)
            => Check(machine, fixture => fixture.CheckFPUInterrupt(machine), "ME05 FPU IRQ17 checks passed");

        public static void CheckYuntuCIMIdentity(this IMachine machine, bool hasUID)
            => Check(machine, fixture => fixture.CheckCIMIdentity(machine, hasUID), "ME05 read-only CIM identity checks passed");

        public static void CheckYuntuCortexMBasepri(this IMachine machine)
            => Check(machine, fixture => fixture.CheckBasepri(), "Cortex-M33 BASEPRI priority checks passed");

        public static void CheckYuntuCortexMStackLimit(this IMachine machine, string scenario)
            => Check(machine, fixture => fixture.CheckStackLimit(scenario), "Cortex-M33 stack limit checks passed");

        public static void CheckYuntuCortexMStackArithmetic(this IMachine machine, string form)
            => Check(machine, fixture => fixture.CheckStackArithmetic(form), "Cortex-M33 stack arithmetic checks passed");

        public static void CheckYuntuCortexMWideStackTransfers(this IMachine machine, string form)
            => Check(machine, fixture => fixture.CheckWideStackTransfers(form), "Cortex-M33 wide stack transfer checks passed");

        public static void CheckYuntuCortexMStackMove(this IMachine machine, string form)
            => Check(machine, fixture => fixture.CheckStackMove(form), "Cortex-M33 stack move checks passed");

        public static void CheckYuntuCortexMIndexedStackTransfers(this IMachine machine, string form)
            => Check(machine, fixture => fixture.CheckIndexedStackTransfers(form), "Cortex-M33 indexed stack transfer checks passed");

        public static void CheckYuntuCortexMFloatingStackTransfers(this IMachine machine, string form)
            => Check(machine, fixture => fixture.CheckFloatingStackTransfers(machine, form), "Cortex-M33 floating-point stack transfer checks passed");

        public static void CheckYuntuCortexMExceptionStacking(this IMachine machine, string scenario)
            => Check(machine, fixture => fixture.CheckExceptionStacking(scenario), "Cortex-M33 exception stacking limit checks passed");

        public static void CheckYuntuCortexMFloatingExceptionStacking(this IMachine machine, string scenario)
            => Check(machine, fixture => fixture.CheckFloatingExceptionStacking(scenario), "Cortex-M33 floating-point exception stacking checks passed");

        public static void CheckYuntuCortexMFloatingExceptionReturn(this IMachine machine, string scenario)
            => Check(machine, fixture => fixture.CheckFloatingExceptionReturn(scenario), "Cortex-M33 floating-point exception return checks passed");

        public static void CheckYuntuCortexMLazyFloatingPermission(this IMachine machine, string scenario)
            => Check(machine, fixture => fixture.CheckLazyFloatingPermission(scenario), "Cortex-M33 lazy floating-point permission checks passed");

        public static void CheckYuntuCortexMEagerFloatingPermission(this IMachine machine, string scenario)
            => Check(machine, fixture => fixture.CheckEagerFloatingPermission(scenario), "Cortex-M33 eager floating-point permission checks passed");

        public static void CheckYuntuCortexMExceptionStackPrivilege(this IMachine machine, string scenario)
            => Check(machine, fixture => fixture.CheckExceptionStackPrivilege(scenario), "Cortex-M33 exception stack privilege checks passed");

        public static void CheckYuntuCortexMExceptionExclusiveMonitor(this IMachine machine)
            => Check(machine, fixture => fixture.CheckExceptionExclusiveMonitor(), "Cortex-M33 exception exclusive monitor checks passed");

        public static void CheckYuntuCortexMExclusiveAlignment(this IMachine machine)
            => Check(machine, fixture => fixture.CheckExclusiveAlignment(), "Cortex-M33 exclusive alignment checks passed");

        public static void CheckYuntuCortexMResetExclusiveMonitor(this IMachine machine)
            => Check(machine, fixture => fixture.CheckResetExclusiveMonitor(), "Cortex-M33 reset exclusive monitor checks passed");

        public static void CheckYuntuCortexMResetLinkRegister(this IMachine machine)
            => Check(machine, fixture => fixture.CheckResetLinkRegister(), "Cortex-M33 reset link register checks passed");

        public static void CheckYuntuCortexMStackRegisterPrivilege(this IMachine machine)
            => Check(machine, fixture => fixture.CheckStackRegisterPrivilege(), "Cortex-M33 stack register privilege checks passed");

        public static void CheckYuntuCortexMFaultmaskPriority(this IMachine machine)
            => Check(machine, fixture => fixture.CheckFaultmaskPriority(), "Cortex-M33 FAULTMASK priority checks passed");

        public static void CheckYuntuCortexMXpsrInstructions(this IMachine machine)
            => Check(machine, fixture => fixture.CheckXpsrInstructions(), "Cortex-M33 xPSR instruction checks passed");

        public static void CheckYuntuCortexMDspGe(this IMachine machine)
            => Check(machine, fixture => fixture.CheckDspGe(), "Cortex-M33 DSP GE checks passed");

        public static void CheckYuntuCortexMMPURegions(this IMachine machine)
            => Check(machine, fixture => fixture.CheckMPURegions(), "ME05 MPU region count and protection checks passed");

        public static void CheckYuntuCFSRSubwordWrite(this IMachine machine)
            => Check(machine, fixture => fixture.CheckCFSRSubwordWrite(), "ME05 CFSR subword write checks passed");

        private static void Check(IMachine machine, Action<CortexFixture> checks, string successMessage)
        {
            Environment.ExitCode = 1;
            checks(new CortexFixture(machine));
            Console.WriteLine(successMessage);
            Environment.ExitCode = 0;
        }

        private sealed class CortexFixture
        {
            public CortexFixture(IMachine machine)
            {
                bus = machine.SystemBus;
                cpu = (CortexM)machine["sysbus.cpu"];
                nvic = (NVIC)machine["sysbus.nvic"];
            }

            public void CheckWfe()
            {
                WriteResetVector(0x20005000);
                cpu.VectorTableOffset = VectorTable;
                bus.WriteDoubleWord(InterruptEnable, 1);
                cpu.AssembleBlock(ThumbCode, WfeProgram);

                RunFor(100);
                Equal(0, bus.ReadDoubleWord(Result), "the first WFE consumes SEV and the second waits");
                nvic.OnGPIO(0, true);
                RunFor(100);
                Equal(1, bus.ReadDoubleWord(InterruptPending), "masked interrupt becomes pending");
                Equal(0, bus.ReadDoubleWord(Result), "pending IRQ without SEVONPEND leaves WFE asleep");
                bus.WriteDoubleWord(SleepControl, 0x10);
                RunFor(100);
                Equal(0, bus.ReadDoubleWord(Result), "enabling SEVONPEND leaves an existing pending IRQ unchanged");

                nvic.OnGPIO(0, false);
                bus.WriteDoubleWord(InterruptPendingClear, 1);
                nvic.OnGPIO(0, true);
                RunFor(100);
                Equal(1, bus.ReadDoubleWord(InterruptPending), "IRQ becomes pending again");
                Equal(2, bus.ReadDoubleWord(Result), "transition to pending wakes WFE and sets the event register");
                nvic.OnGPIO(0, false);
                nvic.OnGPIO(0, true);
                RunFor(100);
                Equal(2, bus.ReadDoubleWord(Result), "reasserting an already pending IRQ leaves WFE asleep");
                nvic.OnGPIO(0, false);
                bus.WriteDoubleWord(InterruptPendingClear, 1);
                nvic.OnGPIO(0, true);
                RunFor(100);
                Equal(3, bus.ReadDoubleWord(Result), "a second pending transition wakes WFE");
            }

            public void CheckIdentification()
            {
                WriteResetVector(0x20005000);
                bus.WriteDoubleWord(VectorTable + 0x40, Handler | 1);
                bus.WriteDoubleWord(VectorTable + 0x44, (Handler + 6) | 1);
                cpu.VectorTableOffset = VectorTable;
                cpu.AssembleBlock(ThumbCode, IdentificationProgram);
                cpu.AssembleBlock(Handler, IdentificationHandler);
                RunFor(1000);
                CheckWords(Result, 0x410fd214, 0x410fd214, 0x2020, 0x202040, 0x12, 5, 5);
                CheckWords(Result + 28, 0x00000030, 0x00000030, 0x01000000, 0x01000000, 0x01310132, 0x01310132);
            }

            public void CheckInterruptRange()
            {
                const uint nvicBase = 0xe000e000, lastRegisterOffset = 5 * 4, unusedRegisterOffset = 6 * 4;
                const uint iser = 0x100, icer = 0x180, ispr = 0x200, icpr = 0x280, iabr = 0x300, ipr = 0x400, stir = 0xf00;
                const uint lastBit = 1u << 31;
                const int lastLine = 191, unusedLine = 192;
                bus.WriteDoubleWord(nvicBase + iser + lastRegisterOffset, lastBit);
                Equal(lastBit, bus.ReadDoubleWord(nvicBase + iser + lastRegisterOffset), "last external IRQ can be enabled");
                Equal(lastBit, bus.ReadDoubleWord(nvicBase + icer + lastRegisterOffset), "last enable group is readable through ICER");

                bus.WriteDoubleWord(nvicBase + iser + unusedRegisterOffset, 1);
                bus.WriteDoubleWord(nvicBase + ispr + unusedRegisterOffset, 1);
                foreach(var register in new[] { iser, icer, ispr, icpr, iabr })
                {
                    Equal(0, bus.ReadDoubleWord(nvicBase + register + unusedRegisterOffset), $"unused NVIC bitmap at 0x{register + unusedRegisterOffset:x}");
                }
                Equal(0, nvic.ReadDoubleWord(iser + unusedRegisterOffset), "unused enable write also leaves the backing NVIC clear");
                Equal(0, nvic.ReadDoubleWord(ispr + unusedRegisterOffset), "unused pending write also leaves the backing NVIC clear");

                bus.WriteByte(nvicBase + ipr + lastLine, 0xff);
                bus.WriteByte(nvicBase + ipr + unusedLine, 0xff);
                Equal(0xe0, bus.ReadByte(nvicBase + ipr + lastLine), "last priority byte implements all three priority bits");
                Equal(0, bus.ReadByte(nvicBase + ipr + unusedLine), "first unimplemented priority byte reads zero");
                Equal(0, nvic.ReadDoubleWord(ipr + unusedLine), "unused priority write also leaves the backing NVIC clear");

                bus.WriteDoubleWord(nvicBase + stir, lastLine);
                Equal(lastBit, bus.ReadDoubleWord(nvicBase + ispr + lastRegisterOffset), "STIR can pend the last external IRQ");
                Equal((uint)(16 + lastLine), (uint)(nvic.AcknowledgeIRQ() ?? 0), "last external IRQ can be acknowledged");
                Equal(lastBit, bus.ReadDoubleWord(nvicBase + iabr + lastRegisterOffset), "last external IRQ is active");
                nvic.CompleteIRQ(16 + lastLine);
                Equal(0, bus.ReadDoubleWord(nvicBase + iabr + lastRegisterOffset), "last active bit clears on completion");
                bus.WriteDoubleWord(nvicBase + stir, unusedLine);
                Equal(0, nvic.ReadDoubleWord(ispr + unusedRegisterOffset), "STIR ignores the first unimplemented IRQ");

                var receiver = (IGPIOReceiver)nvic;
                receiver.OnGPIO(lastLine, true);
                receiver.OnGPIO(lastLine, false);
                Equal(lastBit, bus.ReadDoubleWord(nvicBase + ispr + lastRegisterOffset), "last GPIO source can pend its IRQ");
                bus.WriteDoubleWord(nvicBase + icpr + lastRegisterOffset, lastBit);
                Equal(0, bus.ReadDoubleWord(nvicBase + ispr + lastRegisterOffset), "last pending bit clears through ICPR");
                receiver.OnGPIO(unusedLine, true);
                receiver.OnGPIO(unusedLine, false);
                Equal(0, nvic.ReadDoubleWord(ispr + unusedRegisterOffset), "first unimplemented GPIO source cannot pend an IRQ");
            }

            public void CheckExternalPending()
            {
                const uint icsr = 0xe000ed04, externalPending = 1u << 22, vectorPendingMask = 0x1ffu << 12;
                const uint pendSvSet = 1u << 28, pendSvClear = 1u << 27, sysTickSet = 1u << 26, sysTickClear = 1u << 25;
                const uint firstIrq = 1u << 5, lastIrq = 1u << 31, lastRegisterOffset = 5 * 4;
                const int lastLine = 191;

                bus.WriteDoubleWord(icsr, externalPending);
                Equal(0, bus.ReadDoubleWord(icsr) & externalPending, "ISRPENDING is read-only");

                bus.WriteDoubleWord(InterruptPending, firstIrq);
                Equal(externalPending, bus.ReadDoubleWord(icsr) & (externalPending | vectorPendingMask),
                    "pending disabled IRQ sets ISRPENDING without supplying a pending vector");
                WriteResetVector(0x20005000);
                cpu.VectorTableOffset = VectorTable;
                cpu.AssembleBlock(ThumbCode, $@"
ldr r0, =0x{icsr:x}
ldr r1, [r0]
ldr r0, =0x{Result:x}
str r1, [r0]
b .
");
                RunFor(100);
                Equal(externalPending, bus.ReadDoubleWord(Result) & (externalPending | vectorPendingMask),
                    "Thumb reads ISRPENDING while the IRQ is disabled");

                var receiver = (IGPIOReceiver)nvic;
                receiver.OnGPIO(lastLine, true);
                receiver.OnGPIO(lastLine, false);
                bus.WriteDoubleWord(InterruptPendingClear, firstIrq);
                Equal(externalPending, bus.ReadDoubleWord(icsr) & externalPending, "last IRQ group keeps ISRPENDING set");
                bus.WriteDoubleWord(InterruptPendingClear + lastRegisterOffset, lastIrq);
                Equal(0, bus.ReadDoubleWord(icsr) & externalPending, "clearing the last pending IRQ clears ISRPENDING");

                bus.WriteDoubleWord(icsr, pendSvSet | sysTickSet);
                Equal(pendSvSet | sysTickSet, bus.ReadDoubleWord(icsr) & (externalPending | pendSvSet | sysTickSet),
                    "pending PendSV and SysTick retain their own bits");
                bus.WriteDoubleWord(icsr, pendSvClear | sysTickClear);
            }

            public void CheckPendingWhileActive()
            {
                const uint icsr = 0xe000ed04, trigger = 0xe000ef00, priorities = 0xe000e400, pendSVPriority = 0xe000ed22;
                const uint lastGroup = 5 * 4, lastBit = 1u << 31, pendSV = 1u << 28, externalPending = 1u << 22;
                const uint aircr = 0xe000ed0c, returnToBase = 1u << 11, nmiPending = 1u << 31;
                const uint queuedHandler = 0x20000500, nmiHandler = 0x20000600;
                // STIR supplies the external requests without relying on a physical interrupt source.
                WriteResetVector(0x20005000);
                bus.WriteDoubleWord(VectorTable + 2 * 4, nmiHandler | 1);
                bus.WriteDoubleWord(VectorTable + 16 * 4, Handler | 1);
                foreach(var vector in new uint[] { 14, 39, 207 })
                {
                    bus.WriteDoubleWord(VectorTable + vector * 4, queuedHandler | 1);
                }
                cpu.VectorTableOffset = VectorTable;
                cpu.AssembleBlock(ThumbCode, "b .");
                cpu.AssembleBlock(Handler, $@"
ldr r0, =0x{icsr:x}
ldr r1, =0x{Result:x}
ldr r2, [r1, #12]
adds r2, #1
str r2, [r1, #12]
observe:
ldr r2, [r0]
str r2, [r1]
ldr r2, [r1, #4]
cmp r2, #0
beq observe
bx lr");
                cpu.AssembleBlock(queuedHandler, $@"
ldr r0, =0x{Result:x}
ldr r1, [r0, #8]
lsls r1, r1, #8
mrs r2, ipsr
orrs r1, r2
str r1, [r0, #8]
bx lr");
                cpu.AssembleBlock(nmiHandler, $@"
ldr r0, =0x{icsr:x}
ldr r1, =0x{Result:x}
ldr r2, [r0]
str r2, [r1, #16]
bx lr");
                RunFor(10);
                // PRIGROUP=5 gives 0x40 and 0x60 the same group priority but different subpriorities.
                bus.WriteDoubleWord(aircr, 0x05fa0500);
                Equal(5, (bus.ReadDoubleWord(aircr) >> 8) & 7, "one implemented priority bit selects subpriority");
                bus.WriteByte(priorities + 23, 0x80);
                bus.WriteByte(priorities + 191, 0x80);
                bus.WriteByte(pendSVPriority, 0x60);
                bus.WriteDoubleWord(InterruptEnable, 1 | (1u << 23));
                bus.WriteDoubleWord(InterruptEnable + lastGroup, lastBit);
                bus.WriteDoubleWord(trigger, 0);
                ExpectPending(0, "IRQ0 entered");
                bus.WriteDoubleWord(trigger, 191);
                ExpectPending(207, "IRQ191 waits behind IRQ0");
                bus.WriteDoubleWord(trigger, 23);
                ExpectPending(39, "IRQ23 wins a priority tie with IRQ191");
                bus.WriteDoubleWord(icsr, pendSV);
                ExpectPending(14, "PendSV outranks both external requests");
                bus.WriteByte(priorities + 191, 0x40);
                ExpectPending(207, "IRQ191 wins over PendSV on subpriority");
                bus.WriteDoubleWord(icsr, nmiPending);
                ExpectPending(207, "IRQ0 resumes with the same pending vector after NMI");
                var nested = bus.ReadDoubleWord(Result + 16);
                Equal(2, nested & (returnToBase | 0x1ff), "nested NMI sees IRQ0 underneath it");
                Equal(207, (nested >> 12) & 0x1ff, "NMI sees IRQ191 waiting behind IRQ0");
                bus.WriteDoubleWord(0xe000e180 + lastGroup, lastBit);
                ExpectPending(14, "a disabled IRQ191 remains pending but cannot win");
                bus.WriteDoubleWord(InterruptEnable + lastGroup, lastBit);
                ExpectPending(207, "re-enabling IRQ191 restores it without another edge");
                bus.WriteDoubleWord(trigger, 0);
                ExpectPending(16, "IRQ0 is active and pending without preempting itself");
                Equal(1, bus.ReadDoubleWord(InterruptPending) & 1, "IRQ0 also appears in ISPR");
                bus.WriteDoubleWord(InterruptPendingClear, 1);
                ExpectPending(207, "clearing the second IRQ0 leaves its handler active");
                Equal(0, bus.ReadDoubleWord(InterruptPending) & 1, "IRQ0 no longer appears in ISPR");
                bus.WriteDoubleWord(Result + 4, 1);
                RunFor(100);
                Equal(1, bus.ReadDoubleWord(Result + 12), "IRQ0 ran exactly once");
                Equal(0xcf0e27, bus.ReadDoubleWord(Result + 8), "IRQ191, PendSV and IRQ23 run in the advertised order");
                Equal(0, bus.ReadDoubleWord(icsr) & (externalPending | 0x1ff1ff), "all handlers returned and nothing is pending");
                if(nvic.IRQ.IsSet || nvic.MaskedInterruptPresent)
                {
                    throw new RecoverableException("NVIC signals remain asserted after the last return");
                }

                void ExpectPending(uint vector, string description)
                {
                    RunFor(10);
                    var state = bus.ReadDoubleWord(Result);
                    Equal(returnToBase | 16, state & (returnToBase | 0x1ff), $"{description}: only IRQ0 is active");
                    Equal(vector, (state >> 12) & 0x1ff, $"{description}: VECTPENDING");
                    Equal(vector == 0 ? 0u : externalPending, state & externalPending, $"{description}: ISRPENDING");
                    Equal(0, bus.ReadDoubleWord(Result + 8), $"{description}: no premature exception entry");
                    if(nvic.IRQ.IsSet || nvic.MaskedInterruptPresent)
                    {
                        throw new RecoverableException($"{description}: pending interrupt cannot preempt IRQ0");
                    }
                }
            }

            public void CheckSystemPendingClear()
            {
                const uint icsr = 0xe000ed04, shcsr = 0xe000ed24;
                const uint pendSvSet = 1u << 28, pendSvClear = 1u << 27, sysTickSet = 1u << 26, sysTickClear = 1u << 25;
                const uint nmiSet = 1u << 31, nmiClear = 1u << 30;
                const uint usageFaultEnable = 1u << 18, usageFaultPending = 1u << 12;

                void ExpectIRQ(bool asserted, string description)
                {
                    if(nvic.IRQ.IsSet != asserted)
                    {
                        throw new RecoverableException(description);
                    }
                    if(nvic.MaskedInterruptPresent != asserted)
                    {
                        throw new RecoverableException($"{description}: the WFI pending signal was stale");
                    }
                }

                bus.WriteDoubleWord(icsr, sysTickSet);
                ExpectIRQ(true, "pending SysTick asserts the IRQ output");
                bus.WriteDoubleWord(icsr, sysTickClear);
                ExpectIRQ(false, "clearing the sole pending SysTick releases the IRQ output immediately");

                bus.WriteDoubleWord(icsr, pendSvSet);
                ExpectIRQ(true, "pending PendSV asserts the IRQ output");
                bus.WriteDoubleWord(icsr, pendSvClear);
                ExpectIRQ(false, "clearing the sole pending PendSV releases the IRQ output immediately");

                bus.WriteDoubleWord(icsr, nmiSet);
                ExpectIRQ(true, "pending NMI asserts the IRQ output");
                bus.WriteDoubleWord(icsr, nmiClear);
                ExpectIRQ(false, "clearing the sole pending NMI releases the IRQ output immediately");
                Equal(0, bus.ReadDoubleWord(icsr) & nmiSet, "PENDNMICLR clears the NMI pending latch");

                bus.WriteDoubleWord(shcsr, usageFaultEnable);
                bus.WriteDoubleWord(shcsr, usageFaultEnable | usageFaultPending);
                ExpectIRQ(true, "pending UsageFault asserts the IRQ output");
                bus.WriteDoubleWord(shcsr, usageFaultEnable);
                ExpectIRQ(false, "clearing the sole pending UsageFault releases the IRQ output immediately");
                Equal(usageFaultEnable, bus.ReadDoubleWord(shcsr) & (usageFaultEnable | usageFaultPending),
                    "clearing UsageFault pending preserves its enable bit");

                bus.WriteDoubleWord(InterruptEnable, 1);
                bus.WriteDoubleWord(InterruptPending, 1);
                bus.WriteDoubleWord(icsr, nmiSet | pendSvSet | sysTickSet);
                bus.WriteDoubleWord(icsr, nmiClear | pendSvClear | sysTickClear);
                ExpectIRQ(true, "an enabled external pending IRQ keeps the IRQ output asserted");
                Equal(0, bus.ReadDoubleWord(icsr) & (nmiSet | pendSvSet | sysTickSet), "all three system pend bits clear");
                bus.WriteDoubleWord(InterruptPendingClear, 1);
                ExpectIRQ(false, "clearing the remaining external pending IRQ releases the IRQ output");
            }

            public void CheckExternalInterruptReturn()
            {
                const uint clearEnable = 0xe000e180, active = 0xe000e300, gate = Result + 4;
                WriteResetVector(0x20005000);
                bus.WriteDoubleWord(VectorTable + 0x40, Handler | 1);
                cpu.VectorTableOffset = VectorTable;
                cpu.AssembleBlock(ThumbCode, "b .");
                cpu.AssembleBlock(Handler, $@"
ldr r0, =0x{Result:x}
ldr r1, [r0]
adds r1, #1
str r1, [r0]
wait_for_release:
ldr r2, [r0, #4]
cmp r1, r2
bhi wait_for_release
bx lr
");
                RunFor(100);

                var source = new GPIO();
                source.Connect(nvic, 0);
                bus.WriteDoubleWord(InterruptEnable, 1);
                source.Set();
                bus.WriteDoubleWord(InterruptPendingClear, 1);
                Equal(1, bus.ReadDoubleWord(InterruptPending), "ICPR leaves an asserted level-sensitive IRQ pending");

                RunFor(100);
                Equal(1, bus.ReadDoubleWord(Result), "the first IRQ handler entry");
                Equal(1, bus.ReadDoubleWord(active), "IRQ becomes active on first exception entry");
                Equal(0, bus.ReadDoubleWord(InterruptPending), "exception entry consumes the pending state");

                bus.WriteDoubleWord(gate, 1);
                RunFor(100);
                Equal(2, bus.ReadDoubleWord(Result), "the held IRQ level causes a second handler entry");
                Equal(1, bus.ReadDoubleWord(active), "IRQ is active during the second handler entry");
                source.Unset();
                bus.WriteDoubleWord(gate, 2);
                RunFor(100);
                Equal(2, bus.ReadDoubleWord(Result), "deassertion before exception return ends the interrupt");
                Equal(0, bus.ReadDoubleWord(active), "exception return clears the active state");
                Equal(0, bus.ReadDoubleWord(InterruptPending), "no pend remains after deassertion");

                bus.WriteDoubleWord(clearEnable, 1);
                source.Set();
                RunFor(1);
                source.Unset();
                Equal(1, bus.ReadDoubleWord(InterruptPending), "a pulse remains pending while the line is disabled");
                bus.WriteDoubleWord(InterruptEnable, 1);
                bus.WriteDoubleWord(gate, 3);
                RunFor(100);
                Equal(3, bus.ReadDoubleWord(Result), "the pulse is latched and raises a single handler entry");
                Equal(0, bus.ReadDoubleWord(active), "the pulse handler finishes");
                Equal(0, bus.ReadDoubleWord(InterruptPending), "the completed pulse leaves no pend");
            }

            public void CheckBasepri()
            {
                WriteResetVector(0x20005000);
                bus.WriteDoubleWord(VectorTable + 0x40, Handler | 1);
                cpu.VectorTableOffset = VectorTable;
                cpu.AssembleBlock(ThumbCode, BasepriProgram);
                cpu.AssembleBlock(Handler, BasepriHandler);
                RunFor(1000);
                CheckWords(Result, 0, 0x40, 0x40, 0, 0x20, 0x20, 0, 0x81);
            }

            public void CheckExternalNMI(IMachine machine)
            {
                const ulong cimControl = 0x4007b000, pctrlD3 = 0x4001500c, icsr = 0xe000ed04;
                const uint wicEnable = 1, nmiEnable = 2, alt6 = 6 << 8, alt7 = 7 << 8;
                const uint nmiPending = 1u << 31;
                const int nmiPin = 3;
                var portD = (IGPIOReceiver)machine["sysbus.gpiod"];
                portD.OnGPIO(nmiPin, true);
                WriteResetVector(0x20005000);
                bus.WriteDoubleWord(VectorTable + 8, Handler | 1);
                cpu.VectorTableOffset = VectorTable;
                cpu.AssembleBlock(ThumbCode, $@"
cpsid i
ldr r0, ={SleepControl}
movs r1, #4
str r1, [r0]
wfi
ldr r0, ={Result + 8}
movs r1, #1
str r1, [r0]
b .
");
                cpu.AssembleBlock(Handler, $@"
ldr r0, ={Result}
ldr r1, [r0]
adds r1, #1
str r1, [r0]
mrs r1, ipsr
str r1, [r0, #4]
bx lr
");
                machine.ScheduleAction(TimeInterval.FromMicroseconds(2u), _ => { });
                RunFor(100);
                Equal(1, nvic.InDeepSleep.IsSet ? 1u : 0u, "guest enters DeepSleep");
                Equal(wicEnable, bus.ReadDoubleWord(cimControl), "NMIEN resets clear");
                bus.WriteDoubleWord(pctrlD3, alt7);
                PulsePD3();
                Equal(0, bus.ReadDoubleWord(icsr) & nmiPending, "NMIEN gates the pin");

                bus.WriteDoubleWord(pctrlD3, alt6);
                bus.WriteDoubleWord(cimControl, wicEnable | nmiEnable);
                PulsePD3();
                Equal(0, bus.ReadDoubleWord(icsr) & nmiPending, "ALT6 disconnects NMI_b");
                RunFor(100);
                Equal(0, bus.ReadDoubleWord(Result + 8), "the disabled routes leave WFI asleep");

                bus.WriteDoubleWord(pctrlD3, alt7);
                PulsePD3();
                Equal(nmiPending, bus.ReadDoubleWord(icsr) & nmiPending, "PD3 assertion latches the NMI");
                RunFor(100);
                CheckWords(Result, 1, 2, 1);
                Equal(0, nvic.InDeepSleep.IsSet ? 1u : 0u, "NMI wakes DeepSleep with PRIMASK set");

                portD.OnGPIO(nmiPin, false);
                RunFor(20);
                var activeCount = bus.ReadDoubleWord(Result);
                if(activeCount <= 2)
                {
                    throw new RecoverableException("A held NMI_b did not re-pend after exception return");
                }
                bus.WriteDoubleWord(cimControl, wicEnable);
                RunFor(20);
                var finalCount = bus.ReadDoubleWord(Result);
                RunFor(20);
                Equal(finalCount, bus.ReadDoubleWord(Result), "clearing NMIEN releases a held pin");
                Equal(0, bus.ReadDoubleWord(icsr) & nmiPending, "held pin no longer re-pends");

                bus.WriteDoubleWord(icsr, nmiPending);
                RunFor(20);
                Equal(finalCount + 1, bus.ReadDoubleWord(Result), "software NMI bypasses the pin gate");

                void PulsePD3()
                {
                    portD.OnGPIO(nmiPin, false);
                    portD.OnGPIO(nmiPin, true);
                }
            }

            public void CheckCIMIdentity(IMachine machine, bool hasUID)
            {
                const uint dieInfo = 0x4007b040, chipInfo = 0x4007b044, uid0 = 0x4007b048;
                const uint expectedDie = 0x01140000, expectedChip = 0x3fa88a02;
                const uint rcuStatus = 0x4007f000, aircr = 0xe000ed0c;
                var expected = hasUID ? new[] { 0x03020100u, 0x07060504u, 0x0b0a0908u, 0x0f0e0d0cu } : new uint[4];
                const uint identity = Result + 0x20, ready = identity + 0x10;
                WriteResetVector(0x20005000);
                cpu.VectorTableOffset = VectorTable;
                cpu.AssembleBlock(ThumbCode, $@"
ldr r0, ={uid0}
ldmia r0!, {{r1-r4}}
ldr r5, ={Result}
stmia r5!, {{r1-r4}}
ldr r0, ={uid0}
movs r1, #0xff
mov r2, r1
mov r3, r1
mov r4, r1
stmia r0!, {{r1-r4}}
ldr r0, ={uid0}
ldmia r0!, {{r1-r4}}
stmia r5!, {{r1-r4}}
ldr r0, ={dieInfo}
ldr r1, [r0]
ldr r2, [r0, #4]
stmia r5!, {{r1, r2}}
mvns r1, r1
mvns r2, r2
str r1, [r0]
str r2, [r0, #4]
ldr r1, [r0]
ldr r2, [r0, #4]
stmia r5!, {{r1, r2}}
movs r0, #1
str r0, [r5]
b .
");
                RunFor(100);
                Equal(1, bus.ReadDoubleWord(ready), "guest completed the CIM identity reads");
                CheckWords(Result, expected);
                CheckWords(Result + 0x10, expected);
                CheckWords(identity, expectedDie, expectedChip, expectedDie, expectedChip);
                CheckIdentityRegisters();

                machine.MachineReset += HaltAfterReset;
                try
                {
                    bus.WriteDoubleWord(rcuStatus, bus.ReadDoubleWord(rcuStatus));
                    bus.WriteDoubleWord(aircr, 0x05fa0004);
                    RunFor(100);
                    Equal(0x100, bus.ReadDoubleWord(rcuStatus), "SYSRESETREQ executed");
                    CheckIdentityRegisters();
                    machine.Reset();
                    Equal(1, bus.ReadDoubleWord(rcuStatus), "cold reset executed");
                    CheckIdentityRegisters();
                }
                finally
                {
                    machine.MachineReset -= HaltAfterReset;
                }

                void CheckIdentityRegisters()
                {
                    Equal(expectedDie, bus.ReadDoubleWord(dieInfo), "ME0 die identification");
                    Equal(expectedChip, bus.ReadDoubleWord(chipInfo), "ME0 device and package identification");
                    CheckWords(uid0, expected);
                }

                void HaltAfterReset(IMachine _) => cpu.IsHalted = true;
            }

            public void CheckFPUInterrupt(IMachine machine)
            {
                const ulong fpuInterruptEnable = 0x4007b010, cpacr = 0xe000ed88, actlr = 0xe000e008;
                const uint irq = 1u << 17, mask = 0x3f, disableOutputs = 1u << 10;
                const uint divideByZero = 2;
                const string divide = @"
ldr r0, =0x3f800000
vmov s0, r0
movs r0, #0
vmov s1, r0
vdiv.f32 s2, s0, s1
";
                WriteResetVector(0x20005000);
                cpu.VectorTableOffset = VectorTable;
                bus.WriteDoubleWord(VectorTable + (16 + 17) * sizeof(uint), Handler | 1);
                bus.WriteDoubleWord(cpacr, 0xf << 20);
                Equal(0, bus.ReadDoubleWord(fpuInterruptEnable), "FPUIE starts disabled");
                bus.WriteDoubleWord(fpuInterruptEnable, uint.MaxValue);
                Equal(mask, bus.ReadDoubleWord(fpuInterruptEnable), "FPUIE exposes its six documented mask bits");

                foreach(var (flag, enable) in new[] { (1u, 1u), (2u, 2u), (4u, 8u), (8u, 4u), (0x10u, 0x20u), (0x80u, 0x10u) })
                {
                    bus.WriteDoubleWord(fpuInterruptEnable, mask ^ enable);
                    RunGuest($"cpsid i\nmovs r0, #{flag}\nvmsr fpscr, r0");
                    CheckPending(0, "a masked cumulative flag does not assert IRQ17");
                    bus.WriteDoubleWord(fpuInterruptEnable, enable);
                    CheckPending(irq, "enabling an existing flag asserts IRQ17");
                    bus.WriteDoubleWord(InterruptPendingClear, irq);
                    CheckPending(irq, "ICPR cannot clear an asserted FPU interrupt");
                    RunGuest("movs r0, #0\nvmsr fpscr, r0");
                    bus.WriteDoubleWord(InterruptPendingClear, irq);
                    CheckPending(0, "clearing FPSCR releases IRQ17");
                }

                bus.WriteDoubleWord(fpuInterruptEnable, 0x20);
                RunGuest(@"
ldr r0, =0x3fc00000
vmov s0, r0
vrintz.f32 s1, s0
");
                CheckPending(0, "non-exact rounding suppresses the inexact output");
                RunGuest(@"
ldr r0, =0x3f800000
vmov s0, r0
ldr r0, =0x40400000
vmov s1, r0
vdiv.f32 s2, s0, s1
");
                CheckPending(irq, "one divided by three asserts the inexact output");
                RunGuest("movs r0, #0\nvmsr fpscr, r0");
                bus.WriteDoubleWord(InterruptPendingClear, irq);

                bus.WriteDoubleWord(fpuInterruptEnable, divideByZero);
                bus.WriteDoubleWord(actlr, disableOutputs);
                RunGuest(divide);
                CheckPending(0, "FPEXCODIS suppresses the arithmetic exception output");
                bus.WriteDoubleWord(actlr, 0);
                CheckPending(irq, "clearing FPEXCODIS exposes the accumulated exception");
                RunGuest("movs r0, #0\nvmsr fpscr, r0");
                bus.WriteDoubleWord(InterruptPendingClear, irq);
                CheckPending(0, "software clears the previous divide-by-zero");

                cpu.AssembleBlock(Handler, $@"
ldr r0, ={Result}
ldr r1, [r0]
str r1, [r0, #4]
mrs r1, ipsr
str r1, [r0, #8]
ldr r0, ={fpuInterruptEnable}
movs r1, #0
str r1, [r0]
bx lr
");
                bus.WriteDoubleWord(fpuInterruptEnable, 0);
                bus.WriteDoubleWord(InterruptEnable, irq);
                RunGuest($@"ldr r0, ={fpuInterruptEnable}
movs r1, #{divideByZero}
str r1, [r0]
cpsie i
{divide}
ldr r0, ={Result}
movs r1, #1
str r1, [r0]");
                CheckWords(Result, 1, 0, 33);
                Equal(0, bus.ReadDoubleWord(fpuInterruptEnable), "the IRQ17 handler disabled its source");
                CheckPending(0, "completed handler leaves IRQ17 clear");

                bus.WriteDoubleWord(actlr, disableOutputs);
                bus.WriteDoubleWord(fpuInterruptEnable, mask);
                machine.Reset();
                cpu.IsHalted = true;
                Equal(0, bus.ReadDoubleWord(actlr), "reset clears FPEXCODIS");
                Equal(0, bus.ReadDoubleWord(fpuInterruptEnable), "reset disables the FPU output masks");
                CheckPending(0, "reset clears IRQ17");

                cpu.VectorTableOffset = VectorTable;
                bus.WriteDoubleWord(cpacr, 0xf << 20);
                bus.WriteDoubleWord(fpuInterruptEnable, divideByZero);
                cpu.IsHalted = false;
                RunGuest("cpsid i\n" + divide);
                CheckPending(irq, "divide-by-zero is asserted before saving");

                var manager = EmulationManager.Instance;
                if(!manager.CurrentEmulation.TryGetMachineName(machine, out var name))
                {
                    throw new RecoverableException("FPU IRQ test machine has no name");
                }
                var snapshot = Path.Combine(Path.GetTempPath(), $"ipk-fpu-{Guid.NewGuid():N}.save");
                try
                {
                    manager.Save(snapshot);
                    manager.Load(snapshot);
                    if(!manager.CurrentEmulation.TryGetMachineByName(name, out var restored))
                    {
                        throw new RecoverableException("FPU IRQ test machine is absent from the snapshot");
                    }
                    var restoredBus = restored.SystemBus;
                    var restoredCPU = (CortexM)restored["sysbus.cpu"];
                    restoredBus.WriteDoubleWord(InterruptPendingClear, irq);
                    Equal(irq, restoredBus.ReadDoubleWord(InterruptPending) & irq, "snapshot preserves the asserted IRQ17 level");
                    restoredCPU.AssembleBlock(ThumbCode, ".fpu fpv5-sp-d16\nmovs r0, #0\nvmsr fpscr, r0\nb .");
                    restoredCPU.PC = ThumbCode;
                    RunFor(30);
                    restoredBus.WriteDoubleWord(InterruptPendingClear, irq);
                    Equal(0, restoredBus.ReadDoubleWord(InterruptPending) & irq, "restored native callback releases IRQ17");
                }
                finally
                {
                    File.Delete(snapshot);
                }

                void RunGuest(string code)
                {
                    cpu.AssembleBlock(ThumbCode, ".fpu fpv5-sp-d16\n" + code + "\nb .");
                    cpu.SP = 0x20005000;
                    cpu.PC = ThumbCode;
                    RunFor(30);
                }

                void CheckPending(uint expected, string description)
                    => Equal(expected, bus.ReadDoubleWord(InterruptPending) & irq, description);
            }

            public void CheckStackLimit(string scenario)
            {
                var (instruction, usageEnable, exception, hfsr) = scenario switch
                {
                    "sub-usagefault" => ("sub sp, #36", 0x40000u, 6u, 0u),
                    "push-usagefault" => ("push {r0-r7, lr}", 0x40000u, 6u, 0u),
                    "sub-hardfault" => ("sub sp, #36", 0u, 3u, 0x40000000u),
                    _ => throw new RecoverableException($"Unknown stack limit scenario '{scenario}'"),
                };

                RunStackLimitCheck(instruction, usageEnable, exception, hfsr);
            }

            public void CheckStackArithmetic(string form)
            {
                var instruction = form switch
                {
                    "plain-immediate" => "subw sp, sp, #36",
                    "modified-immediate" => "sub.w sp, sp, #36",
                    "flag-setting" => "subs.w sp, sp, #36",
                    "shifted-register" => "sub.w sp, sp, r6, lsl #2",
                    "negative-addend" => "add.w sp, sp, r5",
                    "short-negative-addend" => "add sp, r5",
                    _ => throw new RecoverableException($"Unknown stack arithmetic form '{form}'"),
                };

                RunStackLimitCheck(instruction, 0x40000, 6, 0, StackArithmeticProgram);
                CheckWords(Result + 36, 0x20003ffc, 0x20004000, 0x20004000, 0x20004000);
                Equal(0x80000000, bus.ReadDoubleWord(Result + 52) & 0xf0000000, "stacked NZCV from before the fault");
                Equal(0x20000000, bus.ReadDoubleWord(Result + 56) & 0xf0000000, "successful SUBS updates NZCV");
                Equal(0x20004000, bus.ReadDoubleWord(Result + 60), "ADDW may bring PSP up to its limit");
            }

            public void CheckStackMove(string form)
            {
                var (instruction, selectMsp) = form switch
                {
                    "narrow-psp" => ("mov sp, r5", false),
                    "wide-psp" => ("mov.w sp, r5", false),
                    "wide-msp" => ("mov.w sp, r5", true),
                    _ => throw new RecoverableException($"Unknown stack move form '{form}'"),
                };

                var setup = selectMsp ? StackMoveProgram + StackMoveUseMspProgram : StackMoveProgram;
                RunStackLimitCheck(instruction, 0x40000, 6, 0, setup);
                CheckWords(Result + 36, 0x20004000, 0x20004020, 0x20003ffc);
            }

            public void CheckIndexedStackTransfers(string form)
            {
                var instruction = form switch
                {
                    "store-byte" => "strb r8, [sp, #-36]!",
                    "load-signed-halfword" => "ldrsh r8, [sp], #-36",
                    "store-doubleword" => "strd r8, r9, [sp, #-36]!",
                    "load-doubleword" => "ldrd r8, r9, [sp], #-36",
                    _ => throw new RecoverableException($"Unknown indexed stack transfer form '{form}'"),
                };
                bus.WriteDoubleWord(0x20004020, 0x12345678);
                bus.WriteDoubleWord(0x20004024, 0x87654321);
                RunStackLimitCheck(instruction, 0x40000, 6, 0, IndexedStackTransferProgram);

                CheckWords(Result + 36, 0x20004000, 0xd4, 0xffffc3d4, 0xa1b2c3d4);
                CheckWords(Result + 56, 0x11223344, 0x20004020, 0x20003ff0);
                Equal(0xd4, bus.ReadByte(0x20003ff0), "GPR base writeback does not use PSPLIM");
                Equal(0xa1b2c3d4, (uint)cpu.GetRegister(8).RawValue, "faulting access preserves R8");
                Equal(0x11223344, (uint)cpu.GetRegister(9).RawValue, "faulting access preserves R9");
            }

            public void CheckFloatingStackTransfers(IMachine machine, string form)
            {
                var instruction = form switch
                {
                    "vpush" => "vpush {s0-s8}",
                    "vpop" => "vpop {s0}",
                    _ => throw new RecoverableException($"Unknown floating-point stack transfer form '{form}'"),
                };

                var setup = FloatingStackTransferProgram;
                if(form == "vpop")
                {
                    // Preserve room for the fault frame while one word of writeback wraps PSP to zero.
                    bus.Register(new MappedMemory(machine, 0x1000), new BusPointRegistration(0xfffff000));
                    bus.WriteDoubleWord(0xfffffffc, 0xdeadbeef);
                    setup += FloatingStackWrapProgram;
                }
                RunStackLimitCheck(".fpu fpv5-sp-d16\n" + instruction, 0x40000, 6, 0, setup);

                CheckWords(Result + 36, 0x20004000, 0x11223344, 0x55667788, 2);
                Equal(0x11223344, (uint)cpu.GetRegister((int)CortexMRegisters.S0).RawValue, "faulting access preserves S0");
            }

            public void CheckWideStackTransfers(string form)
            {
                if(form == "push-multiple")
                {
                    RunStackLimitCheck("push.w {r0-r8}", 0x40000, 6, 0, WideStackTransferProgram);
                    CheckWords(Result + 36, 0x20004000, 0x11223344, 0x55667788, 0x20004000);
                    CheckWords(Result + 56, 0x55667788, 0x55667788, 0x20004020);
                    return;
                }

                var (instruction, initialPsp) = form switch
                {
                    "pop-multiple" => ("pop.w {r8,r9}", 0x20003ff4u),
                    "push-single" => ("push.w {r8}", 0x20004000u),
                    "pop-single" => ("pop.w {r8}", 0x20003ff8u),
                    _ => throw new RecoverableException($"Unknown wide stack transfer form '{form}'"),
                };

                const uint stackLimit = 0x20004000, basicFrameBytes = 0x20, sentinel = 0x77777777;
                const uint shcsr = 0xe000ed24, hfsr = 0xe000ed2c, stackOverflow = 1u << 20;
                const uint usageFaultActive = 1u << 3, usageFaultPending = 1u << 12, usageFaultEnable = 1u << 18;
                var frameStart = (initialPsp & ~7u) - basicFrameBytes;
                SetUpStackLimitVectors();
                for(var address = frameStart; address < stackLimit; address += sizeof(uint))
                {
                    bus.WriteDoubleWord(address, sentinel);
                }
                cpu.AssembleBlock(ThumbCode, NearLimitStackTransferProgram.Replace("INITIAL_PSP", $"0x{initialPsp:x}"));
                cpu.AssembleBlock(FaultingCode, StackLimitFault.Replace("FAULTING_INSTRUCTION", instruction));
                cpu.AssembleBlock(Handler, "b .");
                RunFor(1000);

                // Stacking the first UsageFault also crosses PSPLIM, leaving it active and pending on entry.
                Equal(6, (uint)cpu.CPSR.RawValue & 0x1ff, "IPSR identifies the active UsageFault handler");
                Equal(usageFaultEnable | usageFaultActive | usageFaultPending, bus.ReadDoubleWord(shcsr),
                    "SHCSR reports UsageFault enabled, active and pending");
                Equal(stackOverflow, bus.ReadDoubleWord(ConfigurableFaultStatus), "CFSR.STKOF");
                Equal(0, bus.ReadDoubleWord(hfsr), "the stacking fault does not escalate to HardFault");
                Equal(stackLimit, (uint)cpu.GetRegister((int)CortexMRegisters.PSPCURR).RawValue, "PSP stops at PSPLIM");
                Equal(0, bus.ReadDoubleWord(Result + 28), "instruction after the fault was not reached");
                Equal(0x11223344, (uint)cpu.GetRegister(8).RawValue, "no destination register update");
                for(var address = frameStart; address < stackLimit; address += sizeof(uint))
                {
                    Equal(sentinel, bus.ReadDoubleWord(address), $"word below PSPLIM at 0x{address:x8} remains intact");
                }
            }

            private void RunStackLimitCheck(string instruction, uint usageEnable, uint exception, uint hfsr, string beforeFault = "")
            {
                SetUpStackLimitVectors();
                // The pre-fault PSP leaves exactly one basic exception frame above PSPLIM.
                cpu.AssembleBlock(ThumbCode, StackLimitProgram.Replace("USAGE_ENABLE", $"0x{usageEnable:x}").Replace("BEFORE_FAULT", beforeFault));
                cpu.AssembleBlock(FaultingCode, StackLimitFault.Replace("FAULTING_INSTRUCTION", instruction));
                cpu.AssembleBlock(Handler, StackLimitHandler);
                RunFor(1000);
                CheckWords(Result, 0x20003f80, 0x20004000, 0x20004000, exception, 0x100000, hfsr, FaultingCode, 0, 0xa7);
                Equal(0x77777777, bus.ReadDoubleWord(StackLimitGuard + 4), "word below PSPLIM remains intact");
            }

            private void SetUpStackLimitVectors()
            {
                WriteResetVector(0x20006000);
                bus.WriteDoubleWord(VectorTable + 0x0c, Handler | 1);
                bus.WriteDoubleWord(VectorTable + 0x18, Handler | 1);
                bus.WriteDoubleWord(StackLimitGuard + 4, 0x77777777);
                cpu.VectorTableOffset = VectorTable;
            }

            public void CheckExceptionStacking(string scenario)
            {
                var (usePsp, stack, priority, usageEnable, exception, cfsr, hfsr, pending, shcsr) = scenario switch
                {
                    "PSP" => (true, 0x20004018u, 0xa0u, 0x40000u, 6u, 0x100000u, 0u, 1u, 0x40008u),
                    "MSP" => (false, 0x20004018u, 0xa0u, 0x40000u, 6u, 0x100000u, 0u, 1u, 0x40008u),
                    "HardFault" => (true, 0x20004018u, 0xa0u, 0u, 3u, 0x100000u, 0x40000000u, 1u, 4u),
                    "deferred" => (true, 0x20004018u, 0u, 0x40000u, 16u, 0x100000u, 0u, 0u, 0x41000u),
                    "exact" => (true, 0x20004020u, 0xa0u, 0x40000u, 16u, 0u, 0u, 0u, 0x40000u),
                    "aligned" => (true, 0x20004024u, 0xa0u, 0x40000u, 16u, 0u, 0u, 0u, 0x40000u),
                    _ => throw new RecoverableException($"Unknown exception stacking scenario '{scenario}'"),
                };

                bus.WriteDoubleWord(StackLimitGuard, 0x11223344);
                bus.WriteDoubleWord(StackLimitGuard + 4, 0x55667788);
                bus.WriteDoubleWord(StackLimitGuard + 8, 0x99aabbcc);
                var (msp, psp) = usePsp ? (0x20006000u, 0x20004000u) : (0x20004000u, 0x20005000u);
                RunExceptionStacking(usePsp, stack, priority, usageEnable);
                CheckWords(Result, exception, cfsr, hfsr, msp, psp, pending, shcsr);
                CheckWords(StackLimitGuard, 0x11223344, 0x55667788, cfsr == 0 ? InterruptPending : 0x99aabbcc);
            }

            public void CheckFloatingExceptionStacking(string scenario)
            {
                var (stack, lazy, expectedStackFault, expectedFloatingLimit) = scenario switch
                {
                    "eager-exact" => (0x20004068u, false, false, false),
                    "eager-overflow" => (0x20004060u, false, true, false),
                    "lazy-exact" => (0x20004068u, true, false, false),
                    "lazy-integer-overflow" => (0x20004060u, true, true, false),
                    "lazy-floating-overflow" => (0x20004040u, true, true, true),
                    _ => throw new RecoverableException($"Unknown floating-point exception stacking scenario '{scenario}'"),
                };

                const uint integerFrameBytes = 0x20, floatingFrameBytes = 0x48;
                const uint frameSentinel = 0x99aabbcc, floatingSentinel = 0x33445566, savedS0 = 0x11223344;
                var frameAddress = (stack & ~4u) - integerFrameBytes - floatingFrameBytes;
                var floatingAddress = frameAddress + integerFrameBytes;
                bus.WriteDoubleWord(StackLimitGuard + 4, 0x55667788);
                bus.WriteDoubleWord(frameAddress, frameSentinel);
                bus.WriteDoubleWord(floatingAddress, floatingSentinel);
                var beforeIrq = FloatingExceptionSetup.Replace("FPCCR_MODE", lazy ? "0xc0000000" : "0x80000000");
                var afterSnapshot = FloatingExceptionSnapshot.Replace("FLOATING_SLOT", $"0x{floatingAddress:x}");
                RunExceptionStacking(true, stack, 0xa0, 0x40000, beforeIrq, afterSnapshot);

                CheckWords(Result, expectedStackFault ? 6u : 16u, expectedStackFault ? 0x100000u : 0u, 0,
                    0x20006000, 0x20004000, expectedStackFault ? 1u : 0u, expectedStackFault ? 0x40008u : 0x40000u, 6);
                Equal(expectedStackFault ? frameSentinel : InterruptPending, bus.ReadDoubleWord(frameAddress), "integer frame R0 slot");
                Equal(0x55667788, bus.ReadDoubleWord(StackLimitGuard + 4), "memory below PSPLIM");
                Equal(0, bus.ReadDoubleWord(Result + 52) & 0x10, "EXC_RETURN describes an extended frame");

                const uint ownerFlags = 0x20b, lazyActive = 1, threadMode = 8, stackLimitViolated = 0x200;
                var floatingFlags = (lazy ? threadMode : 0) | (expectedFloatingLimit ? stackLimitViolated : 0);
                Equal(floatingFlags | (lazy ? lazyActive : 0), bus.ReadDoubleWord(Result + 32) & ownerFlags, "FPCCR before first handler FP instruction");
                if(lazy)
                {
                    Equal(floatingAddress, bus.ReadDoubleWord(Result + 36), "FPCAR points to the reserved S0 slot");
                }
                Equal(lazy || expectedStackFault ? floatingSentinel : savedS0, bus.ReadDoubleWord(Result + 40), "S0 slot before lazy save");
                Equal((lazy ? expectedFloatingLimit : expectedStackFault) ? floatingSentinel : savedS0,
                    bus.ReadDoubleWord(Result + 44), "S0 slot after first handler FP instruction");
                Equal(floatingFlags, bus.ReadDoubleWord(Result + 48) & ownerFlags, "FPCCR after first handler FP instruction");
            }

            public void CheckFloatingExceptionReturn(string scenario)
            {
                var (lazy, useFloatingInHandler, unprivileged, expectedFault) = scenario switch
                {
                    "eager-privileged" => (false, true, false, false),
                    "eager-unprivileged" => (false, true, true, true),
                    "lazy-saved-unprivileged" => (true, true, true, true),
                    "lazy-live-unprivileged" => (true, false, true, false),
                    _ => throw new RecoverableException($"Unknown floating-point exception return scenario '{scenario}'"),
                };

                const uint initialPsp = 0x20004068, frameAddress = 0x20004000, floatingAddress = frameAddress + 0x20;
                const uint savedS0 = 0x11223344, floatingSentinel = 0x99aabbcc;
                SetUpStackLimitVectors();
                bus.WriteDoubleWord(VectorTable + 0x2c, FaultingCode | 1);
                bus.WriteDoubleWord(floatingAddress, floatingSentinel);
                cpu.AssembleBlock(ThumbCode, BuildFloatingExceptionThread(lazy, unprivileged));
                cpu.AssembleBlock(FaultingCode, FloatingExceptionReturnHandler
                    .Replace("OPTIONAL_FP", useFloatingInHandler ? "ldr r0, =0x55667788\nvmov s0, r0" : ""));
                cpu.AssembleBlock(Handler, FloatingExceptionReturnFault);
                RunFor(1000);

                var lazyRegistersLive = lazy && !useFloatingInHandler;
                CheckWords(Result, expectedFault ? 0u : 1u, expectedFault ? frameAddress : initialPsp, expectedFault ? 6u : 0u,
                    lazyRegistersLive ? 1u : 0u, 0x00500000);
                Equal(expectedFault ? 0x80000u : 0u, bus.ReadDoubleWord(ConfigurableFaultStatus), "unstack permission fault sets CFSR.NOCP");
                Equal(lazyRegistersLive ? floatingSentinel : savedS0, bus.ReadDoubleWord(floatingAddress), "stored or live S0");
                if(!expectedFault)
                {
                    Equal(savedS0, (uint)cpu.GetRegister((int)CortexMRegisters.S0).RawValue, "thread FP value restored");
                    Equal(0, bus.ReadDoubleWord(0xe000ef34) & 1, "LSPACT clears on successful exception return");
                }
            }

            public void CheckLazyFloatingPermission(string scenario)
            {
                var (unprivileged, restricted, expectedFault) = scenario switch
                {
                    "privileged-restricted" => (false, true, false),
                    "unprivileged-full" => (true, false, false),
                    "unprivileged-restricted" => (true, true, true),
                    _ => throw new RecoverableException($"Unknown lazy floating-point permission scenario '{scenario}'"),
                };

                const uint floatingAddress = 0x20004020, floatingSentinel = 0x99aabbcc;
                const uint savedS0 = 0x11223344, handlerS0 = 0x55667788;
                const uint ownerUser = 2, ownerThread = 8, usageFaultReady = 0x400, lazyActive = 1;
                SetUpStackLimitVectors();
                bus.WriteDoubleWord(VectorTable + 0x2c, FaultingCode | 1);
                bus.WriteDoubleWord(floatingAddress, floatingSentinel);
                cpu.AssembleBlock(ThumbCode, BuildFloatingExceptionThread(true, unprivileged, LowSupervisorPriority));
                cpu.AssembleBlock(FaultingCode, LazyFloatingPermissionHandler
                    .Replace("CPACR_ACCESS", restricted ? "0x00500000" : "0x00f00000")
                    .Replace("FP_ENTRY", $"0x{(HandlerFpInstruction | 1):x}"));
                cpu.AssembleBlock(HandlerFpInstruction, LazyFloatingPermissionInstruction);
                cpu.AssembleBlock(Handler, LazyFloatingPermissionFault);
                RunFor(1000);

                var ownerMask = ownerUser | ownerThread | usageFaultReady | lazyActive;
                var expectedOwner = ownerThread | usageFaultReady | lazyActive | (unprivileged ? ownerUser : 0);
                Equal(expectedOwner, bus.ReadDoubleWord(Result) & ownerMask, "FPCCR records the interrupted owner");
                CheckWords(Result + 4, expectedFault ? 0u : 1u, expectedFault ? 6u : 0u,
                    expectedFault ? HandlerFpInstruction : 0u, expectedFault ? 0x20004000u : 0u);
                Equal(expectedFault ? 0x80000u : 0u, bus.ReadDoubleWord(ConfigurableFaultStatus), "owner permission sets CFSR.NOCP");
                Equal(expectedFault ? floatingSentinel : savedS0, bus.ReadDoubleWord(floatingAddress), "saved S0 slot");
                Equal(expectedFault ? savedS0 : handlerS0, (uint)cpu.GetRegister((int)CortexMRegisters.S0).RawValue, "live S0");
                Equal(expectedFault ? lazyActive : 0, bus.ReadDoubleWord(0xe000ef34) & lazyActive, "LSPACT after preservation");
            }

            public void CheckEagerFloatingPermission(string scenario)
            {
                var (threadControl, cpacr, exception) = scenario switch
                {
                    "privileged-restricted" => (6u, 0x00500000u, 11u),
                    "unprivileged-restricted" => (7u, 0x00500000u, 6u),
                    "disabled-escalated" => (6u, 0u, 3u),
                    _ => throw new RecoverableException($"Unknown eager floating-point permission scenario '{scenario}'"),
                };

                const uint initialMsp = 0x20006000, initialPsp = 0x20004068;
                const uint frame = initialPsp - 0x68, savedS0 = 0x11223344;
                const uint floatingSlot = frame + 0x20, floatingSentinel = 0x99aabbcc;
                const uint integerMarker = 0x12345678, svcPending = 1 << 15;
                var expectedFault = exception != 11;
                var usageEnable = exception == 3 ? 0u : 0x40000u;
                WriteResetVector(initialMsp);
                cpu.VectorTableOffset = VectorTable;
                bus.WriteDoubleWord(VectorTable + 0x0c, Handler | 1);
                bus.WriteDoubleWord(VectorTable + 0x18, Handler | 1);
                bus.WriteDoubleWord(VectorTable + 0x2c, Handler | 1);
                bus.WriteDoubleWord(floatingSlot, floatingSentinel);
                var floatingSetup = FloatingExceptionSetup.Replace("FPCCR_MODE", "0x80000000");
                cpu.AssembleBlock(ThumbCode, $@"
                    ldr r0, =0x{initialPsp:x}
                    msr psp, r0
                    ldr r0, =0xe000ed24
                    ldr r1, =0x{usageEnable:x}
                    str r1, [r0]
                    {LowSupervisorPriority}
                    {floatingSetup}
                    ldr r0, =0xe000ed88
                    ldr r1, =0x{cpacr:x}
                    str r1, [r0]
                    dsb
                    movs r0, #{threadControl}
                    msr control, r0
                    isb
                    ldr r4, =0x{Result:x}
                    adr.w r1, resume
                    str r1, [r4, #32]
                    ldr r0, =0x{integerMarker:x}
                    svc #0
                resume:
                    b resume");
                cpu.AssembleBlock(Handler, ExceptionStackingHandler.Replace("AFTER_SNAPSHOT", "str lr, [r4, #28]"));
                RunFor(1000);

                CheckWords(Result, exception, expectedFault ? 0x80000u : 0u, exception == 3 ? 0x40000000u : 0u,
                    initialMsp, frame, 0);
                Equal(expectedFault ? svcPending : 0, bus.ReadDoubleWord(Result + 24) & svcPending, "derived fault leaves SVC pending");
                Equal(0, bus.ReadDoubleWord(Result + 28) & 0x10, "EXC_RETURN describes the extended frame");
                Equal(integerMarker, bus.ReadDoubleWord(frame), "integer frame R0 survives NOCP");
                Equal(bus.ReadDoubleWord(Result + 32), bus.ReadDoubleWord(frame + 0x18), "stacked PC is the SVC resume point");
                Equal(expectedFault ? floatingSentinel : savedS0, bus.ReadDoubleWord(floatingSlot), "saved S0 slot");
                if(expectedFault)
                {
                    Equal(savedS0, (uint)cpu.GetRegister((int)CortexMRegisters.S0).RawValue, "NOCP preserves live S0");
                }
            }

            public void CheckExceptionStackPrivilege(string scenario)
            {
                var (unprivileged, eager) = scenario switch
                {
                    "privileged-basic" => (false, false),
                    "unprivileged-basic" => (true, false),
                    "unprivileged-eager" => (true, true),
                    _ => throw new RecoverableException($"Unknown exception stack privilege scenario '{scenario}'"),
                };

                const uint initialMsp = 0x20006000, frame = 0x20004000;
                const uint integerMarker = 0x12345678, integerSentinel = 0x99aabbcc;
                const uint floatingSlot = frame + 0x20, floatingSentinel = 0x88776655;
                const uint svcPending = 1 << 15, memManageStackingError = 1 << 4;
                var initialPsp = frame + (eager ? 0x68u : 0x20u);
                var control = 2 | (unprivileged ? 1 : 0) | (eager ? 4 : 0);
                WriteResetVector(initialMsp);
                cpu.VectorTableOffset = VectorTable;
                bus.WriteDoubleWord(VectorTable + 0x10, Handler | 1);
                bus.WriteDoubleWord(VectorTable + 0x2c, Handler | 1);
                bus.WriteDoubleWord(frame, integerSentinel);
                bus.WriteDoubleWord(floatingSlot, floatingSentinel);
                var floatingSetup = eager ? FloatingExceptionSetup.Replace("FPCCR_MODE", "0x80000000") : "";
                cpu.AssembleBlock(ThumbCode, $@"
                    ldr r0, =0x{initialPsp:x}
                    msr psp, r0
                    ldr r0, =0xe000ed24
                    ldr r1, =0x10000
                    str r1, [r0]
                    {LowSupervisorPriority}
                    {floatingSetup}
                    {ExceptionStackMpuSetup}
                    movs r0, #{control}
                    msr control, r0
                    isb
                    ldr r0, =0x{integerMarker:x}
                    svc #0
                done:
                    b done");
                cpu.AssembleBlock(Handler, ExceptionStackingHandler.Replace("AFTER_SNAPSHOT", "str lr, [r4, #28]"));
                RunFor(1000);

                CheckWords(Result, unprivileged ? 4u : 11u, unprivileged ? memManageStackingError : 0u, 0,
                    initialMsp, frame, 0);
                Equal(unprivileged ? svcPending : 0, bus.ReadDoubleWord(Result + 24) & svcPending, "stacking fault leaves SVC pending");
                Equal(eager ? 0u : 0x10u, bus.ReadDoubleWord(Result + 28) & 0x10, "EXC_RETURN frame type");
                Equal(unprivileged ? integerSentinel : integerMarker, bus.ReadDoubleWord(frame), "protected integer frame store");
                if(eager)
                {
                    Equal(floatingSentinel, bus.ReadDoubleWord(floatingSlot), "protected floating-point frame store");
                }
            }

            public void CheckExceptionExclusiveMonitor()
            {
                const uint exclusiveAddress = Result + 0x20;
                const uint initialValue = 0x11223344;
                WriteResetVector(0x20006000);
                cpu.VectorTableOffset = VectorTable;
                bus.WriteDoubleWord(VectorTable + 0x2c, Handler | 1);
                bus.WriteDoubleWord(exclusiveAddress, initialValue);
                cpu.AssembleBlock(ThumbCode, $@"
                    ldr r5, =0x{exclusiveAddress:x}
                    ldr r6, =0x{Result:x}
                    ldrex r0, [r5]
                    svc #0
                    movs r0, #0x66
                    strex r1, r0, [r5]
                    str r1, [r6, #4]
                    ldr r0, [r5]
                    str r0, [r6, #8]
                    ldrex r0, [r5]
                    movs r0, #0x77
                    strex r1, r0, [r5]
                    str r1, [r6, #12]
                done:
                    b done");
                cpu.AssembleBlock(Handler, @"
                    movs r0, #0x55
                    strex r1, r0, [r5]
                    str r1, [r6]
                    ldrex r0, [r5]
                    bx lr");
                RunFor(1000);

                Equal(1, bus.ReadDoubleWord(Result), "handler cannot use the interrupted reservation");
                Equal(1, bus.ReadDoubleWord(Result + 4), "thread cannot use the handler reservation");
                Equal(initialValue, bus.ReadDoubleWord(Result + 8), "failed STREX attempts preserve memory");
                Equal(0, bus.ReadDoubleWord(Result + 12), "fresh reservation permits STREX");
                Equal(0x77, bus.ReadDoubleWord(exclusiveAddress), "fresh STREX writes memory");
            }

            public void CheckExclusiveAlignment()
            {
                const uint word = 0x20002000, initialValue = 0x11223344;
                WriteResetVector(0x20006000);
                cpu.VectorTableOffset = VectorTable;
                bus.WriteDoubleWord(VectorTable + 0x18, Handler | 1);
                bus.WriteDoubleWord(word, initialValue);
                cpu.AssembleBlock(ThumbCode, $@"
                    ldr r0, =0xe000ed14
                    ldr r1, [r0]
                    bic r1, r1, #8
                    str r1, [r0]
                    ldr r0, =0xe000ed24
                    ldr r1, =0x40000
                    str r1, [r0]
                    ldr r4, =0x{Result:x}
                    ldr r5, =0x{word + 1:x}
                    add.w r6, r4, #64
                    movs r2, #0x99
                    movs r1, #0x5a
                    adr.w r0, load_word
                    str r0, [r4]
                load_word:
                    ldrex r1, [r5]
                    str r1, [r4, #4]
                    movs r1, #0x5a
                    adr.w r0, store_word
                    str r0, [r4, #8]
                store_word:
                    strex r1, r2, [r5]
                    str r1, [r4, #12]
                    movs r1, #0x5a
                    adr.w r0, load_halfword
                    str r0, [r4, #16]
                load_halfword:
                    ldrexh r1, [r5]
                    str r1, [r4, #20]
                    movs r1, #0x5a
                    adr.w r0, store_halfword
                    str r0, [r4, #24]
                store_halfword:
                    strexh r1, r2, [r5]
                    str r1, [r4, #28]
                    ldr r0, =0x{word:x}
                    ldr r0, [r0]
                    str r0, [r4, #32]
                    ldrexb r1, [r5]
                    str r1, [r4, #36]
                    strexb r1, r2, [r5]
                    str r1, [r4, #40]
                done:
                    b done");
                cpu.AssembleBlock(Handler, Thumb2FaultSnapshotAndSkip);
                RunFor(1000);

                for(uint i = 0; i < 4; ++i)
                {
                    var instruction = Result + 8 * i;
                    CheckWords(Result + 0x40 + 12 * i, 6, 0x01000000, bus.ReadDoubleWord(instruction));
                    Equal(0x5a, bus.ReadDoubleWord(instruction + 4), "fault leaves the instruction's destination unchanged");
                }
                CheckWords(Result + 0x20, initialValue, 0x33, 0);
                Equal(0x11229944, bus.ReadDoubleWord(word), "odd byte address remains valid for LDREXB and STREXB");
            }

            public void CheckResetExclusiveMonitor()
            {
                const uint exclusiveAddress = Result + 0x20;
                WriteResetVector(0x20006000);
                cpu.InitVectorTableOffset = VectorTable;
                cpu.VectorTableOffset = VectorTable;
                bus.WriteDoubleWord(exclusiveAddress, 0);
                cpu.AssembleBlock(ThumbCode, $@"
                    ldr r5, =0x{exclusiveAddress:x}
                    ldr r6, =0x{Result:x}
                    ldrex r0, [r5]
                    movs r0, #1
                    str r0, [r6]
                done:
                    b done");
                cpu.AssembleBlock(FaultingCode, $@"
                    ldr r5, =0x{exclusiveAddress:x}
                    ldr r6, =0x{Result:x}
                    movs r0, #0x66
                    strex r1, r0, [r5]
                    str r1, [r6, #4]
                    ldr r0, [r5]
                    str r0, [r6, #8]
                    ldrex r0, [r5]
                    movs r0, #0x77
                    strex r1, r0, [r5]
                    str r1, [r6, #12]
                done:
                    b done");
                RunFor(100);
                Equal(1, bus.ReadDoubleWord(Result), "thread opens reservation before reset");

                bus.WriteDoubleWord(VectorTable + 4, FaultingCode | 1);
                cpu.Reset();
                RunFor(100);

                Equal(1, bus.ReadDoubleWord(Result + 4), "reset clears the old reservation");
                Equal(0, bus.ReadDoubleWord(Result + 8), "failed STREX preserves the reset-surviving word");
                Equal(0, bus.ReadDoubleWord(Result + 12), "fresh reservation permits STREX");
                Equal(0x77, bus.ReadDoubleWord(exclusiveAddress), "fresh STREX writes memory after reset");
            }

            public void CheckResetLinkRegister()
            {
                const uint guestLink = 0x13579bdf;
                WriteResetVector(0x20006000);
                cpu.InitVectorTableOffset = VectorTable;
                cpu.VectorTableOffset = VectorTable;
                cpu.AssembleBlock(ThumbCode, $@"
                    mov r0, lr
                    ldr r1, =0x{Result:x}
                    str r0, [r1]
                    ldr r0, =0x{guestLink:x}
                    mov lr, r0
                done:
                    b done");
                RunFor(100);
                var initialLink = bus.ReadDoubleWord(Result);
                Equal(guestLink, (uint)cpu.GetRegister((int)CortexMRegisters.LR).RawValue, "guest changed LR before resetting");

                bus.WriteDoubleWord(Result, guestLink);
                cpu.Reset();
                RunFor(100);

                Equal(uint.MaxValue, bus.ReadDoubleWord(Result), "first instruction after CPU reset observes reset LR");
                Equal(uint.MaxValue, initialLink, "initial entry observes reset LR");
            }

            public void CheckStackRegisterPrivilege()
            {
                const uint msp = 0x20006000, psp = 0x20005000;
                const uint mspLimit = 0x20002000, pspLimit = 0x20004000;
                const string snapshot = @"
                    mrs r0, msp
                    mrs r1, psp
                    mrs r2, msplim
                    mrs r3, psplim
                    stmia r6!, {r0-r3}";
                WriteResetVector(msp);
                cpu.VectorTableOffset = VectorTable;
                bus.WriteDoubleWord(VectorTable + 0x2c, Handler | 1);
                cpu.AssembleBlock(ThumbCode, $@"
                    ldr r6, =0x{Result:x}
                    ldr r0, =0x{psp | 3:x}
                    msr psp, r0
                    ldr r0, =0x{mspLimit | 7:x}
                    msr msplim, r0
                    ldr r0, =0x{pspLimit | 7:x}
                    msr psplim, r0
                    {snapshot}
                    movs r0, #1
                    msr control, r0
                    isb
                    {snapshot}
                    ldr r0, =0x20004800
                    msr msp, r0
                    msr psp, r0
                    movs r0, #0
                    msr msplim, r0
                    msr psplim, r0
                    svc #0
                done:
                    b done");
                cpu.AssembleBlock(Handler, $@"
                    {snapshot}
                done:
                    b done");
                RunFor(1000);

                CheckWords(Result, msp, psp, mspLimit, pspLimit);
                CheckWords(Result + 0x10, 0, 0, 0, 0);
                CheckWords(Result + 0x20, msp - 0x20, psp, mspLimit, pspLimit);
            }

            public void CheckFaultmaskPriority()
            {
                WriteResetVector(0x20006000);
                cpu.VectorTableOffset = VectorTable;
                bus.WriteDoubleWord(VectorTable + 0x08, FaultingCode | 1);
                bus.WriteDoubleWord(VectorTable + 0x0c, Handler | 1);
                cpu.AssembleBlock(ThumbCode, $@"
                    ldr r6, =0x{Result:x}
                    cpsid f
                    mrs r0, faultmask
                    str r0, [r6]
                    cpsie f
                    mrs r0, faultmask
                    str r0, [r6, #4]
                    ldr r1, =0xe000ed04
                    ldr r0, =0x80000000
                    str r0, [r1]
                    dsb
                    isb
                    udf #0");
                cpu.AssembleBlock(FaultingCode, @"
                    cpsid if
                    mrs r0, faultmask
                    str r0, [r6, #8]
                    mrs r0, primask
                    str r0, [r6, #12]
                    cpsie if
                    bx lr");
                cpu.AssembleBlock(Handler, @"
                    mrs r0, ipsr
                    str r0, [r6, #16]
                    cpsid f
                    mrs r0, faultmask
                    str r0, [r6, #20]
                    cpsie f
                    movs r0, #1
                    msr faultmask, r0
                    mrs r0, faultmask
                    str r0, [r6, #24]
                done:
                    b done");
                RunFor(1000);

                CheckWords(Result, 1, 0, 0, 1, 3, 0, 0);
            }

            public void CheckXpsrInstructions()
            {
                WriteResetVector(0x20006000);
                cpu.VectorTableOffset = VectorTable;
                bus.WriteDoubleWord(VectorTable + 0x2c, Handler | 1);
                cpu.AssembleBlock(ThumbCode, $@"
                    ldr r6, =0x{Result:x}
                    mrs r0, epsr
                    str r0, [r6]
                    movs r2, #0
                    cmp r2, #1
                    movw r0, #0x800
                    msr epsr, r0
                    mov.w r2, #0x5a
                    str r2, [r6, #4]
                    movs r1, #1
                    msr control, r1
                    isb
                    ldr r0, =0xa8000000
                    msr apsr_nzcvq, r0
                    mrs r0, xpsr
                    str r0, [r6, #8]
                    svc #0
                done:
                    b done");
                cpu.AssembleBlock(Handler, @"
                    mrs r0, ipsr
                    str r0, [r6, #12]
                    mrs r0, iepsr
                    str r0, [r6, #16]
                    mrs r0, epsr
                    str r0, [r6, #20]
                    ldr r0, [sp, #28]
                    str r0, [r6, #24]
                    ldr r0, =0x58000000
                    msr xpsr, r0
                    mrs r0, xpsr
                    str r0, [r6, #28]
                    mrs r0, eapsr
                    str r0, [r6, #32]
                done:
                    b done");
                RunFor(1000);

                CheckWords(Result, 0, 0x5a, 0xa8000000);
                CheckWords(Result + 12, 11, 11, 0, 0xa9000000, 0x5800000b, 0x58000000);
            }

            public void CheckDspGe()
            {
                WriteResetVector(0x20006000);
                cpu.VectorTableOffset = VectorTable;
                bus.WriteDoubleWord(VectorTable + 0x2c, Handler | 1);
                cpu.AssembleBlock(ThumbCode, $@"
                    ldr r6, =0x{Result:x}
                    movs r1, #1
                    msr control, r1
                    isb
                    ldr r0, =0x58050000
                    msr apsr_nzcvqg, r0
                    mrs r0, apsr
                    str r0, [r6]
                    ldr r0, =0xa00a0000
                    msr apsr_g, r0
                    mrs r0, xpsr
                    str r0, [r6, #4]
                    ldr r0, =0xa8050000
                    msr apsr_nzcvq, r0
                    mrs r0, eapsr
                    str r0, [r6, #8]
                    ldr r1, =0x11223344
                    ldr r2, =0x55667788
                    sel r0, r1, r2
                    str r0, [r6, #12]
                    svc #0
                    mrs r0, apsr
                    str r0, [r6, #16]
                    sel r0, r1, r2
                    str r0, [r6, #20]
                    ldr r0, =0x00ff00ff
                    ldr r3, =0x01010101
                    uadd8 r2, r0, r3
                    mrs r0, apsr
                    str r0, [r6, #24]
                done:
                    b done");
                cpu.AssembleBlock(Handler, @"
                    ldr r0, [sp, #28]
                    str r0, [r6, #28]
                    ldr r0, =0x00030000
                    msr apsr_nzcvqg, r0
                    mrs r0, xpsr
                    str r0, [r6, #32]
                    bx lr");
                RunFor(1000);

                CheckWords(Result, 0x58050000, 0x580a0000, 0xa80a0000, 0x11663388);
                CheckWords(Result + 16, 0xa80a0000, 0x11663388, 0xa8050000, 0xa90a0000, 0x0003000b);
            }

            public void CheckMPURegions()
            {
                const uint protectedWord = 0x20002000, initialValue = 0x11223344;
                const uint regionBase = protectedWord | 5, regionLimit = protectedWord | 1;
                const uint dataAccessViolation = 1u << 1, faultAddressValid = 1u << 7;
                WriteResetVector(0x20006000);
                cpu.VectorTableOffset = VectorTable;
                bus.WriteDoubleWord(VectorTable + 0x10, Handler | 1);
                bus.WriteDoubleWord(protectedWord, initialValue);
                cpu.AssembleBlock(ThumbCode, $@"
                    ldr r4, =0x{Result:x}
                    ldr r0, =0xe000ed90
                    ldr r1, [r0]
                    str r1, [r4]
                    movs r1, #15
                    str r1, [r0, #8]
                    ldr r1, =0x{regionBase:x}
                    str r1, [r0, #12]
                    ldr r1, =0x{regionLimit:x}
                    str r1, [r0, #16]
                    ldr r1, [r0, #12]
                    str r1, [r4, #4]
                    ldr r1, [r0, #16]
                    str r1, [r4, #8]
                    movs r1, #0xff
                    str r1, [r0, #48]
                    ldr r2, =0xe000ed24
                    ldr r1, =0x10000
                    str r1, [r2]
                    movs r1, #5
                    str r1, [r0, #4]
                    dsb sy
                    isb sy
                    ldr r2, =0x{protectedWord:x}
                    ldr r1, [r2]
                    str r1, [r4, #12]
                    movs r1, #0
                    str r1, [r2]
                done:
                    b done");
                cpu.AssembleBlock(Handler, $@"
                    mrs r0, ipsr
                    str r0, [r4, #16]
                    ldr r0, =0x{ConfigurableFaultStatus:x}
                    ldr r1, [r0]
                    str r1, [r4, #20]
                    ldr r0, =0xe000ed34
                    ldr r1, [r0]
                    str r1, [r4, #24]
                done:
                    b done");
                RunFor(1000);

                CheckWords(Result, 0x1000, regionBase, regionLimit, initialValue, 4,
                    dataAccessViolation | faultAddressValid, protectedWord);
                Equal(initialValue, bus.ReadDoubleWord(protectedWord), "MPU region 15 prevents the guest write");
            }

            private static string BuildFloatingExceptionThread(bool lazy, bool unprivileged, string prioritySetup = "")
                => FloatingExceptionReturnThread
                    .Replace("FPCCR_MODE", lazy ? "0xc0000000" : "0x80000000")
                    .Replace("PRIORITY_SETUP", prioritySetup)
                    .Replace("THREAD_CONTROL", unprivileged ? "3" : "2");

            private void RunExceptionStacking(bool usePsp, uint stack, uint priority, uint usageEnable, string beforeIrq = "", string afterSnapshot = "")
            {
                WriteResetVector(0x20006000);
                bus.WriteDoubleWord(VectorTable + 0x0c, Handler | 1);
                bus.WriteDoubleWord(VectorTable + 0x18, Handler | 1);
                bus.WriteDoubleWord(VectorTable + 0x40, Handler | 1);
                cpu.VectorTableOffset = VectorTable;
                var (msp, psp) = usePsp ? (0x20006000u, 0x20004000u) : (0x20004000u, 0x20005000u);
                // The basic frame needs 0x20 bytes at an eight-byte-aligned address.
                var program = ExceptionStackingProgram
                    .Replace("LIMIT_M", usePsp ? "0x20003000" : "0x20004000")
                    .Replace("LIMIT_P", usePsp ? "0x20004000" : "0x20003000")
                    .Replace("STACK_M", $"0x{(usePsp ? msp : stack):x}")
                    .Replace("STACK_P", $"0x{(usePsp ? stack : psp):x}")
                    .Replace("USAGE_ENABLE", $"0x{usageEnable:x}")
                    .Replace("IRQ_PRIORITY", $"0x{priority:x}")
                    .Replace("SP_SELECT", usePsp ? "2" : "0")
                    .Replace("BEFORE_IRQ", beforeIrq);
                cpu.AssembleBlock(ThumbCode, program);
                cpu.AssembleBlock(Handler, ExceptionStackingHandler.Replace("AFTER_SNAPSHOT", afterSnapshot));
                RunFor(1000);
            }

            public void CheckCFSRSubwordWrite()
            {
                const uint shcsr = 0xe000ed24, mpuControl = 0xe000ed94, mpuRegionNumber = 0xe000ed98;
                const uint mpuRegionBase = 0xe000ed9c, mpuRegionLimit = 0xe000eda0, mpuAttributes = 0xe000edc0;
                const uint protectedWord = 0x20002000, dataAccessViolation = 1u << 1, validMMFAR = 1u << 7;
                const uint undefinedInstruction = 1u << 16;
                const uint bothFaults = undefinedInstruction | validMMFAR | dataAccessViolation;

                WriteResetVector(0x20006000);
                bus.WriteDoubleWord(VectorTable + 4 * 4, Handler | 1);
                bus.WriteDoubleWord(VectorTable + 4 * 6, Handler | 1);
                cpu.VectorTableOffset = VectorTable;
                bus.WriteDoubleWord(shcsr, (1u << 16) | (1u << 18));
                bus.WriteDoubleWord(mpuRegionNumber, 0);
                bus.WriteDoubleWord(mpuRegionBase, protectedWord | 5);
                bus.WriteDoubleWord(mpuRegionLimit, protectedWord | 1);
                bus.WriteDoubleWord(mpuAttributes, 0xff);
                bus.WriteDoubleWord(mpuControl, 5);
                cpu.AssembleBlock(ThumbCode, $@"
                    ldr r4, =0x{Result:x}
                    ldr r5, =0x{ConfigurableFaultStatus:x}
                    ldr r1, =0x{protectedWord:x}
                    movs r0, #7
                    str r0, [r1]
                    udf #1
                    ldr r2, [r5]
                    str r2, [r4]
                    ldrb r2, [r5]
                    str r2, [r4, #4]
                    ldrh r2, [r5, #2]
                    str r2, [r4, #8]
                    movs r0, #0
                    strb r0, [r5, #1]
                    ldr r2, [r5]
                    str r2, [r4, #12]
                    movs r0, #{dataAccessViolation}
                    strb r0, [r5]
                    ldr r2, [r5]
                    str r2, [r4, #16]
                    str r0, [r1]
                    movs r0, #1
                    strh r0, [r5, #2]
                    ldr r2, [r5]
                    str r2, [r4, #20]
                    str r2, [r5]
                    ldr r2, [r5]
                    str r2, [r4, #24]
                    b .");
                cpu.AssembleBlock(Handler, @"
                    ldr r0, [sp, #24]
                    adds r0, #2
                    str r0, [sp, #24]
                    bx lr");

                RunFor(40);

                Equal(bothFaults, bus.ReadDoubleWord(Result), "the guest accumulates MemManage and UsageFault status");
                Equal(validMMFAR | dataAccessViolation, bus.ReadDoubleWord(Result + 4), "LDRB reads just MMFSR");
                Equal(1, bus.ReadDoubleWord(Result + 8), "LDRH reads just UFSR");
                Equal(bothFaults, bus.ReadDoubleWord(Result + 12), "writing zero to BFSR preserves both other fault fields");
                Equal(undefinedInstruction | validMMFAR, bus.ReadDoubleWord(Result + 16), "STRB clears only MMFSR.DACCVIOL");
                Equal(validMMFAR | dataAccessViolation, bus.ReadDoubleWord(Result + 20), "STRH clears UFSR while preserving both MMFSR bits");
                Equal(0, bus.ReadDoubleWord(Result + 24), "a word write can clear all remaining fault status");
            }

            private void WriteResetVector(uint initialStack)
            {
                bus.WriteDoubleWord(VectorTable, initialStack);
                bus.WriteDoubleWord(VectorTable + 4, ThumbCode | 1);
            }

            private void CheckWords(uint address, params uint[] expected)
            {
                foreach(var word in expected)
                {
                    Equal(word, bus.ReadDoubleWord(address), $"SRAM at 0x{address:x8}");
                    address += 4;
                }
            }

            private static void Equal(uint expected, uint actual, string description)
            {
                if(expected != actual)
                {
                    throw new RecoverableException($"{description}, expected 0x{expected:x}, got 0x{actual:x}");
                }
            }

            private static void RunFor(ulong microseconds)
                => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(microseconds));

            private readonly IBusController bus;
            private readonly CortexM cpu;
            private readonly NVIC nvic;

            private const uint VectorTable = 0x20000000, ThumbCode = 0x20000100, FaultingCode = 0x20000200;
            private const uint Handler = 0x20000300, Result = 0x20001000, StackLimitGuard = 0x20003ff8;
            private const uint HandlerFpInstruction = 0x20000400;
            private const uint InterruptEnable = 0xe000e100, InterruptPending = 0xe000e200, InterruptPendingClear = 0xe000e280;
            private const uint SleepControl = 0xe000ed10;
            private const uint ConfigurableFaultStatus = 0xe000ed28;

            private const string WfeProgram = @"
cpsid i
ldr r0, =0x20001000
sev
wfe
wfe
movs r1, #1
str r1, [r0]
wfe
movs r1, #2
str r1, [r0]
wfe
movs r1, #3
str r1, [r0]
done:
b done
";

            private const string IdentificationProgram = @"
cpsid i
ldr r0, =0xE000ED00
ldr r1, [r0]
ldr r2, =0x20001000
str r1, [r2]
movs r1, #0
str r1, [r0]
ldr r1, [r0]
str r1, [r2, #4]
ldr r0, =0xE000E004
ldr r1, [r0]
str r1, [r2, #20]
movs r1, #0
str r1, [r0]
ldr r1, [r0]
str r1, [r2, #24]
ldr r0, =0xE000E400
movs r1, #0x3f
strb r1, [r0]
movs r1, #0x21
strb r1, [r0, #1]
ldrh r1, [r0]
str r1, [r2, #8]
ldr r0, =0xE000ED18
ldr r1, =0x00273f5f
str r1, [r0]
ldr r1, [r0]
str r1, [r2, #12]
ldr r0, =0xE000E200
movs r1, #3
str r1, [r0]
ldr r0, =0xE000E100
str r1, [r0]
adds r2, #28
ldr r3, =0xE000ED40
bl check_read_only_id
ldr r3, =0xE000ED58
bl check_read_only_id
ldr r3, =0xE000ED70
bl check_read_only_id
cpsie i
done:
b done
check_read_only_id:
ldr r0, [r3]
movs r1, #0
str r1, [r3]
ldr r1, [r3]
stmia r2!, {r0, r1}
bx lr
";

            private const string IdentificationHandler = @"
movs r3, #1
b irq
nop
movs r3, #2
irq:
ldr r0, =0x20001010
ldr r1, [r0]
lsls r1, #4
orrs r1, r3
str r1, [r0]
bx lr
";

            private const string BasepriProgram = @"
ldr r4, =0x20001000
mrs r0, basepri
str r0, [r4]
ldr r0, =0xE000E400
movs r1, #0x60
strb r1, [r0]
ldr r0, =0xE000E100
movs r1, #1
str r1, [r0]
movs r0, #0x4f
msr basepri, r0
isb
mrs r0, basepri
str r0, [r4, #4]
ldr r0, =0xE000E200
str r1, [r0]
movs r0, #0x1f
msr basepri_max, r0
isb
mrs r0, basepri
str r0, [r4, #8]
ldr r0, [r4, #28]
str r0, [r4, #12]
movs r0, #0x3f
msr basepri_max, r0
isb
mrs r0, basepri
str r0, [r4, #16]
movs r0, #0x9f
msr basepri_max, r0
isb
mrs r0, basepri
str r0, [r4, #20]
movs r0, #0x1f
msr basepri, r0
isb
mrs r0, basepri
str r0, [r4, #24]
done:
b done
";

            private const string BasepriHandler = @"
ldr r0, =0x2000101c
movs r1, #0x81
str r1, [r0]
bx lr
";

            private const string StackLimitProgram = @"
ldr r4, =0x20001000
ldr r0, =0x20003f87
msr msplim, r0
mrs r0, msplim
str r0, [r4]
ldr r0, =0x20004007
msr psplim, r0
mrs r0, psplim
str r0, [r4, #4]
ldr r0, =0x20004020
msr psp, r0
ldr r0, =0xe000ed24
ldr r1, =USAGE_ENABLE
str r1, [r0]
movs r0, #2
msr control, r0
isb
sub sp, #28
movs r0, #0xa7
push {r0}
movs r0, #0
pop {r0}
str r0, [r4, #32]
add sp, #28
sub sp, #32
mov r0, sp
str r0, [r4, #8]
add sp, #32
BEFORE_FAULT
ldr r0, =0x20000201
bx r0
";

            private const string StackArithmeticProgram = @"
sub.w r2, sp, #36
str r2, [r4, #36]
subw sp, sp, #32
mov r2, sp
str r2, [r4, #40]
addw sp, sp, #32
subs.w sp, sp, #32
mov r2, sp
str r2, [r4, #44]
mrs r2, apsr
str r2, [r4, #56]
add.w sp, sp, #32
movs r2, #8
sub.w sp, sp, r2, lsl #2
mov r3, sp
str r3, [r4, #48]
add.w sp, sp, r2, lsl #2
ldr r2, =0x20003ffc
msr psp, r2
addw sp, sp, #4
mov r2, sp
str r2, [r4, #60]
addw sp, sp, #32
ldr r5, =0xffffffdc
movs r6, #9
movs r2, #0
cmp r2, #1
";

            private const string StackMoveProgram = @"
ldr r5, =0x20004003
mov sp, r5
mov.w r0, sp
str r0, [r4, #36]
ldr r6, =0x20004020
mov.w sp, r6
mov r0, sp
str r0, [r4, #40]
ldr r0, =0x20003fff
msr psp, r0
mov.w r0, sp
str r0, [r4, #44]
mov sp, r6
ldr r5, =0x20003fff
";

            private const string StackMoveUseMspProgram = @"
ldr r0, =0x20003000
msr psplim, r0
movs r0, #0
msr control, r0
isb
ldr r0, =0x20004000
msr msplim, r0
mov.w sp, r6
";

            private const string IndexedStackTransferProgram = @"
ldr r8, =0xa1b2c3d4
ldr r9, =0x11223344
strb r8, [sp, #-32]!
mov r0, sp
str r0, [r4, #36]
ldrb r1, [sp], #4
str r1, [r4, #40]
strh r8, [sp, #-4]!
ldrsh r1, [sp], #4
str r1, [r4, #44]
strd r8, r9, [sp, #-4]!
ldrd r6, r7, [sp], #8
str r6, [r4, #48]
str r7, [r4, #56]
add sp, #24
mov r0, sp
str r0, [r4, #60]
ldr r2, =0x20003ff4
strb r8, [r2, #-4]!
str r2, [r4, #64]
";

            private const string FloatingStackTransferProgram = @"
.fpu fpv5-sp-d16
ldr r0, =0xe000ed88
ldr r1, =0x00f00000
str r1, [r0]
ldr r0, =0xe000ef34
movs r1, #0
str r1, [r0]
dsb sy
isb sy
ldr r0, =0x11223344
vmov s0, r0
ldr r0, =0x55667788
vmov s1, r0
sub sp, #24
vpush {s0-s1}
mov r0, sp
str r0, [r4, #36]
movs r0, #0
vmov s0, r0
vmov s1, r0
vpop {s0-s1}
vmov r0, s0
str r0, [r4, #40]
vmov r0, s1
str r0, [r4, #44]
mrs r0, control
str r0, [r4, #48]
add sp, #24
";

            private const string FloatingStackWrapProgram = @"
ldr r0, =0xfffffffc
msr psp, r0
";

            private const string WideStackTransferProgram = @"
ldr r8, =0x11223344
ldr r9, =0x55667788
sub sp, #24
push.w {r8,r9}
mov r0, sp
str r0, [r4, #36]
movs r0, #0
mov r8, r0
mov r9, r0
pop.w {r8,r9}
str.w r8, [r4, #40]
str.w r9, [r4, #44]
sub sp, #4
push.w {r9}
mov r0, sp
str r0, [r4, #48]
ldr r0, [sp]
str r0, [r4, #56]
pop.w {r8}
str.w r8, [r4, #60]
add sp, #28
mov r0, sp
str r0, [r4, #64]
";

            private const string NearLimitStackTransferProgram = @"
ldr r4, =0x20001000
ldr r8, =0x11223344
ldr r0, =0x20004000
msr psplim, r0
ldr r0, =INITIAL_PSP
msr psp, r0
ldr r0, =0xe000ed24
ldr r1, =0x40000
str r1, [r0]
movs r0, #2
msr control, r0
isb
ldr r0, =0x20000201
bx r0
";

            private const string StackLimitFault = @"
FAULTING_INSTRUCTION
movs r0, #1
str r0, [r4, #28]
done:
b done
";

            private const string StackLimitHandler = @"
ldr r4, =0x20001000
mrs r0, ipsr
str r0, [r4, #12]
ldr r1, =0xe000ed28
ldr r0, [r1]
str r0, [r4, #16]
ldr r0, [r1, #4]
str r0, [r4, #20]
tst lr, #4
ite eq
mrseq r0, msp
mrsne r0, psp
ldr r1, [r0, #24]
str r1, [r4, #24]
ldr r1, [r0, #28]
str r1, [r4, #52]
done:
b done
";

            private const string ExceptionStackingProgram = @"
ldr r0, =LIMIT_M
msr msplim, r0
ldr r0, =LIMIT_P
msr psplim, r0
ldr r0, =STACK_M
msr msp, r0
ldr r0, =STACK_P
msr psp, r0
ldr r0, =0xe000ed18
ldr r1, =0x00200000
str r1, [r0]
ldr r0, =0xe000ed24
ldr r1, =USAGE_ENABLE
str r1, [r0]
ldr r0, =0xe000e400
movs r1, #IRQ_PRIORITY
strb r1, [r0]
ldr r0, =0xe000e100
movs r1, #1
str r1, [r0]
movs r0, #SP_SELECT
msr control, r0
isb
BEFORE_IRQ
ldr r0, =0xe000e200
movs r1, #1
str r1, [r0]
dsb sy
isb sy
done:
b done
";

            private const string ExceptionStackingHandler = @"
ldr r4, =0x20001000
mrs r0, ipsr
str r0, [r4]
ldr r1, =0xe000ed28
ldr r0, [r1]
str r0, [r4, #4]
ldr r0, [r1, #4]
str r0, [r4, #8]
mrs r0, msp
str r0, [r4, #12]
mrs r0, psp
str r0, [r4, #16]
ldr r1, =0xe000e200
ldr r0, [r1]
str r0, [r4, #20]
ldr r1, =0xe000ed24
ldr r0, [r1]
str r0, [r4, #24]
AFTER_SNAPSHOT
done:
b done
";

            private const string Thumb2FaultSnapshotAndSkip = @"
mrs r0, ipsr
ldr r1, =0xe000ed28
ldr r2, [r1]
ldr r3, [sp, #24]
str r0, [r6]
str r2, [r6, #4]
str r3, [r6, #8]
adds r6, #12
adds r3, #4
str r3, [sp, #24]
str r2, [r1]
bx lr
";

            private const string ExceptionStackMpuSetup = @"
ldr r0, =0xe000ed94
movs r1, #0xff
str r1, [r0, #44]
movs r1, #0
str r1, [r0, #4]
// Executable, read-only region for both privilege levels.
ldr r1, =0x20000006
str r1, [r0, #8]
ldr r1, =0x20000fe1
str r1, [r0, #12]
movs r1, #1
str r1, [r0, #4]
// The exception stack is privileged read/write and execute-never.
ldr r1, =0x20004001
str r1, [r0, #8]
ldr r1, =0x20004061
str r1, [r0, #12]
movs r1, #5
str r1, [r0]
dsb
isb
";

            private const string FloatingExceptionSetup = @"
.fpu fpv5-sp-d16
ldr r0, =0xe000ed88
ldr r1, =0x00f00000
str r1, [r0]
ldr r0, =0xe000ef34
ldr r1, =FPCCR_MODE
str r1, [r0]
dsb sy
isb sy
ldr r0, =0x11223344
vmov s0, r0
mrs r0, control
ldr r2, =0x20001000
str r0, [r2, #28]
";

            private const string FloatingExceptionSnapshot = @"
.fpu fpv5-sp-d16
ldr r1, =0xe000ef34
ldr r0, [r1]
str r0, [r4, #32]
ldr r0, [r1, #4]
str r0, [r4, #36]
ldr r2, =FLOATING_SLOT
ldr r0, [r2]
str r0, [r4, #40]
vmov s0, r2
ldr r0, [r2]
str r0, [r4, #44]
ldr r0, [r1]
str r0, [r4, #48]
str lr, [r4, #52]
";

            private const string FloatingExceptionReturnThread = @"
.fpu fpv5-sp-d16
ldr r4, =0x20001000
ldr r0, =0x20004000
msr psplim, r0
ldr r0, =0x20004068
msr psp, r0
ldr r0, =0xe000ed24
ldr r1, =0x40000
str r1, [r0]
ldr r0, =0xe000ed88
ldr r1, =0x00f00000
str r1, [r0]
ldr r0, =0xe000ef34
ldr r1, =FPCCR_MODE
str r1, [r0]
dsb sy
isb sy
PRIORITY_SETUP
movs r0, #THREAD_CONTROL
msr control, r0
isb sy
ldr r0, =0x11223344
vmov s0, r0
svc #0
movs r0, #1
str r0, [r4]
mov r0, sp
str r0, [r4, #4]
done:
b done
";

            private const string FloatingExceptionReturnHandler = @"
.fpu fpv5-sp-d16
OPTIONAL_FP
ldr r1, =0xe000ef34
ldr r0, [r1]
and r0, r0, #1
str r0, [r4, #12]
ldr r1, =0xe000ed88
ldr r0, =0x00500000
str r0, [r1]
dsb sy
isb sy
ldr r0, [r1]
str r0, [r4, #16]
bx lr
";

            private const string FloatingExceptionReturnFault = @"
ldr r4, =0x20001000
mrs r0, psp
str r0, [r4, #4]
mrs r0, ipsr
str r0, [r4, #8]
done:
b done
";

            private const string LowSupervisorPriority = @"
ldr r0, =0xe000ed1c
ldr r1, =0xa0000000
str r1, [r0]
";

            private const string LazyFloatingPermissionHandler = @"
ldr r1, =0xe000ed88
ldr r0, =CPACR_ACCESS
str r0, [r1]
dsb sy
isb sy
ldr r1, =0xe000ef34
ldr r0, [r1]
str r0, [r4]
ldr r0, =0x55667788
ldr r2, =FP_ENTRY
bx r2
";

            private const string LazyFloatingPermissionInstruction = @"
.fpu fpv5-sp-d16
vmov s0, r0
movs r0, #1
str r0, [r4, #4]
done:
b done
";

            private const string LazyFloatingPermissionFault = @"
ldr r4, =0x20001000
mrs r0, ipsr
str r0, [r4, #8]
mrs r0, msp
ldr r0, [r0, #24]
str r0, [r4, #12]
mrs r0, psp
str r0, [r4, #16]
done:
b done
";
        }
    }
}
