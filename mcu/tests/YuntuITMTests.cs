using System;
using System.Collections.Generic;
using System.Linq;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuITMTests
    {
        public static void CheckYuntuITMStimulus(this IMachine machine)
            => Check(machine, fixture => fixture.CheckStimulus(), "ME05 ITM stimulus checks passed");

        public static void CheckYuntuITMUnprivilegedStimulus(this IMachine machine)
            => Check(machine, fixture => fixture.CheckUnprivilegedStimulus(), "ME05 ITM privilege checks passed");

        public static void CheckYuntuDWTExceptionTrace(this IMachine machine)
            => Check(machine, fixture => fixture.CheckExceptionTrace(), "ME05 DWT exception trace checks passed");

        public static void CheckYuntuDWTDataTrace(this IMachine machine)
            => Check(machine, fixture => fixture.CheckDataTrace(), "ME05 DWT data trace checks passed");

        public static void CheckYuntuDWTCycleTrace(this IMachine machine)
            => Check(machine, fixture => fixture.CheckCycleTrace(), "ME05 DWT cycle trace checks passed");

        public static void CheckYuntuDWTUnstackFaultTrace(this IMachine machine)
            => Check(machine, fixture => fixture.CheckUnstackFaultTrace(), "ME05 DWT unstack fault trace checks passed");

        private static void Check(IMachine machine, Action<Fixture> checks, string successMessage)
        {
            Environment.ExitCode = 1;
            checks(new Fixture(machine));
            Console.WriteLine(successMessage);
            Environment.ExitCode = 0;
        }

        private sealed class Fixture
        {
            public Fixture(IMachine machine)
            {
                this.machine = machine;
                bus = machine.SystemBus;
                cpu = (CortexM)machine["sysbus.cpu"];
                var itm = (YuntuITM)machine["sysbus.itm"];
                itm.TracePacket += packets.Add;
                bus.WriteDoubleWord(VectorTable, InitialStack);
                bus.WriteDoubleWord(VectorTable + 4, ThumbCode | 1);
                cpu.VectorTableOffset = VectorTable;
            }

            public void CheckStimulus()
            {
                CheckResetRegisters();
                foreach(var (offset, expected) in new (uint, uint)[]
                {
                    (0xfbc, 0x47701a01), (0xfcc, 0x43),
                    (0xfd0, 4), (0xfd4, 0), (0xfd8, 0), (0xfdc, 0),
                    (0xfe0, 0x21), (0xfe4, 0xbd), (0xfe8, 0x0b), (0xfec, 0),
                    (0xff0, 0x0d), (0xff4, 0x90), (0xff8, 0x05), (0xffc, 0xb1),
                })
                {
                    Equal(expected, bus.ReadDoubleWord(Itm + offset), $"ITM CoreSight identification at 0x{offset:x}");
                }

                const uint enabledPorts = 1u | (1u << 7) | (1u << 31);
                cpu.AssembleBlock(ThumbCode, $@"
                    ldr r0, =0x{Itm:x}
                    ldr r1, =0x{Demcr:x}
                    ldr r2, =0x{TraceEnable:x}
                    ldr r3, =0x{Tcr:x}
                    ldr r4, =0x{Ter:x}
                    ldr r6, =0x{Result:x}
                    str r2, [r1]
                    ldr r5, =0x{enabledPorts:x}
                    str r5, [r4]

                    ldr r5, [r0]
                    str r5, [r6]
                    movs r5, #0xde
                    strb r5, [r0]
                    movs r5, #1
                    str r5, [r3]
                    ldr r5, [r0]
                    str r5, [r6, #4]
                    ldr r5, [r0, #4]
                    str r5, [r6, #8]
                    movs r5, #0xee
                    strb r5, [r0, #4]

                    movs r5, #0xa5
                    strb r5, [r0]
                    movw r5, #0xbeef
                    strh r5, [r0, #28]
                    ldr r5, =0x12345678
                    str r5, [r0, #124]
                    str r5, [r0, #128]
                    ldr r5, [r0, #128]
                    str r5, [r6, #16]

                    movs r5, #0
                    str r5, [r1]
                    movs r5, #0x55
                    strb r5, [r0]
                    movs r5, #1
                    str r5, [r6, #12]
                    b .");

                RunFor(20);
                Equal(Disabled, bus.ReadDoubleWord(Result), "ITMENA gates stimulus readiness");
                Equal(FifoReady, bus.ReadDoubleWord(Result + 4), "the enabled stimulus port reports ready");
                Equal(Disabled, bus.ReadDoubleWord(Result + 8), "a clear TER bit disables only its stimulus port");
                Equal(1, bus.ReadDoubleWord(Result + 12), "the guest reaches the end of the stimulus sequence");
                Equal(0, bus.ReadDoubleWord(Result + 16), "the first unimplemented stimulus port reads as zero");
                CheckPackets("guest stimulus", new byte[] { 0x01, 0xa5 }, new byte[] { 0x3a, 0xef, 0xbe },
                    new byte[] { 0xfb, 0x78, 0x56, 0x34, 0x12 });

                const uint scu = 0x4007c000, timestampEnable = 1u << 1;
                cpu.IsHalted = true;
                bus.WriteDoubleWord(scu + 4, 2);
                bus.WriteDoubleWord(scu + 0x20, 0x00180a11); // FIRC × 25 / 22 = 1.2 GHz / 11.
                bus.WriteDoubleWord(scu, 1);
                RunFor(620);
                Equal(0x21, bus.ReadDoubleWord(scu + 8) & 0x23, "the fractional PLL drives the core");

                packets.Clear();
                bus.WriteDoubleWord(Tcr, Enable | timestampEnable);
                bus.WriteDoubleWord(Demcr, TraceEnable);
                bus.WriteByte(Itm, 0x42);
                RunForNanoseconds(55);
                bus.WriteByte(Itm, 0x43);
                CheckPackets("six PLL cycles between stimuli at 55 ns",
                    new byte[] { 0x01, 0x42 }, new byte[] { 0x01, 0x43 }, new byte[] { 0x60 });

                packets.Clear();
                RunForNanoseconds(5); // Keep 6/11 of a cycle when halving the core clock.
                bus.WriteDoubleWord(scu + 4, 0x00010002);
                RunForNanoseconds(99);
                bus.WriteByte(Itm, 0x44);
                RunForNanoseconds(1);
                bus.WriteByte(Itm, 0x45);
                CheckPackets("the sixth cycle completes in the last nanosecond after the divider change",
                    new byte[] { 0x01, 0x44 }, new byte[] { 0x50 }, new byte[] { 0x01, 0x45 }, new byte[] { 0x10 });

                void RunForNanoseconds(ulong nanoseconds)
                    => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(nanoseconds));
            }

            public void CheckUnprivilegedStimulus()
            {
                const uint privilegedGroup = 1u << 1, initialPorts = 0x101, userPorts = 0x202, effectivePorts = 0x102;
                bus.WriteDoubleWord(Demcr, TraceEnable);
                bus.WriteDoubleWord(Tpr, privilegedGroup);
                bus.WriteDoubleWord(Ter, initialPorts);
                bus.WriteDoubleWord(Tcr, Enable);

                cpu.AssembleBlock(ThumbCode, $@"
                    ldr r0, =0x{Itm:x}
                    ldr r1, =0x{Tpr:x}
                    ldr r2, =0x{Ter:x}
                    ldr r3, =0x{Tcr:x}
                    ldr r4, =0x{Result:x}
                    movs r5, #0x8a
                    strb r5, [r0, #32]
                    movs r5, #1
                    msr control, r5
                    isb sy
                    movs r5, #0x31
                    strb r5, [r0]
                    strb r5, [r0, #32]

                    movs r5, #0
                    str r5, [r1]
                    str r5, [r3]
                    movw r5, #0x{userPorts:x}
                    str r5, [r2]
                    ldr r5, [r1]
                    str r5, [r4]
                    ldr r5, [r2]
                    str r5, [r4, #4]
                    ldr r5, [r3]
                    str r5, [r4, #8]

                    movs r5, #0x62
                    strb r5, [r0]
                    strb r5, [r0, #4]
                    strb r5, [r0, #32]
                    strb r5, [r0, #36]
                    b .");

                RunFor(20);
                Equal(privilegedGroup, bus.ReadDoubleWord(Result), "unprivileged software can read TPR and cannot change it");
                Equal(effectivePorts, bus.ReadDoubleWord(Result + 4), "user TER writes preserve both enable states in the protected group");
                Equal(Enable, bus.ReadDoubleWord(Result + 8), "unprivileged software can read TCR and cannot change it");
                CheckPackets("guest privilege", new byte[] { 0x41, 0x8a }, new byte[] { 0x01, 0x31 }, new byte[] { 0x09, 0x62 });

                cpu.Clocked = false;
                bus.WriteDoubleWord(ResetStatus, bus.ReadDoubleWord(ResetStatus));
                bus.WriteDoubleWord(0xe000ed0c, 0x05fa0004);
                RunFor(5);
                Equal(1u << 8, bus.ReadDoubleWord(ResetStatus), "SYSRESETREQ reached the RCU");
                Equal(privilegedGroup, bus.ReadDoubleWord(Tpr), "warm reset preserves TPR");
                Equal(effectivePorts, bus.ReadDoubleWord(Ter), "warm reset preserves TER");
                Equal(Enable, bus.ReadDoubleWord(Tcr), "warm reset preserves TCR.ITMENA");

                machine.Reset();
                Equal(1, bus.ReadDoubleWord(ResetStatus), "machine reset models a power-on reset");
                CheckResetRegisters();
            }

            public void CheckExceptionTrace()
            {
                const uint dwtControl = 0xe0001000, exceptionTraceEnable = 1u << 16, hardwareTraceEnable = 1u << 3;
                const uint svcHandler = 0x20000200, pendSvHandler = 0x20000300, svcVector = 11, pendSvVector = 14;
                const uint icsr = 0xe000ed04, pendSvSet = 1u << 28, shpr2 = 0xe000ed1c, shpr3 = 0xe000ed20;
                const uint traceControl = Enable | hardwareTraceEnable;
                bus.WriteDoubleWord(VectorTable + 4 * svcVector, svcHandler | 1);
                bus.WriteDoubleWord(VectorTable + 4 * pendSvVector, pendSvHandler | 1);
                bus.WriteDoubleWord(shpr2, 0x40000000);
                bus.WriteDoubleWord(shpr3, 0x00e00000);

                cpu.AssembleBlock(ThumbCode, $@"
                    ldr r4, =0x{Result:x}
                    svc #0
                    movs r0, #1
                    str r0, [r4, #20]
                    b .");
                cpu.AssembleBlock(svcHandler, $@"
                    mrs r0, ipsr
                    str r0, [r4, #4]
                    mov r0, sp
                    str r0, [r4, #8]
                    ldr r0, [r4]
                    cbz r0, return_from_svc
                    ldr r0, =0x{icsr:x}
                    ldr r1, =0x{pendSvSet:x}
                    str r1, [r0]
                return_from_svc:
                    bx lr");
                cpu.AssembleBlock(pendSvHandler, @"
                    mrs r0, ipsr
                    str r0, [r4, #12]
                    mov r0, sp
                    str r0, [r4, #16]
                    bx lr");

                void Replay(string description, uint demcr, uint tcr, uint dwt, bool tailChain, params byte[][] expectedPackets)
                {
                    packets.Clear();
                    bus.WriteDoubleWord(Demcr, demcr);
                    bus.WriteDoubleWord(Tcr, tcr);
                    bus.WriteDoubleWord(dwtControl, dwt);
                    bus.WriteDoubleWord(Result, tailChain ? 1u : 0u);
                    for(var offset = 4u; offset <= 20; offset += 4)
                    {
                        bus.WriteDoubleWord(Result + offset, 0);
                    }

                    cpu.SP = InitialStack;
                    cpu.PC = ThumbCode | 1;
                    RunFor(20);
                    Equal(svcVector, bus.ReadDoubleWord(Result + 4), $"{description}: SVC handler executed");
                    Equal(InitialStack - 32, bus.ReadDoubleWord(Result + 8), $"{description}: SVC stacked one frame");
                    Equal(tailChain ? pendSvVector : 0u, bus.ReadDoubleWord(Result + 12), $"{description}: PendSV handler marker");
                    if(tailChain)
                    {
                        Equal(InitialStack - 32, bus.ReadDoubleWord(Result + 16), "PendSV executes with the SVC stack frame");
                    }
                    Equal(1, bus.ReadDoubleWord(Result + 20), $"{description}: Thread execution resumed");
                    Equal(InitialStack, (uint)cpu.SP.RawValue, $"{description}: exception return restores the MSP");
                    CheckPackets(description, expectedPackets);
                }

                Replay("EXCTRCENA clear", TraceEnable, traceControl, 0, false);
                Replay("TRCENA clear", 0, traceControl, exceptionTraceEnable, false);
                Replay("ITMENA clear", TraceEnable, hardwareTraceEnable, exceptionTraceEnable, false);
                Replay("TXENA clear", TraceEnable, Enable, exceptionTraceEnable, false);
                Replay("SVC trace", TraceEnable, traceControl, exceptionTraceEnable, false,
                    new byte[] { 0x0e, 0x0b, 0x10 }, new byte[] { 0x0e, 0x0b, 0x20 }, new byte[] { 0x0e, 0x00, 0x30 });
                Replay("tail-chained trace", TraceEnable, traceControl, exceptionTraceEnable, true,
                    new byte[] { 0x0e, 0x0b, 0x10 }, new byte[] { 0x0e, 0x0b, 0x20 },
                    new byte[] { 0x0e, 0x0e, 0x10 }, new byte[] { 0x0e, 0x0e, 0x20 }, new byte[] { 0x0e, 0x00, 0x30 });
            }

            public void CheckUnstackFaultTrace()
            {
                const uint dwtControl = 0xe0001000, exceptionTraceEnable = 1u << 16, hardwareTraceEnable = 1u << 3;
                const uint svcHandler = 0x20000200, usageFaultHandler = 0x20000300, svcVector = 11, usageFaultVector = 6;
                const uint icsr = 0xe000ed04, shcsr = 0xe000ed24, cfsr = 0xe000ed28, cpacr = 0xe000ed88, fpccr = 0xe000ef34;
                const uint usageFaultEnable = 1u << 18, noCoprocessor = 1u << 19, fullFPAccess = 0x00f00000;
                const uint privilegedFPAccess = 0x00500000, automaticFPStatePreservation = 1u << 31, threadStack = 0x20004068;
                bus.WriteDoubleWord(VectorTable + 4 * svcVector, svcHandler | 1);
                bus.WriteDoubleWord(VectorTable + 4 * usageFaultVector, usageFaultHandler | 1);
                bus.WriteDoubleWord(Demcr, TraceEnable);
                bus.WriteDoubleWord(Tcr, Enable | hardwareTraceEnable);
                bus.WriteDoubleWord(dwtControl, exceptionTraceEnable);

                cpu.AssembleBlock(ThumbCode, $@"
                    .fpu fpv5-sp-d16
                    ldr r0, =0x{threadStack:x}
                    msr psp, r0
                    ldr r0, =0x{shcsr:x}
                    ldr r1, =0x{usageFaultEnable:x}
                    str r1, [r0]
                    ldr r0, =0x{cpacr:x}
                    ldr r1, =0x{fullFPAccess:x}
                    str r1, [r0]
                    ldr r0, =0x{fpccr:x}
                    ldr r1, =0x{automaticFPStatePreservation:x}
                    str r1, [r0]
                    dsb sy
                    isb sy
                    movs r0, #3
                    msr control, r0
                    isb sy
                    vmov s0, r0
                    svc #0
                    ldr r1, =0x{Result:x}
                    movs r0, #1
                    str r0, [r1]
                    b .");
                cpu.AssembleBlock(svcHandler, $@"
                    ldr r0, =0x{cpacr:x}
                    ldr r1, =0x{privilegedFPAccess:x}
                    str r1, [r0]
                    dsb sy
                    isb sy
                    bx lr");
                cpu.AssembleBlock(usageFaultHandler, "b .");

                RunFor(20);
                Equal(noCoprocessor, bus.ReadDoubleWord(cfsr), "restoring the unprivileged FP context raises NOCP");
                Equal(usageFaultVector, bus.ReadDoubleWord(icsr) & 0x1ff, "UsageFault is active after the failed unstack");
                Equal(0, bus.ReadDoubleWord(Result), "Thread execution has not resumed");
                CheckPackets("SVC unstack fault", new byte[] { 0x0e, 0x0b, 0x10 }, new byte[] { 0x0e, 0x0b, 0x20 },
                    new byte[] { 0x0e, 0x06, 0x10 });
            }

            public void CheckDataTrace()
            {
                const uint dwtComp0 = 0xe0001020, accessCode = 0x20000200, data = 0x20002100, value = 0x1234a5ef;
                const uint halfword = 1u << 10, word = 2u << 10, txEnable = 1u << 3;
                const uint address = 4, writeAddress = 5, readAddress = 6, addressLimit = 7;
                const uint addressWithValue = 12, writeWithValue = 13, readWithValue = 14;
                const uint traceMatchOrValue = 2u << 4, tracePcOrAddress = 3u << 4;

                cpu.AssembleBlock(ThumbCode, $@"
                    ldr r0, =0x{data:x}
                    ldr r1, =0x{value:x}
                    ldr r4, =0x{Result:x}
                    movs r5, #3
                    ldr r2, =0x{accessCode | 1:x}
                    bx r2");
                cpu.AssembleBlock(accessCode, @"
                    strb.n r1, [r0, #3]
                    ldrb.n r3, [r0, #4]
                    ldrh.n r3, [r0, #0x12]
                    strh.n r1, [r0, #0x12]
                    str.n r1, [r0, #0x20]
                    ldr.n r3, [r0, #0x20]
                    ldrsb.n r2, [r0, r5]
                    str r3, [r4]
                    str r2, [r4, #4]
                    b .");

                void ProgramComparator(uint index, uint compare, uint function)
                {
                    var comp = dwtComp0 + index * 16;
                    bus.WriteDoubleWord(comp, compare);
                    bus.WriteDoubleWord(comp + 8, function);
                }

                void Replay(string description, uint demcr, uint tcr, params byte[][] expectedPackets)
                {
                    packets.Clear();
                    bus.WriteDoubleWord(Demcr, demcr);
                    bus.WriteDoubleWord(Tcr, tcr);
                    bus.WriteDoubleWord(Result, 0);
                    bus.WriteDoubleWord(Result + 4, 0);
                    cpu.PC = ThumbCode | 1;
                    RunFor(20);
                    Equal(value, bus.ReadDoubleWord(Result), $"{description}: the word load completes");
                    Equal(0xffffffef, bus.ReadDoubleWord(Result + 4), $"{description}: the byte load sign-extends");
                    Equal(0xa5ef, bus.ReadWord(data + 0x12), $"{description}: the halfword store writes the low two bytes");
                    CheckPackets(description, expectedPackets);
                }

                ProgramComparator(0, data, word | address | traceMatchOrValue);
                ProgramComparator(1, data + 0x12, halfword | writeAddress | tracePcOrAddress);
                ProgramComparator(2, data + 0x20, word | readAddress | tracePcOrAddress);
                Replay("unlinked address comparators", TraceEnable, Enable | txEnable,
                    new byte[] { 0x45, 0x01 }, new byte[] { 0x57, 0x06, 0x02, 0x00, 0x20 },
                    new byte[] { 0x67, 0x0a, 0x02, 0x00, 0x20 }, new byte[] { 0x45, 0x01 });
                Replay("TRCENA clear", 0, Enable | txEnable);
                Replay("ITMENA clear", TraceEnable, txEnable);
                Replay("TXENA clear", TraceEnable, Enable);

                ProgramComparator(0, data, word | addressWithValue | traceMatchOrValue);
                ProgramComparator(1, data + 0x12, halfword | writeWithValue | tracePcOrAddress);
                ProgramComparator(2, data + 0x20, word | readWithValue | traceMatchOrValue);
                Replay("address with value comparators", TraceEnable, Enable | txEnable,
                    new byte[] { 0x8d, 0xef }, new byte[] { 0x57, 0x06, 0x02, 0x00, 0x20 },
                    new byte[] { 0x9e, 0xef, 0xa5 }, new byte[] { 0xa7, 0xef, 0xa5, 0x34, 0x12 }, new byte[] { 0x85, 0xef });

                ProgramComparator(0, data + 0x10, address);
                ProgramComparator(1, data + 0x13, addressLimit | tracePcOrAddress);
                ProgramComparator(2, 0, 0);
                Replay("address range comparators", TraceEnable, Enable | txEnable,
                    new byte[] { 0x5f, 0x12, 0x21, 0x00, 0x20 }, new byte[] { 0x5f, 0x12, 0x21, 0x00, 0x20 });
            }

            public void CheckCycleTrace()
            {
                const uint dwtControl = 0xe0001000, cycleCount = dwtControl + 4, comparator = dwtControl + 0x20;
                const uint function = comparator + 8, loop = 0x20000236, target = 96;
                const uint cycleCounterEnable = 1, txEnable = 1u << 3, matched = 1u << 24;
                const uint cycleMatch = 1, traceMatch = 2u << 4, tracePC = 3u << 4;
                var matchPacket = new byte[] { 0x45, 0x01 };
                var pcPacket = new byte[] { 0x47, 0x36, 0x02, 0x00, 0x20 };

                cpu.AssembleBlock(ThumbCode, $@"
                    ldr r0, =0x{loop | 1:x}
                    bx r0");
                cpu.AssembleBlock(loop, "bx r0");
                RunFor(20);
                Equal(loop, (uint)cpu.PC.RawValue, "the guest reaches the branch loop before the host writes CYCCNT");
                bus.WriteDoubleWord(comparator, target);

                void CompareOnWrite(string description, uint demcr, uint tcr, uint action, params byte[][] expected)
                {
                    packets.Clear();
                    bus.WriteDoubleWord(Demcr, demcr);
                    bus.WriteDoubleWord(Tcr, tcr);
                    bus.WriteDoubleWord(function, cycleMatch | action);
                    bus.WriteDoubleWord(cycleCount, target);
                    Equal(demcr == 0 ? 0 : matched, bus.ReadDoubleWord(function) & matched, $"{description}: comparator latch");
                    CheckPackets(description, expected);
                }

                CompareOnWrite("cycle ACTION=2 match packet", TraceEnable, Enable | txEnable, traceMatch, matchPacket);
                CompareOnWrite("cycle ACTION=3 PC packet", TraceEnable, Enable | txEnable, tracePC, pcPacket);
                CompareOnWrite("cycle TRCENA clear", 0, Enable | txEnable, traceMatch);
                CompareOnWrite("cycle ITMENA clear", TraceEnable, txEnable, traceMatch);
                CompareOnWrite("cycle TXENA clear", TraceEnable, Enable, traceMatch);

                bus.WriteDoubleWord(Tcr, Enable | txEnable);
                bus.WriteDoubleWord(cycleCount, 0);
                bus.WriteDoubleWord(dwtControl, cycleCounterEnable);
                RunFor(1);
                CheckPackets("before the cycle deadline");
                RunFor(1);
                CheckPackets("the cycle deadline emits one match packet", matchPacket);
                Equal(matched, bus.ReadDoubleWord(function) & matched, "the cycle deadline latches the comparator");
                RunFor(2);
                CheckPackets("the cycle deadline packet is not repeated", matchPacket);
            }

            private void CheckResetRegisters()
            {
                Equal(0, bus.ReadDoubleWord(Ter), "ITM_TER reset value");
                Equal(0, bus.ReadDoubleWord(Tpr), "ITM_TPR reset value");
                Equal(0, bus.ReadDoubleWord(Tcr), "ITM_TCR reset value");
            }

            private void CheckPackets(string description, params byte[][] expected)
            {
                Equal((uint)expected.Length, (uint)packets.Count, $"{description}: ITM packet count");
                for(var index = 0; index < expected.Length; index++)
                {
                    if(!expected[index].SequenceEqual(packets[index]))
                    {
                        throw new RecoverableException($"{description}: ITM packet {index}, expected {Convert.ToHexString(expected[index])}, got {Convert.ToHexString(packets[index])}");
                    }
                }
            }

            private readonly IMachine machine;
            private readonly IBusController bus;
            private readonly CortexM cpu;
            private readonly List<byte[]> packets = new List<byte[]>();
        }

        private static void RunFor(ulong microseconds)
            => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(microseconds));

        private static void Equal(uint expected, uint actual, string description)
        {
            if(expected != actual)
            {
                throw new RecoverableException($"{description}, expected 0x{expected:x}, got 0x{actual:x}");
            }
        }

        private const uint Itm = 0xe0000000, Ter = Itm + 0xe00, Tpr = Itm + 0xe40, Tcr = Itm + 0xe80;
        private const uint Demcr = 0xe000edfc, TraceEnable = 1u << 24, Enable = 1, Disabled = 2, FifoReady = 1;
        private const uint ResetStatus = 0x4007f000;
        private const uint VectorTable = 0x20000000, ThumbCode = 0x20000100, Result = 0x20001000, InitialStack = 0x20003000;
    }
}
