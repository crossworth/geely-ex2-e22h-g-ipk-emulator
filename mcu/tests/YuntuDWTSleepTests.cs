using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.IRQControllers;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuDWTSleepTests
    {
        public static void CheckYuntuDWTSleepCount(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var nvic = (NVIC)machine["sysbus.nvic"];
            var scu = (YuntuSystemClock)machine["sysbus.scu"];

            bus.WriteDoubleWord(SystemClock, 3); // 12 MHz SIRC.
            bus.WriteDoubleWord(SystemClock + 4, 0x000b0300); // 1 MHz core.
            Equal(1_000_000, (uint)scu.CoreClockFrequency, "the core clock supplies one cycle per microsecond");
            bus.WriteDoubleWord(VectorTable, 0x20003000);
            bus.WriteDoubleWord(VectorTable + 4, ThumbCode | 1);
            bus.WriteDoubleWord(VectorTable + (16 + WakeIRQ) * sizeof(uint), Handler | 1);
            bus.WriteDoubleWord(InterruptEnable, 1u << WakeIRQ);
            bus.WriteDoubleWord(SleepControl, SetEventOnPending);
            bus.WriteDoubleWord(Demcr, TraceEnable);
            bus.WriteDoubleWord(DwtControl, SleepEventEnable);
            Equal(SleepEventEnable, bus.ReadDoubleWord(DwtControl) & (SleepEventEnable | 1), "SLEEPEVTENA is set with CYCCNTENA clear");
            bus.WriteDoubleWord(SleepCount, 0x1fd);
            cpu.VectorTableOffset = VectorTable;
            cpu.PerformanceInMips = 1;
            cpu.AssembleBlock(Handler, "bx lr");
            cpu.AssembleBlock(DeepSleepWait, "wfi\nmovs r1, #4\nstr r1, [r0]\nb .");
            cpu.AssembleBlock(ThumbCode, $@"
ldr r0, ={Result}
ldr r2, ={SleepCount}
sev
wfe
ldr r1, [r2]
str r1, [r0, #8]
movs r1, #1
str r1, [r0]
wfi
movs r1, #2
str r1, [r0]
wait_wfe:
ldr r1, [r0, #4]
cmp r1, #1
bne wait_wfe
sev
wfe
wfe
movs r1, #3
str r1, [r0]
wait_deep_sleep:
ldr r1, [r0, #4]
cmp r1, #2
bne wait_deep_sleep
ldr r1, ={SleepControl}
movs r2, #{SleepDeep}
str r2, [r1]
dsb
isb
ldr r2, [r1]
str r2, [r0, #12]
ldr r2, ={DeepSleepWait | 1}
bx r2
");

            // Finish the initial CPU time grant before inspecting the sleep interval.
            machine.ScheduleAction(TimeInterval.FromMicroseconds(20u), _ => { });
            RunFor(50);
            Equal(0xfd, bus.ReadDoubleWord(Result + 8), "executing and consuming an existing event do not count as sleep");
            Equal(1, bus.ReadDoubleWord(Result), "the guest is waiting in WFI");
            bus.WriteDoubleWord(SleepCount, 0x1fe);
            Equal(0xfe, bus.ReadDoubleWord(SleepCount), "SLEEPCNT stores the low eight bits");
            RunFor(5);
            Equal(3, bus.ReadDoubleWord(SleepCount), "five regular WFI cycles wrap the eight-bit counter");

            bus.WriteDoubleWord(InterruptPending, 1u << WakeIRQ);
            RunFor(40);
            Equal(2, bus.ReadDoubleWord(Result), "an enabled interrupt wakes WFI");
            var awakeCount = bus.ReadDoubleWord(SleepCount);
            RunFor(11);
            Equal(awakeCount, bus.ReadDoubleWord(SleepCount), "active execution after the interrupt leaves SLEEPCNT unchanged");

            bus.WriteDoubleWord(Result + 4, 1);
            RunFor(40);
            Equal(2, bus.ReadDoubleWord(Result), "the second WFE waits for a new event");
            bus.WriteDoubleWord(SleepCount, 0x72);
            RunFor(3);
            Equal(0x75, bus.ReadDoubleWord(SleepCount), "three regular WFE cycles accumulate independently of CYCCNT");
            Equal(0, bus.ReadDoubleWord(DwtControl + 4), "CYCCNT is still stopped");

            bus.WriteDoubleWord(Demcr, 0);
            RunFor(10);
            bus.WriteDoubleWord(Demcr, TraceEnable);
            Equal(0x75, bus.ReadDoubleWord(SleepCount), "TRCENA freezes the counter even during WFE");
            RunFor(2);
            Equal(0x77, bus.ReadDoubleWord(SleepCount), "TRCENA resumes the counter from its retained value");
            bus.WriteDoubleWord(DwtControl, 0);
            RunFor(7);
            Equal(0x77, bus.ReadDoubleWord(SleepCount), "clearing SLEEPEVTENA freezes the counter");
            bus.WriteDoubleWord(DwtControl, SleepEventEnable);
            Equal(0, bus.ReadDoubleWord(SleepCount), "enabling SLEEPEVTENA clears the counter");

            bus.WriteDoubleWord(InterruptPending, 1u << WakeIRQ);
            RunFor(40);
            Equal(3, bus.ReadDoubleWord(Result), "a new pending interrupt releases WFE");

            // Arm leaves DeepSleep counting implementation-defined. The ME05 model excludes the gated core interval.
            bus.WriteDoubleWord(Result + 4, 2);
            machine.ScheduleAction(TimeInterval.FromMicroseconds(20u), _ => { });
            RunFor(80);
            Equal(SleepDeep, bus.ReadDoubleWord(Result + 12), "the guest sets SCR.SLEEPDEEP before executing WFI");
            Equal(DeepSleepWait + 2, (uint)cpu.PC.RawValue, "the processor waits at the instruction after the final WFI");
            Equal(1, nvic.InDeepSleep.IsSet ? 1u : 0u, "the final WFI enters DeepSleep");
            Equal(0, (uint)scu.FastBusFrequency, "DeepSleep gates the fast bus clock");
            var deepSleepCount = bus.ReadDoubleWord(SleepCount);
            RunFor(20);
            Equal(deepSleepCount, bus.ReadDoubleWord(SleepCount), "DeepSleep with a gated core clock does not count");
            bus.WriteDoubleWord(InterruptPending, 1u << WakeIRQ);
            RunFor(40);
            Equal(4, bus.ReadDoubleWord(Result), "the guest resumes after DeepSleep");

            Console.WriteLine("ME05 DWT sleep count checks passed");
            Environment.ExitCode = 0;
        }

        private static void RunFor(ulong microseconds)
            => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(microseconds));

        private static void Equal(uint expected, uint actual, string description)
        {
            if(expected != actual)
            {
                throw new RecoverableException($"{description}: expected 0x{expected:x}, got 0x{actual:x}");
            }
        }

        private const uint VectorTable = 0x20000000, ThumbCode = 0x20000100, Handler = 0x20000300, DeepSleepWait = 0x20000400;
        private const uint Result = 0x20001000;
        private const uint SystemClock = 0x4007c000;
        private const uint DwtControl = 0xe0001000, SleepCount = DwtControl + 0x10, Demcr = 0xe000edfc;
        private const uint SleepControl = 0xe000ed10, InterruptEnable = 0xe000e100, InterruptPending = 0xe000e200;
        private const uint TraceEnable = 1u << 24, SleepEventEnable = 1u << 19;
        private const uint SleepDeep = 1u << 2, SetEventOnPending = 1u << 4;
        private const int WakeIRQ = 0;
    }
}
