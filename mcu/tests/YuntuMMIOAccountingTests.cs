using System;
using System.Collections.Generic;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuMMIOAccountingTests
    {
        public static void CheckYuntuDMALoadMultiple(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint entry = 0x20000100, descriptor = 0x40008400, dmaClock = 0x4007d020;
            const uint source = 0x20002000, sourceEnd = 0xfffffffc;
            var bus = machine.SystemBus;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            var dma = (IBusPeripheral)machine["sysbus.dma"];
            cpu.IsHalted = true;
            bus.WriteDoubleWord(dmaClock, 1);
            ConfigureTransfer(bus, descriptor, source, 0x20002100);
            bus.WriteDoubleWord(descriptor + 12, sourceEnd);
            cpu.AssembleBlock(entry, $@"
movw r0, #{descriptor & 0xffff}
movt r0, #{descriptor >> 16}
.rept 22
nop
.endr
ldmia.w r0!, {{r1-r3}}
.rept 5
nop
.endr
ldr.n r4, [r0]
wfi
b .");
            cpu.PerformanceInMips = 10;
            cpu.SP = 0x20003000;
            cpu.PC = entry | 1;
            var reads = new List<(ulong Time, long Offset)>();
            var start = machine.ClockSource.CurrentValue.Ticks;
            uint RecordRead(uint value, long offset)
            {
                reads.Add((machine.ClockSource.CurrentValue.Ticks - start, offset));
                return value;
            }

            bus.SetHookAfterPeripheralRead<uint>(dma, RecordRead);
            try
            {
                cpu.IsHalted = false;
                EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(8u));
            }
            finally
            {
                cpu.IsHalted = true;
                bus.SetHookAfterPeripheralRead<uint>(dma, null);
            }

            // At 10 MIPS the 24-instruction prefix costs 2400 ns. LDMIA and five NOPs add 600 ns.
            var expected = new (ulong Time, long Offset, uint Value)[] {
                (2_400, 0x400, source), (2_400, 0x404, 0x02020000), (2_400, 0x408, 4), (3_000, 0x40c, sourceEnd),
            };
            Expect(reads.Count == expected.Length, $"unexpected DMA descriptor reads: {string.Join(", ", reads)}");
            for(var i = 0; i < expected.Length; i++)
            {
                var (time, offset, value) = expected[i];
                var observed = (uint)cpu.GetRegister(i + 1).RawValue;
                Expect(reads[i] == (time, offset) && observed == value,
                    $"expected DMA +0x{offset:x} at {time} ns in R{i + 1}=0x{value:x}, observed {reads[i]} and 0x{observed:x}");
            }
            Expect(cpu.GetRegister(0).RawValue == descriptor + 12, "LDMIA advances the descriptor pointer by three words");
            Console.WriteLine("Guest DMA LDMIA reads each word once and accounts for one instruction");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuRepeatedDMAAccessAccounting(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint vectors = 0x20000000, code = 0x20000100, source = 0x20002000, trace = 0x50000200;
            const uint first = 0x2a8165c3, second = 0x5278acfe;
            const int iterations = 3;
            const uint disableRequestOnDone = 1u << 3;
            const ulong dmaBase = 0x40008000, requestEnable = dmaBase + 0x18, requestMux = dmaBase + 0x40;
            const ulong descriptor = dmaBase + 0x400, dmaClock = 0x4007d020;
            var bus = machine.SystemBus;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            var writes = new List<(long Offset, uint Value, ulong Time)>();
            bus.Register(new TransferObserver((offset, value) => writes.Add((offset, value, machine.ClockSource.CurrentValue.Ticks))),
                new BusRangeRegistration(trace, 8));

            bus.WriteDoubleWord(dmaClock, 1);
            bus.WriteDoubleWord(source, first);
            bus.WriteDoubleWord(source + 4, second);
            ConfigureTransfer(bus, descriptor, source, trace, disableRequestOnDone);
            ConfigureTransfer(bus, descriptor + 0x20, source + 4, trace + 4);
            bus.WriteDoubleWord(requestMux, 62); // Channel 0 starts whenever its always-on request is enabled.

            cpu.AssembleBlock(code, $@"
cpsid i
ldr r0, ={requestEnable}
movs r1, #1
movs r2, #0
movs r3, #2
movs r4, #{iterations}
loop:
.rept 4
nop
.endr
stmia.w r0, {{r1-r3}}
subs r4, #1
bne loop
wfi
b .");
            bus.WriteDoubleWord(vectors, 0x20003000);
            bus.WriteDoubleWord(vectors + 4, code | 1);
            cpu.VectorTableOffset = vectors;
            cpu.PerformanceInMips = 10;
            cpu.IsHalted = false;
            try
            {
                EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(30));
            }
            finally
            {
                cpu.IsHalted = true;
            }

            Expect(writes.Count == iterations * 2,
                $"both DMA transfers occur once per loop iteration, observed {writes.Count} writes (PC={cpu.PC})");
            for(var index = 0; index < writes.Count; index += 2)
            {
                var firstWrite = writes[index];
                var secondWrite = writes[index + 1];
                Expect(firstWrite.Offset == 0 && firstWrite.Value == first && secondWrite.Offset == 4 && secondWrite.Value == second,
                    "the request-enable transfer precedes the software-start transfer in each iteration");
                Expect(secondWrite.Time == firstWrite.Time,
                    $"both accesses from one STMIA share its timestamp, observed {firstWrite.Time} and {secondWrite.Time} ns");
                if(index > 0)
                {
                    // STMIA, SUBS, BNE and four NOPs retire between visits to the same PC.
                    const ulong loopNanoseconds = 700;
                    Expect(firstWrite.Time == writes[index - 2].Time + loopNanoseconds,
                        $"the next STMIA at the same PC accounts for seven new instructions, observed {writes[index - 2].Time} and {firstWrite.Time} ns");
                }
            }
            Expect(bus.ReadDoubleWord(requestEnable) == 0, "DREQ disables the held request after each channel-0 transfer");
            Console.WriteLine("Repeated guest DMA MMIO instructions preserve transfer order and accounting");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuDMAAccessAccountingBeforeBusFault(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint vectors = 0x20000000, handler = 0x20000500, observations = 0x20000800;
            const uint source = 0x20002000, trace = 0x50000200, data = 0x572194af, unread = 0xa5;
            const uint faultRegister = 0x40011300, faultStatus = 0xe000ed28, faultEnable = 0xe000ed24;
            const ulong gpioClock = 0x4007d044, dmaClock = 0x4007d020, softwareStart = 0x40008020, descriptor = 0x40008400;
            const int nopsBeforeStart = 12, nopsBeforeFault = 3;
            var bus = machine.SystemBus;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            var writes = new List<(uint Value, ulong Time)>();
            bus.Register(new TransferObserver((_, value) => writes.Add((value, machine.ClockSource.CurrentValue.Ticks))),
                new BusRangeRegistration(trace, 4));

            var boundaryDelay = RunTrial(separateFaultBlock: true);
            var inlineDelay = RunTrial(separateFaultBlock: false);
            Expect(inlineDelay == boundaryDelay,
                $"a BusFault in the DMA START block accounts for the same time as a fault after a block boundary, " +
                $"observed {inlineDelay} ns in one block and {boundaryDelay} ns across blocks");
            Console.WriteLine("DMA MMIO accounting preserves precise BusFault timing and return");
            Environment.ExitCode = 0;

            ulong RunTrial(bool separateFaultBlock)
            {
                machine.Reset();
                writes.Clear();
                var entry = separateFaultBlock ? 0x20000100u : 0x20000200u;
                var timedBlock = entry + 0x80;
                var faultPC = timedBlock + 2 * (nopsBeforeStart + nopsBeforeFault + 2);
                // The taken branch ends the translated block while keeping the instruction count and fault PC offset.
                var separator = separateFaultBlock ? "b.n fault_tail" : "nop";
                bus.WriteDoubleWord(dmaClock, 1);
                bus.WriteDoubleWord(gpioClock, 0);
                bus.WriteDoubleWord(source, data);
                ConfigureTransfer(bus, descriptor, source, trace);
                bus.WriteDoubleWord(vectors, 0x20003000);
                bus.WriteDoubleWord(vectors + 4, entry | 1);
                bus.WriteDoubleWord(vectors + 5 * 4, handler | 1);
                bus.WriteDoubleWord(faultEnable, 1u << 17);
                for(var offset = 0u; offset <= 16; offset += 4)
                {
                    bus.WriteDoubleWord(observations + offset, 0);
                }
                cpu.AssembleBlock(entry, $@"
ldr r0, ={softwareStart}
ldr r1, ={faultRegister}
movs r2, #1
movs r3, #{unread}
ldr r4, ={observations}
ldr r5, ={timedBlock | 1}
bx r5");
                cpu.AssembleBlock(timedBlock, $@"
.rept {nopsBeforeStart}
nop
.endr
str.n r2, [r0]
{separator}
fault_tail:
.rept {nopsBeforeFault}
nop
.endr
ldr.n r3, [r1]
str r3, [r4, #16]
wfi
b .");
                cpu.AssembleBlock(handler, $@"
mrs r0, ipsr
str r0, [r4]
ldr r0, ={faultStatus}
ldr r1, [r0]
str r1, [r4, #4]
ldr r1, [r0, #16]
str r1, [r4, #8]
ldr r1, [sp, #24]
str r1, [r4, #12]
adds r1, #2
str r1, [sp, #24]
bx lr");

                var handlerEntries = 0;
                ulong handlerTime = 0;
                cpu.VectorTableOffset = vectors;
                cpu.PerformanceInMips = 10;
                cpu.AddHook(handler, RecordHandlerEntry);
                cpu.IsHalted = false;
                try
                {
                    EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(30));
                }
                finally
                {
                    cpu.IsHalted = true;
                    cpu.RemoveHook(handler, RecordHandlerEntry);
                }

                var trial = separateFaultBlock ? "split block" : "same block";
                Expect(writes.Count == 1 && writes[0].Value == data,
                    $"{trial} commits DMA START exactly once, observed {writes.Count} transfers");
                Expect(handlerEntries == 1 && bus.ReadDoubleWord(observations) == 5,
                    $"{trial} enters one synchronous BusFault, observed {handlerEntries} handler entries");
                Expect((bus.ReadDoubleWord(observations + 4) & 0xff00) == 0x8200 && bus.ReadDoubleWord(observations + 8) == faultRegister,
                    $"{trial} preserves the precise CFSR and BFAR");
                var stackedPC = bus.ReadDoubleWord(observations + 12);
                Expect(stackedPC == faultPC && bus.ReadDoubleWord(observations + 16) == unread,
                    $"{trial} stacks the faulting load PC and resumes after it, observed PC 0x{stackedPC:x} expected 0x{faultPC:x}");
                Expect(handlerTime > writes[0].Time, $"{trial} enters the fault handler after the DMA transfer");
                return handlerTime - writes[0].Time;

                void RecordHandlerEntry(ICpuSupportingGdb _, ulong address)
                {
                    cpu.SyncTime();
                    handlerEntries++;
                    handlerTime = machine.ClockSource.CurrentValue.Ticks;
                }
            }
        }

        public static void CheckYuntuDMAAccessAccountingOnShortGrant(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint vectors = 0x20000000, entry = 0x20000100, loop = 0x20000200;
            const uint source = 0x20002000, trace = 0x50000200, data = 0xb395c6da;
            const ulong dmaClock = 0x4007d020, softwareStart = 0x40008020, descriptor = 0x40008400;
            const uint instructionsBeforeAccess = 10, instructionsPerLoop = 44, nanosecondsPerInstruction = 100;
            const uint addressAfterAccess = loop + 2 * (instructionsBeforeAccess + 1);
            var bus = machine.SystemBus;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            var writes = new List<(uint Value, ulong Time)>();
            bus.Register(new TransferObserver((_, value) => writes.Add((value, machine.ClockSource.CurrentValue.Ticks))),
                new BusRangeRegistration(trace, 4));

            bus.WriteDoubleWord(dmaClock, 1);
            bus.WriteDoubleWord(source, data);
            ConfigureTransfer(bus, descriptor, source, trace);
            bus.WriteDoubleWord(vectors, 0x20003000);
            bus.WriteDoubleWord(vectors + 4, entry | 1);
            cpu.AssembleBlock(entry, $@"
ldr r0, ={softwareStart}
movs r1, #1
ldr r2, ={loop | 1}
bx r2");
            cpu.AssembleBlock(loop, @"
first:
.rept 7
nop
.endr
b.n second
second:
nop
nop
str.n r1, [r0]
.rept 32
nop
.endr
b.n first");
            cpu.VectorTableOffset = vectors;
            cpu.PerformanceInMips = 10;

            // Populate and chain the two blocks while the instruction budget can fit both full bodies.
            RunFor(20_000);
            Expect(writes.Count >= 3 && writes.TrueForAll(write => write.Value == data),
                $"the warm loop completes repeated DMA STARTs, observed {writes.Count}");
            for(var index = 1; index < writes.Count; index++)
            {
                var elapsed = writes[index].Time - writes[index - 1].Time;
                Expect(elapsed == instructionsPerLoop * nanosecondsPerInstruction,
                    $"the cached loop accounts for all 44 instructions across block retries, observed {elapsed} ns between DMA STARTs");
            }

            // Leave the CPU halted for a full grant before resuming the cached blocks.
            var haltedCount = writes.Count;
            EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(100u));
            Expect(writes.Count == haltedCount, "A halted CPU must not issue another DMA START");
            cpu.PC = loop | 1;
            writes.Clear();
            var grantStart = machine.ClockSource.CurrentValue.Ticks;
            RunFor((instructionsBeforeAccess + 1) * nanosecondsPerInstruction);
            Expect(writes.Count == 1 && writes[0].Value == data,
                $"the short grant reaches one DMA START, observed {writes.Count} writes (PC={cpu.PC})");
            var delay = writes[0].Time - grantStart;
            Expect(delay == instructionsBeforeAccess * nanosecondsPerInstruction,
                $"the DMA START timestamp includes the first cached block and retried prefix, observed {delay} ns");
            Expect(cpu.PC.RawValue == addressAfterAccess,
                $"the short grant stops after DMA START, observed PC {cpu.PC}, expected 0x{addressAfterAccess:x}");
            Console.WriteLine("Guest DMA MMIO accounting preserves progress across a short execution grant");
            Environment.ExitCode = 0;

            void RunFor(ulong nanoseconds)
            {
                cpu.IsHalted = false;
                try
                {
                    EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(nanoseconds));
                }
                finally
                {
                    cpu.IsHalted = true;
                }
            }
        }

        private static void ConfigureTransfer(IBusController bus, ulong address, uint source, uint destination, uint control = 0)
        {
            bus.WriteDoubleWord(address, source);
            bus.WriteDoubleWord(address + 4, 0x02020000); // 32-bit source and destination, no source stride.
            bus.WriteDoubleWord(address + 8, 4);
            bus.WriteDoubleWord(address + 0x10, destination);
            bus.WriteDoubleWord(address + 0x14, 1u << 16); // One block with no destination stride.
            bus.WriteDoubleWord(address + 0x1c, (1u << 16) | control);
        }

        private static void Expect(bool condition, string description)
        {
            if(!condition)
            {
                throw new RecoverableException(description);
            }
        }

        private sealed class TransferObserver : IDoubleWordPeripheral
        {
            public TransferObserver(Action<long, uint> observe)
            {
                this.observe = observe;
            }

            public uint ReadDoubleWord(long offset) => 0;
            public void WriteDoubleWord(long offset, uint value) => observe(offset, value);
            public void Reset() { }

            private readonly Action<long, uint> observe;
        }
    }
}
