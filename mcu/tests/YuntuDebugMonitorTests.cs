using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuDebugMonitorTests
    {
        public static void CheckYuntuDebugMonitor(this IMachine machine, bool rependInHandler)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            bus.WriteDoubleWord(VectorTable, 0x20003000);
            bus.WriteDoubleWord(VectorTable + 4, ThumbCode | 1);
            bus.WriteDoubleWord(VectorTable + 4 * 2, NmiHandler | 1);
            bus.WriteDoubleWord(VectorTable + 4 * DebugMonitorVector, Handler | 1);
            bus.WriteDoubleWord(Result + 48, uint.MaxValue);

            bus.WriteDoubleWord(HandlerPriority3, 0xa020ffff);
            Equal(0xa02000e0, bus.ReadDoubleWord(HandlerPriority3), "SHPR3 priorities and reserved byte");
            cpu.AssembleBlock(ThumbCode, $@"
ldr r4, ={MonitorControl}
ldr r5, ={Result}
ldr r0, ={TraceEnable | MonitorRequest}
str r0, [r4]
ldr r0, [r4]
str r0, [r5, #32]
ldr r1, ={HandlerControlState}
ldr r0, [r1]
str r0, [r5, #36]
cpsid i
ldr r0, ={TraceEnable | MonitorPending}
str r0, [r4]
ldr r0, [r4]
str r0, [r5, #0]
ldr r0, ={TraceEnable}
str r0, [r4]
ldr r0, [r4]
str r0, [r5, #4]
cpsie i
isb sy
movs r0, #0x80
msr basepri, r0
isb sy
ldr r0, ={TraceEnable | MonitorRequest | MonitorPending}
str r0, [r4]
ldr r0, [r4]
str r0, [r5, #8]
wait_for_host:
ldr r0, [r5, #12]
cmp r0, #0
beq wait_for_host
movs r0, #0
msr basepri, r0
isb sy
wait_for_monitor:
ldr r0, [r5, #16]
cmp r0, #{(rependInHandler ? 2 : 1)}
bne wait_for_monitor
ldr r1, ={HandlerControlState}
ldr r0, [r1]
str r0, [r5, #48]
finished:
b finished
");
            var requestAgain = rependInHandler ? $@"
cmp r0, #1
bne handler_done
ldr r2, ={TraceEnable | MonitorRequest | MonitorPending}
str r2, [r1]
ldr r2, [r1]
str r2, [r3, #28]
handler_done:
" : string.Empty;
            cpu.AssembleBlock(Handler, $@"
ldr r3, ={Result}
ldr r0, [r3, #16]
adds r0, #1
str r0, [r3, #16]
mrs r1, ipsr
str r1, [r3, #20]
ldr r1, ={HandlerControlState}
ldr r2, [r1]
str r2, [r3, #40]
ldr r1, ={InterruptControlState}
ldr r2, ={NmiPendingSet}
str r2, [r1]
wait_for_nmi:
ldr r2, [r3, #52]
cmp r2, r0
bne wait_for_nmi
ldr r1, ={MonitorControl}
ldr r2, [r1]
str r2, [r3, #24]
{requestAgain}
bx lr
");
            cpu.AssembleBlock(NmiHandler, $@"
ldr r3, ={Result}
ldr r1, ={HandlerControlState}
ldr r2, [r1]
str r2, [r3, #44]
ldr r2, [r3, #52]
adds r2, #1
str r2, [r3, #52]
bx lr
");
            cpu.VectorTableOffset = VectorTable;
            RunFor();
            Equal(TraceEnable | MonitorPending, bus.ReadDoubleWord(Result), "software sets MON_PEND with MON_EN clear");
            Equal(TraceEnable, bus.ReadDoubleWord(Result + 4), "software cancels the pending exception");
            Equal(TraceEnable | MonitorRequest, bus.ReadDoubleWord(Result + 32), "MON_REQ can be set independently");
            Equal(TraceEnable | MonitorRequest | MonitorPending, bus.ReadDoubleWord(Result + 8), "BASEPRI leaves DebugMonitor pending");
            Equal(0, bus.ReadDoubleWord(Result + 16), "MON_REQ and a masked exception do not invoke DebugMonitor");
            Equal(0, bus.ReadDoubleWord(Result + 36) & MonitorActive, "DebugMonitor is inactive before entry");

            bus.WriteDoubleWord(Result + 12, 1);
            RunFor();
            Equal(rependInHandler ? 2u : 1u, bus.ReadDoubleWord(Result + 16), "DebugMonitor invocations");
            Equal(DebugMonitorVector, bus.ReadDoubleWord(Result + 20), "DebugMonitor vector");
            Equal(TraceEnable | MonitorRequest, bus.ReadDoubleWord(Result + 24), "entry clears MON_PEND and preserves MON_REQ");
            Equal(MonitorActive, bus.ReadDoubleWord(Result + 40) & MonitorActive, "DebugMonitor is active in its handler");
            Equal(MonitorActive, bus.ReadDoubleWord(Result + 44) & MonitorActive, "DebugMonitor stays active under a nested NMI");
            Equal(0, bus.ReadDoubleWord(Result + 48) & MonitorActive, "exception return clears MONITORACT");
            if(rependInHandler)
            {
                Equal(TraceEnable | MonitorRequest | MonitorPending, bus.ReadDoubleWord(Result + 28), "active DebugMonitor can pend again");
            }

            bus.WriteDoubleWord(MonitorControl, TraceEnable | MonitorEnable);
            Equal(TraceEnable | MonitorEnable, bus.ReadDoubleWord(MonitorControl), "software enables debug events and clears MON_REQ");
            bus.WriteDoubleWord(MonitorControl, 0);
            Equal(0, bus.ReadDoubleWord(MonitorControl), "software disables debug events");
            Console.WriteLine("ME05 DebugMonitor checks passed");
            Environment.ExitCode = 0;
        }

        private static void RunFor()
            => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(100u));

        private static void Equal(uint expected, uint actual, string description)
        {
            if(actual != expected)
            {
                throw new RecoverableException($"{description}: expected 0x{expected:X8}, got 0x{actual:X8}");
            }
        }

        private const uint VectorTable = 0x20000000, ThumbCode = 0x20000100;
        private const uint Handler = 0x20000200, NmiHandler = 0x20000300, Result = 0x20000700;
        private const uint InterruptControlState = 0xe000ed04, HandlerPriority3 = 0xe000ed20;
        private const uint HandlerControlState = 0xe000ed24, MonitorControl = 0xe000edfc;
        private const uint TraceEnable = 1u << 24, MonitorEnable = 1u << 16, MonitorPending = 1u << 17;
        private const uint MonitorActive = 1u << 8, MonitorRequest = 1u << 19, NmiPendingSet = 1u << 31;
        private const uint DebugMonitorVector = 12;
    }
}
