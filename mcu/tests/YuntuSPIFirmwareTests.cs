using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.DMA;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Peripherals.SPI;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuSPIFirmwareTests
    {
        public static void CheckYuntuOriginalSPIDMA(this IMachine machine, bool bankB, uint octetIntervalNs)
            => CheckDriver(machine, bankB, octetIntervalNs, recoverPartialSelection: false);

        public static void CheckYuntuOriginalSPIDMAPartialSelection(this IMachine machine, bool bankB, uint octetIntervalNs)
            => CheckDriver(machine, bankB, octetIntervalNs, recoverPartialSelection: true);

        private static void CheckDriver(IMachine machine, bool bankB, ulong octetIntervalNs, bool recoverPartialSelection)
        {
            Environment.ExitCode = 1;
            var (scheduler, initialize, startTransfer, getStatus, statePointer) = bankB
                ? (0x51220u, 0x1eb18u, 0x405e4u, 0x40a30u, 0x1fff9c5cu)
                : (0x52484u, 0x1f3f4u, 0x41818u, 0x41c64u, 0x1fff9c84u);
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var link = (YuntuSPILink)machine["sysbus.spiLink"];
            var exchangeTimed = typeof(YuntuSPILink).GetMethod("ExchangeTimed", BindingFlags.Instance | BindingFlags.NonPublic)
                .CreateDelegate<Action<byte[], TimeInterval, Action<byte[]>>>(link);
            var endSelection = typeof(YuntuSPILink).GetMethod("EndHostSelection", BindingFlags.Instance | BindingFlags.NonPublic)
                .CreateDelegate<Action>(link);
            var reachedScheduler = false;
            cpu.AddHook(scheduler, (_, _) =>
            {
                reachedScheduler = true;
                cpu.IsHalted = true;
            });
            cpu.IsHalted = false;
            RunFor(100_000_000);
            Expect(reachedScheduler && cpu.IsHalted, "original firmware reached the scheduler entry");

            // Keep IRQs active between calls without returning to the scheduler.
            cpu.AssembleBlock(CallEntry, $@"
cpsie i
ldr r5, =0x{Arguments:x}
poll:
ldr r4, [r5]
cmp r4, #0
beq poll
ldr r0, [r5, #4]
ldr r1, [r5, #8]
ldr r2, [r5, #12]
ldr r3, [r5, #16]
blx r4
ldr r1, =0x{Result:x}
str r0, [r1]
movs r1, #0
str r1, [r5]
b poll");
            bus.WriteDoubleWord(Arguments, 0);
            cpu.SP = Stack;
            cpu.PC = CallEntry | 1;
            cpu.IsHalted = false;
            Call(initialize);
            Expect(bus.ReadDoubleWord(statePointer) != 0 && (bus.ReadDoubleWord(0xe000e100) & 3) == 3,
                "original initialization installs the SPI state and enables both DMA interrupts");
            Expect((bus.ReadDoubleWord(SPI) & (1 | 4 | (1u << 10))) == 1 &&
                (bus.ReadDoubleWord(SPI + 4) & 0xc3000fff) == 0xc0000007,
                "original SPI4 configuration is a mode 3, 8-bit slave on active-low PCS0");
            Expect((bus.ReadDoubleWord(DMA + 0x40) & 0xffff) == 0x4243,
                "original DMA maps SPI4 TX to channel 0 and RX to channel 1");

            var spi = (YuntuSPI)machine["sysbus.spi4"];
            var dma = (YuntuDMA)machine["sysbus.dma"];
            var sram = (IBusPeripheral)machine["sysbus.sram"];
            var rxIRQ = (GPIO)dma.Connections[1];
            var dmaClock = ((YuntuIPC)machine["sysbus.ipc"]).CoreBusFrequency(8);
            Expect(dmaClock == 120_000_000, "original driver runs DMA at 120 MHz");

            if(recoverPartialSelection)
            {
                CheckTransfer(3, 3, transmit: false, receive: true, releasePartial: true);
                Console.WriteLine("Original SPI4 RX DMA resumes after PCS releases an incomplete octet");
            }
            else
            {
                CheckTransfer(513, 256, transmit: true, receive: true);
                CheckTransfer(37, 37, transmit: true, receive: false);
                CheckTransfer(37, 37, transmit: false, receive: true);
                Console.WriteLine("Original SPI4 driver DMA exchanges and interrupts verified");
            }

            Environment.ExitCode = 0;

            uint Call(uint function, uint r0 = 0, uint r1 = 0, uint r2 = 0, uint r3 = 0)
            {
                bus.WriteDoubleWord(Arguments + 4, r0);
                bus.WriteDoubleWord(Arguments + 8, r1);
                bus.WriteDoubleWord(Arguments + 12, r2);
                bus.WriteDoubleWord(Arguments + 16, r3);
                bus.WriteDoubleWord(Arguments, function | 1);
                RunFor(100_000);
                Expect(bus.ReadDoubleWord(Arguments) == 0, $"original routine 0x{function:x} returned (PC={cpu.PC})");
                return bus.ReadDoubleWord(Result);
            }

            void CheckTransfer(int length, int firstSelection, bool transmit, bool receive, bool releasePartial = false)
            {
                var outgoing = Enumerable.Range(0, length).Select(index => (byte)(0xa1 + index * 29)).ToArray();
                var incoming = Enumerable.Range(0, length).Select(index => (byte)(0x37 + index * 17)).ToArray();
                var canary = Enumerable.Repeat((byte)0xa5, length + 1).ToArray();
                bus.WriteBytes(outgoing, TX);
                bus.WriteBytes(canary, RX);
                Expect(Call(startTransfer, 4, transmit ? TX : 0, receive ? RX : 0, (uint)length) == 0,
                    "original SPI4 driver accepted the transfer");
                Expect(Call(getStatus, 4) == 2, "driver is busy before the master clocks any data");
                for(uint channel = 0; channel < 2; channel++)
                {
                    Expect((bus.ReadDoubleWord(DMA + 0x41c + 0x20 * channel) & 0x8078) == 0x8028,
                        $"original channel {channel} uses BWC=2, requests disabled on completion, completion IRQ and no CTS reload");
                }
                // TX-only transfers still drain DATA to a fixed scratch byte.
                var destination = bus.ReadDoubleWord(DMA + 0x430);
                var stride = (short)bus.ReadWord(DMA + 0x434);
                var lastAddress = (uint)(destination + (length - 1) * stride);
                var reads = new List<byte>(length);
                var edges = new List<(bool High, ulong Time)>();
                const long complete = 0x04;
                const uint rxChannelMask = 1u << 1;
                var acknowledgements = new List<(uint Mask, bool Pending)>();
                var clearedByHandler = false;
                var completionReads = new List<(uint Value, ulong Time)>();
                var controls = new List<(uint Enables, ulong Time)>();
                ulong lastRead = 0, lastWrite = 0;
                byte valueAtIRQ = 0;

                rxIRQ.AddStateChangedHook(RecordIRQ);
                bus.SetHookAfterPeripheralRead<byte>(spi, RecordData);
                bus.SetHookBeforePeripheralWrite<byte>(sram, RecordWrite);
                bus.SetHookBeforePeripheralWrite<uint>(dma, RecordAcknowledgement);
                bus.SetHookAfterPeripheralRead<uint>(dma, RecordCompletion);
                bus.SetHookAfterPeripheralRead<uint>(spi, RecordControl);
                try
                {
                    if(releasePartial)
                    {
                        ReleaseAfterPartialOctet();
                        Exchange(1, length - 1);
                    }
                    else if(firstSelection < length)
                    {
                        Exchange(0, 1, observeBusWait: true);
                        Exchange(1, firstSelection - 1);
                        endSelection();
                        Expect(edges.Count == 0 && bus.ReadByte(RX + (uint)firstSelection) == canary[firstSelection],
                            "the first PCS release leaves the transfer pending beyond its RX prefix");
                        Exchange(firstSelection, length - firstSelection - 1);
                        Exchange(length - 1, 1);
                    }
                    else
                    {
                        Exchange(0, length);
                    }
                    endSelection();
                }
                finally
                {
                    rxIRQ.RemoveStateChangedHook(RecordIRQ);
                    bus.SetHookAfterPeripheralRead<byte>(spi, null);
                    bus.SetHookBeforePeripheralWrite<byte>(sram, null);
                    bus.SetHookBeforePeripheralWrite<uint>(dma, null);
                    bus.SetHookAfterPeripheralRead<uint>(dma, null);
                    bus.SetHookAfterPeripheralRead<uint>(spi, null);
                }
                Expect(reads.SequenceEqual(incoming), "DMA reads each complete SPI4 octet once in wire order");
                Expect(edges.Count == 2 && edges[0].High && !edges[1].High, "RX DMA raises and clears IRQ1 once");
                Expect(acknowledgements.Count == 1 && acknowledgements[0] == (rxChannelMask, true) && clearedByHandler,
                    "the original IRQ1 handler acknowledges the pending RX completion with one W1C write");
                // BWC=2 stalls four cycles per access. Round the cumulative deadline only once.
                Expect(lastWrite == lastRead + Delay(4) && edges[0].Time == lastRead + Delay(8) && valueAtIRQ == incoming[^1],
                    "the last RX byte reaches SRAM four DMA cycles after DATA and IRQ1 rises after eight cycles");
                Expect(completionReads.Count == 1 && completionReads[0].Value == 0 &&
                    edges[0].Time < edges[1].Time && edges[1].Time < completionReads[0].Time,
                    $"IRQ1 must fall before the handler reads cleared DMA completion flags, edges={string.Join(", ", edges)}, reads={string.Join(", ", completionReads)}");
                Expect(controls.Count == 2 && controls[0].Enables == 0x30000000 && controls[1].Enables == 0x20000000 &&
                    completionReads[0].Time < controls[0].Time && controls[0].Time < controls[1].Time,
                    "after checking DMA completion the original IRQ1 handler reads SPI4 CTRL separately to disable RX then TX DMA");
                Expect(Call(getStatus, 4) == 0, "original SPI4 driver reports successful completion");
                Expect((bus.ReadDoubleWord(SPI) & 0x30000000) == 0 && (bus.ReadDoubleWord(DMA + 0x18) & 3) == 0,
                    "completion disables both SPI DMA sources and their channel requests");
                Expect((bus.ReadDoubleWord(DMA + 0x0c) & 3) == 0, "both DMA channels completed without error");
                var expectedRX = receive ? incoming : canary.Take(length);
                Expect(bus.ReadBytes(RX, length).SequenceEqual(expectedRX) && bus.ReadByte(RX + (uint)length) == canary[length],
                    "guest RX data matches the peer bytes and the buffer boundary is intact");

                ulong Delay(ulong cycles) => (cycles * TimeInterval.TicksPerSecond + dmaClock - 1) / dmaClock;

                byte RecordData(byte value, long offset)
                {
                    if(offset == 0x24 && bus.TryGetTransactionInitiator(out var source) && ReferenceEquals(source, dma))
                    {
                        reads.Add(value);
                        lastRead = machine.ClockSource.CurrentValue.Ticks;
                    }
                    return value;
                }

                byte RecordWrite(byte value, long offset)
                {
                    if(offset == lastAddress - 0x1fff0000L && bus.TryGetTransactionInitiator(out var source) && ReferenceEquals(source, dma))
                    {
                        lastWrite = machine.ClockSource.CurrentValue.Ticks;
                    }
                    return value;
                }

                void RecordIRQ(bool high)
                {
                    edges.Add((high, machine.ClockSource.CurrentValue.Ticks));
                    if(high) valueAtIRQ = bus.ReadByte(lastAddress);
                    else clearedByHandler = acknowledgements.Count == 1 && InReceiveHandler();
                }

                bool InReceiveHandler()
                {
                    const uint exceptionNumber = 0x1ff, dmaRxException = 16 + 1;
                    return bus.TryGetTransactionInitiator(out var source) && ReferenceEquals(source, cpu) &&
                        (cpu.CPSR.RawValue & exceptionNumber) == dmaRxException;
                }

                uint RecordAcknowledgement(uint value, long offset)
                {
                    if(offset == complete && InReceiveHandler())
                    {
                        acknowledgements.Add((value, rxIRQ.IsSet));
                    }
                    return value;
                }

                uint RecordCompletion(uint value, long offset)
                {
                    if(offset == complete && InReceiveHandler())
                    {
                        completionReads.Add((value, machine.ClockSource.CurrentValue.Ticks));
                    }
                    return value;
                }

                uint RecordControl(uint value, long offset)
                {
                    if(offset == 0 && InReceiveHandler())
                    {
                        controls.Add((value & 0x30000000, machine.ClockSource.CurrentValue.Ticks));
                    }
                    return value;
                }

                void ReleaseAfterPartialOctet()
                {
                    var exchangeBits = typeof(YuntuSPILink).GetMethod("ExchangeTimedBits", BindingFlags.Instance | BindingFlags.NonPublic)
                        .CreateDelegate<Action<byte[], TimeInterval, byte[], Action<byte[]>>>(link);
                    var frame = new byte[] { 3, 0, incoming[0], 0x0f, 0xb6 };
                    var replies = 0;
                    var replyTick = 0ul;
                    // Clock one intact byte and a sacrificial four-bit prefix. The next byte remains in the host burst.
                    exchangeBits(frame, TimeInterval.FromNanoseconds(octetIntervalNs), new byte[] { 8, 4, 8 }, _ =>
                    {
                        replies++;
                        replyTick = machine.ClockSource.CurrentValue.Ticks;
                    });
                    RunFor(octetIntervalNs + octetIntervalNs / 2);
                    Expect(replies == 0, "the timed burst is still pending after twelve SCK clocks");
                    CheckReceivePrefix();
                    var releaseTick = machine.ClockSource.CurrentValue.Ticks;
                    endSelection();
                    Expect(replies == 1 && frame[4] == byte.MaxValue, "PCS release returns one reply with the unclocked lane idle");
                    Expect(replyTick == releaseTick, "the canceled burst replies at the PCS release tick");
                    RunFor(2 * octetIntervalNs);
                    Expect(replies == 1, "the canceled clocks never return a second reply");
                    CheckReceivePrefix();
                    Expect(Call(getStatus, 4) == 2, "SPI4 driver remains busy until complete replacement octets arrive");

                    void CheckReceivePrefix()
                    {
                        Expect(edges.Count == 0 && bus.ReadByte(RX) == incoming[0] &&
                            bus.ReadBytes(RX + 1, length).SequenceEqual(canary.Skip(1)),
                            "only the intact octet reached the guest DMA buffer");
                    }
                }

                void Exchange(int offset, int count, bool observeBusWait = false)
                {
                    var frame = new byte[count + 2];
                    frame[0] = (byte)count;
                    frame[1] = (byte)(count >> 8);
                    Array.Copy(incoming, offset, frame, 2, count);
                    var replies = 0;
                    var replyTick = 0ul;
                    var observedBusWait = false;
                    var startTick = machine.ClockSource.CurrentValue.Ticks;
                    exchangeTimed(frame, TimeInterval.FromNanoseconds(octetIntervalNs), _ =>
                    {
                        replies++;
                        replyTick = machine.ClockSource.CurrentValue.Ticks;
                        if(observeBusWait)
                        {
                            observedBusWait = (bus.ReadDoubleWord(DMA) & 0x8f000000) == 0x81000000 &&
                                bus.ReadByte(RX) == canary[0];
                        }
                    });
                    var duration = (ulong)count * octetIntervalNs;
                    RunFor(duration + 10_000);
                    Expect(replies == 1, $"timed SPI master received {replies} replies for the {count}-byte burst at offset {offset}");
                    var expectedTicks = TimeInterval.FromNanoseconds(duration).Ticks;
                    Expect(replyTick - startTick == expectedTicks,
                        $"SPI burst at offset {offset} replied after {replyTick - startTick} ticks, expected {expectedTicks} for {count} bytes");
                    if(observeBusWait)
                    {
                        Expect(observedBusWait, "SPI RX DMA remains active before the BWC-delayed SRAM write");
                    }
                    for(var index = 0; index < count; index++)
                    {
                        var expectedTX = transmit ? outgoing[offset + index] : byte.MaxValue;
                        Expect(frame[index + 2] == expectedTX, $"SPI master received the expected byte at offset {offset + index}");
                    }
                }
            }
        }

        private static void RunFor(ulong nanoseconds)
            => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(nanoseconds));

        private static void Expect(bool value, string message)
        {
            if(!value) throw new RecoverableException(message);
        }

        private const uint DMA = 0x40008000, SPI = 0x4002e000;
        private const uint CallEntry = 0x2000f000;
        private const uint Arguments = 0x2000f0a0, Result = 0x2000f0b8, Stack = 0x2000e000;
        private const uint TX = 0x2000f400, RX = 0x2000f800;
    }
}
