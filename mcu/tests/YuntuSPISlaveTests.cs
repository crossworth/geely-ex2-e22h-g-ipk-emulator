using System;
using System.Collections.Generic;
using System.Reflection;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.DMA;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Peripherals.SPI;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuSPISlaveTests
    {
        public static void CheckYuntuSPISlaveBitOrder(this IMachine machine)
            => Check(machine, fixture => fixture.CheckBitOrder(), "SPI bit order checks passed");

        public static void CheckYuntuSPI4GuestFrameAcknowledge(this IMachine machine)
            => Check(machine, fixture => fixture.CheckGuestFrameAcknowledge(machine),
                "SPI4 FCIF acknowledgement follows the guest store");

        public static void CheckYuntuSPI4GuestReceiveRead(this IMachine machine)
            => Check(machine, fixture => fixture.CheckGuestReceiveRead(machine),
                "SPI4 RX FIFO interrupt follows the guest DATA read");

        public static void CheckYuntuSPI4GuestStatusReads(this IMachine machine)
            => Check(machine, fixture => fixture.CheckGuestStatusReads(machine),
                "SPI4 guest STS and RX FIFO reads bracket the DATA load");

        public static void CheckYuntuSPISlaveClock(this IMachine machine)
            => Check(machine, fixture => fixture.CheckClock(), "SPI clock checks passed");

        public static void CheckYuntuSPISlaveCommandFIFO(this IMachine machine)
            => Check(machine, fixture => fixture.CheckCommandFifo(), "SPI command FIFO checks passed");

        public static void CheckYuntuSPISlaveReceiveMatch(this IMachine machine)
            => Check(machine, fixture => fixture.CheckReceiveMatch(), "SPI receive match checks passed");

        public static void CheckYuntuSPISlaveFrames(this IMachine machine)
            => Check(machine, fixture => fixture.CheckFrames(), "SPI slave frame checks passed");

        public static void CheckYuntuSPI4SlavePads(this IMachine machine)
            => Check(machine, fixture => fixture.CheckPhysicalPads(machine), "SPI4 mode 3 shifts frames through the muxed pads");

        public static void CheckYuntuSPI4SlavePadResetDMA(this IMachine machine)
            => Check(machine, fixture => fixture.CheckPadResetDMA(machine),
                "SPI4 pad reset discards the partial word and DMA receives only the replacement");

        public static void CheckYuntuSPI4AutomaticSlavePads(this IMachine machine)
            => Check(machine, fixture => fixture.CheckAutomaticPads(machine), "SPI4 AUTOPCS shifts consecutive GPIO frames without external PCS");

        public static void CheckYuntuSPI4SlaveDMAClockGate(this IMachine machine)
            => Check(machine, fixture => fixture.CheckDMAClockGate((YuntuGPIO)machine["sysbus.gpioc"],
                (YuntuGPIO)machine["sysbus.gpiod"]), "SPI4 RX DMA can gate the slave clock without asserting IRQ");

        public static void CheckYuntuSPI4SlaveReceiveTriggerReset(this IMachine machine)
            => Check(machine, fixture =>
                {
                    fixture.CheckReceiveTriggerReset();
                    fixture.CheckFrameTriggerReset(machine);
                    fixture.CheckFrameTriggerPadSelection(machine);
                    fixture.CheckQueuedSPIExpirations(machine);
                },
                "SPI4 reset during RX_DATA preserves the new automatic selection");

        public static void CheckYuntuSPI4Mode0SlavePads(this IMachine machine)
            => Check(machine, fixture => fixture.CheckMode0Pads((YuntuGPIO)machine["sysbus.gpioc"],
                (YuntuGPIO)machine["sysbus.gpiod"]), "SPI4 mode 0 samples leading edges and releases SOUT");

        public static void CheckYuntuSPI4DualSlavePads(this IMachine machine)
            => Check(machine, fixture => fixture.CheckDualPads((YuntuGPIO)machine["sysbus.gpioc"],
                (YuntuGPIO)machine["sysbus.gpiod"]), "SPI4 dual mode 3 shifts two bits per clock through its pads");

        public static void CheckYuntuSPI0QuadSlavePads(this IMachine machine)
            => Check(machine, fixture => fixture.CheckQuadPads((YuntuSPI)machine["sysbus.spi0"],
                (YuntuGPIO)machine["sysbus.gpiob"], (YuntuGPIO)machine["sysbus.gpioe"]),
                "SPI0 quad slave shifts four bits per clock through its pads");

        public static void CheckYuntuSPI4DMABandwidth(this IMachine machine)
            => Check(machine, fixture => fixture.CheckDMABandwidth((YuntuSPI)machine["sysbus.spi0"]),
                "Mode 3 SPI4 DMA bandwidth checks passed");

        public static void CheckYuntuSPILinkPins(this IMachine machine)
            => Check(machine, fixture => fixture.CheckLinkPins((YuntuSPILink)machine["sysbus.spiLink"]),
                "SPI4 host link follows the configured data pins");

        public static void CheckYuntuSPILinkTimedDataRemux(this IMachine machine)
            => Check(machine, fixture =>
            {
                var link = (YuntuSPILink)machine["sysbus.spiLink"];
                fixture.CheckTimedDataRemux(link, useControl: false);
                fixture.CheckTimedDataRemux(link, useControl: true);
            }, "SPI4 timed host applies PCTRL and PINCFG changes on subsequent wire samples");

        public static void CheckYuntuSPILinkTimedWords(this IMachine machine)
            => Check(machine, fixture => fixture.CheckTimedWords((YuntuSPILink)machine["sysbus.spiLink"]),
                "SPI4 timed host link separates TX and RX word edges");

        public static void CheckYuntuSPILinkTimedPartialOctets(this IMachine machine)
            => Check(machine, fixture => fixture.CheckTimedPartialOctets((YuntuSPILink)machine["sysbus.spiLink"]),
                "SPI4 timed host link clocks and replies to nine-bit words");

        public static void CheckYuntuSPILinkTimedPartialRelease(this IMachine machine)
            => Check(machine, fixture => fixture.CheckTimedPartialRelease((YuntuSPILink)machine["sysbus.spiLink"]),
                "SPI4 host PCS release preserves committed bits in a partial octet");

        public static void CheckYuntuSPILinkMidOctetReleaseDMA(this IMachine machine)
            => Check(machine, fixture => fixture.CheckMidOctetReleaseDMA((YuntuSPILink)machine["sysbus.spiLink"]),
                "SPI4 host PCS release preserves wire samples and restarts RX DMA on the next octet");

        public static void CheckYuntuSPILinkMidOctetDisableDMA(this IMachine machine)
            => Check(machine, fixture => fixture.CheckMidOctetReleaseDMA((YuntuSPILink)machine["sysbus.spiLink"], Interruption.Disable),
                "SPI4 disable preserves wire samples and restarts RX DMA after re-enable");

        public static void CheckYuntuSPILinkMidOctetRemuxDMA(this IMachine machine)
            => Check(machine, fixture => fixture.CheckMidOctetReleaseDMA((YuntuSPILink)machine["sysbus.spiLink"], Interruption.Remux),
                "SPI4 PCS remux preserves wire samples and restarts RX DMA after ALT5 is restored");

        public static void CheckYuntuSPILinkMidOctetResetDMA(this IMachine machine)
            => Check(machine, fixture => fixture.CheckMidOctetReleaseDMA((YuntuSPILink)machine["sysbus.spiLink"], Interruption.Reset),
                "SPI4 peripheral reset preserves prior wire samples and discards partial RX data");

        private enum Interruption { Release, Disable, Remux, Reset }

        public static void CheckYuntuSPILinkTimedReset(this IMachine machine)
            => Check(machine, fixture => fixture.CheckTimedReset((YuntuSPILink)machine["sysbus.spiLink"]),
                "SPI4 timed host reset preserves the completed prefix and fresh burst");

        public static void CheckYuntuSPILinkTimedClockGate(this IMachine machine)
            => Check(machine, fixture => fixture.CheckTimedClockGate(machine, (YuntuSPILink)machine["sysbus.spiLink"],
                (YuntuGPIO)machine["sysbus.gpioc"], (YuntuGPIO)machine["sysbus.gpiod"]),
                "SPI4 timed host omits sampling edges while the functional clock is gated");

        private static void Check(IMachine machine, Action<SlaveFixture> checks, string successMessage)
        {
            Environment.ExitCode = 1;
            checks(new SlaveFixture(machine));
            Console.WriteLine(successMessage);
            Environment.ExitCode = 0;
        }

        private sealed class SlaveFixture
        {
            public SlaveFixture(IMachine machine)
            {
                bus = machine.SystemBus;
                spi = (YuntuSPI)machine["sysbus.spi4"];
                dma = (YuntuDMA)machine["sysbus.dma"];
                bus.WriteDoubleWord(0x4007d020, 1); // IPC CTRL8 enables DMA's bus clock.
            }

            public void CheckGuestFrameAcknowledge(IMachine machine)
            {
                var cpu = (YuntuCortexM)machine["sysbus.cpu"];
                RunTrial(useBoundary: true);
                RunTrial(useBoundary: false);

                void RunTrial(bool useBoundary)
                {
                    const uint vectors = 0x20000000, entry = 0x20000100, stack = 0x20003000;
                    const uint frameComplete = 1u << 3, transferComplete = 1u << 4, receiveReady = 1;
                    const uint cpuMips = 10, instructionsBeforeWrite = 41;
                    const byte transmitted = 0xa2, received = 0x4d;
                    const long statusAddress = SpiBase + Status;
                    var separator = useBoundary ? "b.n clear_fcif" : "nop";
                    cpu.Reset();
                    cpu.IsHalted = true;
                    bus.WriteDoubleWord(ClockControl, ClockReset);
                    bus.WriteDoubleWord(ClockControl, ClockEnabled);
                    Write(Configuration, 0xc0000007); // Mode 3, eight bits.
                    Write(Interrupts, frameComplete);
                    Write(Control, 1);
                    Write(Data, transmitted);
                    Equal(transmitted, spi.Transmit(received), "The slave completes its eight-bit exchange");
                    spi.FinishTransmission();
                    const uint observedFlags = frameComplete | transferComplete | receiveReady;
                    Equal(observedFlags, spi.ReadDoubleWord(Status) & observedFlags, "The exchange leaves FCIF, TCIF and RXIF pending");
                    Expect(spi.IRQ.IsSet, "FCIE asserts the slave IRQ");

                    bus.WriteDoubleWord(vectors, stack);
                    bus.WriteDoubleWord(vectors + 4, entry | 1);
                    cpu.VectorTableOffset = vectors;
                    cpu.PerformanceInMips = cpuMips;
                    cpu.AssembleBlock(entry, $@"
movw r0, #{statusAddress & 0xffff}
movt r0, #{statusAddress >> 16}
movs r1, #{frameComplete}
.rept {instructionsBeforeWrite - 4}
nop
.endr
{separator}
clear_fcif:
str r1, [r0]
wfi
b .");

                    ulong? enteredAt = null, clearedAt = null;
                    void RecordEntry(ICpuSupportingGdb _, ulong address)
                    {
                        cpu.SyncTime();
                        enteredAt ??= machine.ClockSource.CurrentValue.Ticks;
                    }
                    void RecordInterrupt(bool asserted)
                    {
                        if(!asserted)
                        {
                            clearedAt ??= machine.ClockSource.CurrentValue.Ticks;
                        }
                    }

                    cpu.AddHook(entry, RecordEntry);
                    spi.IRQ.AddStateChangedHook(RecordInterrupt);
                    try
                    {
                        cpu.IsHalted = false;
                        EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(12));
                    }
                    finally
                    {
                        cpu.IsHalted = true;
                        spi.IRQ.RemoveStateChangedHook(RecordInterrupt);
                        cpu.RemoveHook(entry, RecordEntry);
                    }

                    Expect(enteredAt.HasValue && clearedAt.HasValue, "The guest reaches and acknowledges the frame IRQ");
                    var delay = clearedAt - enteredAt;
                    var expectedDelay = 1000 * instructionsBeforeWrite / cpuMips;
                    Expect(delay == expectedDelay,
                        $"SPI4 FCIF W1C takes effect at its instruction boundary, expected {expectedDelay} ns after entry, got {delay} ns");
                    Equal(transferComplete | receiveReady, spi.ReadDoubleWord(Status) & observedFlags,
                        "Acknowledging FCIF preserves TCIF and RXIF");
                    Equal(received, spi.ReadDoubleWord(Data), "The receive FIFO retains the frame data");
                }
            }

            private void QueueGuestReceive(byte received)
            {
                const uint receiveReady = 1, completed = 8 | 16, mode3EightBits = 0xc0000007;
                const byte transmitted = 0xa2;
                bus.WriteDoubleWord(ClockControl, ClockEnabled);
                Write(Configuration, mode3EightBits);
                Write(Interrupts, receiveReady);
                Write(Control, 1);
                Write(Data, transmitted);
                Equal(transmitted, spi.Transmit(received), "The slave completes its eight-bit exchange");
                spi.FinishTransmission();
                Equal(completed | receiveReady, spi.ReadDoubleWord(Status) & (completed | receiveReady),
                    "The receive word is pending before the guest reads DATA");
                Expect(spi.IRQ.IsSet, "RXIE asserts the IRQ while RXIF is set");
            }

            public void CheckGuestReceiveRead(IMachine machine)
            {
                const uint vectors = 0x20000000, entry = 0x20000100, result = 0x20001000;
                const uint receiveReady = 1, completed = 8 | 16;
                const uint instructionsBeforeRead = 41, cpuMips = 10;
                const byte received = 0x4d;
                const long dataAddress = SpiBase + Data;
                var cpu = (YuntuCortexM)machine["sysbus.cpu"];
                cpu.IsHalted = true;
                QueueGuestReceive(received);

                bus.WriteDoubleWord(vectors, 0x20003000);
                bus.WriteDoubleWord(vectors + 4, entry | 1);
                bus.WriteDoubleWord(result, uint.MaxValue);
                cpu.VectorTableOffset = vectors;
                cpu.PerformanceInMips = cpuMips;
                cpu.AssembleBlock(entry, $@"
movw r0, #{dataAddress & 0xffff}
movt r0, #{dataAddress >> 16}
movw r1, #{result & 0xffff}
movt r1, #{result >> 16}
.rept {instructionsBeforeRead - 4}
nop
.endr
ldr r2, [r0]
str r2, [r1]
wfi
b .");

                ulong? enteredAt = null, clearedAt = null;
                cpu.AddHook(entry, RecordEntry);
                spi.IRQ.AddStateChangedHook(RecordInterrupt);
                try
                {
                    cpu.IsHalted = false;
                    EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(12));
                }
                finally
                {
                    cpu.IsHalted = true;
                    spi.IRQ.RemoveStateChangedHook(RecordInterrupt);
                    cpu.RemoveHook(entry, RecordEntry);
                }

                var delay = clearedAt - enteredAt;
                var expectedDelay = instructionsBeforeRead * 1000 / cpuMips;
                Expect(delay == expectedDelay,
                    $"SPI4 DATA read lowers the IRQ at its instruction boundary, expected {expectedDelay} ns after entry, got {delay} ns");
                Equal(received, bus.ReadDoubleWord(result), "The guest reads the queued RX word");
                Equal(completed, spi.ReadDoubleWord(Status) & (completed | receiveReady),
                    "Draining RX clears only RXIF and preserves completion flags");

                void RecordEntry(ICpuSupportingGdb _, ulong address)
                {
                    cpu.SyncTime();
                    enteredAt ??= machine.ClockSource.CurrentValue.Ticks;
                }

                void RecordInterrupt(bool asserted)
                {
                    if(!asserted) clearedAt ??= machine.ClockSource.CurrentValue.Ticks;
                }
            }

            public void CheckGuestStatusReads(IMachine machine)
            {
                const uint entry = 0x20001000, receiveReady = 1, transmitReady = 2, completed = 8 | 16;
                const long receiveCount = ReceiveFifo + 1, statusHigh = Status + 2;
                const uint mode3SixteenBits = 0xc000000f;
                var cpu = (YuntuCortexM)machine["sysbus.cpu"];
                cpu.IsHalted = true;
                bus.WriteDoubleWord(ClockControl, ClockEnabled);
                Write(Configuration, mode3SixteenBits);
                Write(Interrupts, receiveReady);
                Write(Control, 1);
                Write(Data, 0x1234);
                Equal(0x12, spi.Transmit(0xa5), "the first wire byte starts a 16-bit exchange");
                Expect(!spi.IRQ.IsSet, "the partial RX word keeps RXIF clear");
                Equal(0x34, spi.Transmit(0x9d), "the second wire byte completes the exchange");
                spi.FinishTransmission();
                Expect(spi.IRQ.IsSet, "the complete RX word asserts the slave IRQ");

                // At 10 MIPS, read the count byte and the upper STS halfword around the destructive DATA load.
                cpu.AssembleBlock(entry, $@"
cpsid i
movw r0, #{SpiBase & 0xffff}
movt r0, #{SpiBase >> 16}
.rept 21
nop
.endr
ldr.n r1, [r0, #{Status}]
nop
ldrb.w r2, [r0, #{receiveCount}]
nop
ldrh.n r3, [r0, #{Data}]
nop
ldrh.n r4, [r0, #{statusHigh}]
nop
ldrb.w r5, [r0, #{receiveCount}]
nop
ldr.n r6, [r0, #{Status}]
wfi
b .");
                cpu.PerformanceInMips = 10;
                cpu.SP = 0x20003000;
                cpu.PC = entry | 1;
                var reads = new List<(ulong Time, long Offset)>();
                var edges = new List<(ulong Time, bool Asserted)>();
                var start = machine.ClockSource.CurrentValue.Ticks;
                ulong Elapsed() => machine.ClockSource.CurrentValue.Ticks - start;
                void RecordIRQ(bool high) => edges.Add((Elapsed(), high));
                T RecordRead<T>(T value, long offset)
                {
                    reads.Add((Elapsed(), offset));
                    return value;
                }

                spi.IRQ.AddStateChangedHook(RecordIRQ);
                bus.SetHookAfterPeripheralRead<uint>(spi, RecordRead);
                bus.SetHookAfterPeripheralRead<ushort>(spi, RecordRead);
                bus.SetHookAfterPeripheralRead<byte>(spi, RecordRead);
                try
                {
                    cpu.IsHalted = false;
                    EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(6));
                }
                finally
                {
                    cpu.IsHalted = true;
                    bus.SetHookAfterPeripheralRead<byte>(spi, null);
                    bus.SetHookAfterPeripheralRead<ushort>(spi, null);
                    bus.SetHookAfterPeripheralRead<uint>(spi, null);
                    spi.IRQ.RemoveStateChangedHook(RecordIRQ);
                }

                Expect(reads.Count == 6 && reads[0] == (2_400UL, Status) && reads[1] == (2_600UL, receiveCount)
                    && reads[2] == (2_800UL, Data) && reads[3] == (3_000UL, statusHigh)
                    && reads[4] == (3_200UL, receiveCount) && reads[5] == (3_400UL, Status),
                    $"SPI4 guest reads must follow the six loads at 2400..3400 ns, got {string.Join(", ", reads)}");
                Expect(edges.Count == 1 && edges[0] == (2_800UL, false) && !spi.IRQ.IsSet,
                    $"SPI4 RX IRQ must drop once on the DATA halfword load, got {string.Join(", ", edges)}");
                Equal(StartOfFrame | completed | transmitReady | receiveReady, (uint)cpu.GetRegister(1).RawValue,
                    "STS marks the pending first word");
                Equal(1, (uint)cpu.GetRegister(2).RawValue, "one RX word before DATA");
                Equal(0xa59d, (uint)cpu.GetRegister(3).RawValue, "LDRH returns both bytes of the MSB-first payload");
                Equal(ReceiveEmpty >> 16, (uint)cpu.GetRegister(4).RawValue, "the upper STS halfword reports RX empty");
                Equal(0, (uint)cpu.GetRegister(5).RawValue, "no RX word remains after DATA");
                Equal(ReceiveEmpty | completed | transmitReady, (uint)cpu.GetRegister(6).RawValue,
                    "STS retains both completion flags after RXIF clears");
            }

            public void CheckBitOrder()
            {
                bus.WriteDoubleWord(ClockControl, ClockEnabled);
                Write(Configuration, 0xc0800007);
                Write(Interrupts, 1);
                Write(Control, 1);
                Write(Data, 0xb2);
                Equal(0x4d, spi.Transmit(0x34), "LSBF sends the low bit first");
                Equal(0x5000b, spi.ReadDoubleWord(Status), "transmitting a frame sets SPI status");
                Expect(spi.IRQ.IsSet, "receiving a frame asserts the IRQ");
                Equal(0x2c, spi.ReadDoubleWord(Data), "LSBF receives the low bit first");
                Expect(!spi.IRQ.IsSet, "draining RX clears the IRQ");
                spi.FinishTransmission();
                Equal(0x2001a, spi.ReadDoubleWord(Status), "idle status after draining RX and releasing chip-select");
                Write(Status, uint.MaxValue);
                Equal(0x20002, spi.ReadDoubleWord(Status), "write-one-to-clear preserves live FIFO status");
                Write(Configuration, 0xc0000007);
                Write(Data, 0xb2);
                Equal(0xb2, spi.Transmit(0x34), "MSB-first transmission retains byte order");
                Equal(0x34, spi.ReadDoubleWord(Data), "MSB-first reception retains byte order");
                spi.FinishTransmission();
            }

            public void CheckPhysicalPads(IMachine machine)
            {
                const ulong muxC = 0x40014000, muxD = 0x40015000, portDInput = 0x40011310;
                const int sck = 2, pcs = 3, sout = 6, sin = 7;
                const uint alt5 = 5u << 8, gpio = 1u << 8, mode3 = 0xc0000007;
                const uint receiveReady = 1, frameComplete = 8, transferComplete = 16, fifoErrors = 32 | 64;
                const uint fifoEmpty = 2u << 24, fifoOneWord = fifoEmpty | (1u << 8);
                const uint tx = 0x97, rx = 0x6b;
                var portC = (YuntuGPIO)machine["sysbus.gpioc"];
                var portD = (YuntuGPIO)machine["sysbus.gpiod"];

                portC.OnGPIO(sck, true);
                portC.OnGPIO(pcs, true);
                portD.OnGPIO(sin, false);
                bus.WriteDoubleWord(muxC + 4 * sck, alt5);
                bus.WriteDoubleWord(muxC + 4 * pcs, gpio);
                bus.WriteDoubleWord(muxD + 4 * sin, alt5);
                bus.WriteDoubleWord(muxD + 4 * sout, alt5);
                bus.WriteDoubleWord(ClockControl, ClockEnabled);
                Write(Configuration, mode3);
                Write(Interrupts, receiveReady | transferComplete);
                Write(Control, 1);
                Write(Data, tx);

                portC.OnGPIO(pcs, false);
                ClockBits(rx, 8);
                portC.OnGPIO(pcs, true);
                Equal(fifoOneWord, spi.ReadDoubleWord(TransmitFifo), "PCS0 in GPIO mode prevents SCK from consuming TX");
                Equal(fifoEmpty, spi.ReadDoubleWord(ReceiveFifo), "PCS0 in GPIO mode prevents SCK from publishing RX");
                Equal(0, spi.ReadDoubleWord(Status) & (frameComplete | transferComplete | fifoErrors),
                    "an assertion on an unmuxed PCS0 cannot complete a transfer");
                Expect(!spi.IRQ.IsSet, "a disconnected PCS0 cannot raise the SPI IRQ");

                bus.WriteDoubleWord(muxC + 4 * pcs, alt5);
                portC.OnGPIO(pcs, false);
                uint outgoing = 0;
                for(var bit = 7; bit >= 0; bit--)
                {
                    portC.OnGPIO(sck, false);
                    portD.OnGPIO(sin, (rx & (1u << bit)) != 0);
                    outgoing = (outgoing << 1) | ((bus.ReadDoubleWord(portDInput) >> sout) & 1);
                    Equal(tx >> bit, outgoing, "mode 3 drives each SOUT bit on the falling edge");
                    Equal(fifoEmpty, spi.ReadDoubleWord(ReceiveFifo), "falling SCK does not capture a mode 3 bit");
                    Expect(!spi.IRQ.IsSet, "the RX IRQ waits for the eighth rising edge");
                    portC.OnGPIO(sck, true);
                }

                Equal(fifoEmpty, spi.ReadDoubleWord(TransmitFifo), "the selected transfer consumes exactly one TX word");
                Equal(fifoOneWord, spi.ReadDoubleWord(ReceiveFifo), "the eighth rising edge publishes exactly one RX word");
                Equal(frameComplete | receiveReady, spi.ReadDoubleWord(Status) & (frameComplete | transferComplete | receiveReady | fifoErrors),
                    "an eight-bit frame completes while PCS0 stays asserted");
                Expect(spi.IRQ.IsSet, "receiving the complete frame raises the SPI IRQ");
                Equal(rx, spi.ReadDoubleWord(Data), "SIN supplies the RX byte in wire order");
                Expect(!spi.IRQ.IsSet, "reading the only RX word clears the RX IRQ");

                portC.OnGPIO(pcs, true);
                Equal(frameComplete | transferComplete, spi.ReadDoubleWord(Status) & (frameComplete | transferComplete | fifoErrors),
                    "deasserting PCS0 completes the physical transfer");
                Expect(spi.IRQ.IsSet, "PCS0 deassertion raises the transfer-complete IRQ");
                Write(Status, transferComplete);
                Expect(!spi.IRQ.IsSet, "acknowledging TCIF lowers the SPI IRQ");

                const uint destination = 0x20002000, rxDmaEnable = 1u << 28;
                const uint busy = 1u << 18;
                const byte untouched = 0xcd, dmaByte = 0x83;
                bus.WriteByte(destination, untouched);
                ArmSingleByteRxDMA(destination);
                Write(Status, frameComplete);
                Write(Control, 1 | rxDmaEnable);
                CheckInterruptedPCS(remux: false);
                CheckInterruptedPCS(remux: true);
                Write(Data, tx);
                portC.OnGPIO(pcs, false);
                Expect(!spi.FrameTrigger.IsSet, "a fresh PCS assertion clears FRAME after restoring ALT5");
                for(var bit = 7; bit >= 0; bit--)
                {
                    portC.OnGPIO(sck, false);
                    portD.OnGPIO(sin, (dmaByte & (1u << bit)) != 0);
                    Equal(untouched, bus.ReadByte(destination), "DMA does not see an unfinished word from the pad shifter");
                    portC.OnGPIO(sck, true);
                }
                Equal(dmaByte, bus.ReadByte(destination), "the eighth rising SCK edge transfers the received byte to RAM through DMA");
                Equal(fifoEmpty, spi.ReadDoubleWord(ReceiveFifo), "DMA consumes exactly the word assembled at the pads");
                Equal(1, dma.ReadDoubleWord(0x24) & 1, "the pad-driven DMA channel completes once");
                portC.OnGPIO(pcs, true);

                // Reassert PCS inside FRAME after aborting a four-bit prefix.
                Write(Control, 1);
                Write(Interrupts, transferComplete);
                Write(Status, frameComplete | transferComplete);
                Write(Data, tx);
                Write(Data, 0x42);
                portC.OnGPIO(pcs, false);
                ClockBits(0xd, 4);
                CheckStatus(busy | ReceiveEmpty, irq: false);
                var releasedAt = machine.ClockSource.CurrentValue.Ticks;
                ulong? selectedAt = null;
                spi.FrameTrigger.AddStateChangedHook(Reselect);
                try
                {
                    portC.OnGPIO(pcs, true);
                }
                finally
                {
                    spi.FrameTrigger.RemoveStateChangedHook(Reselect);
                }
                Expect(selectedAt == releasedAt && !spi.FrameTrigger.IsSet, "FRAME reasserts PCS and returns low in the release tick");
                // No further clock or register write should be needed to publish TCIF.
                CheckStatus(busy | ReceiveEmpty | transferComplete, irq: true);
                Write(Status, transferComplete);
                CheckStatus(busy | ReceiveEmpty, irq: false);
                ClockBits(rx >> 1, 7);
                CheckStatus(busy | ReceiveEmpty, irq: false);
                ClockBits(rx, 1);
                CheckStatus(busy | frameComplete | StartOfFrame | receiveReady, irq: false);
                Equal(rx, spi.ReadDoubleWord(Data), "SPI4 RX contains only the eight bits clocked after reselection");
                CheckStatus(busy | frameComplete | ReceiveEmpty, irq: false);
                portC.OnGPIO(pcs, true);
                CheckStatus(frameComplete | transferComplete | ReceiveEmpty, irq: true);

                Write(Status, frameComplete | transferComplete);
                Write(Data, tx);
                Write(Data, tx);
                portC.OnGPIO(pcs, false);
                CheckReceivePulse(rx, halfPeriod: 500);
                Run(4_327); // The host pauses with PCS asserted, then resumes at a different SCK rate.
                CheckReceivePulse(dmaByte, halfPeriod: 125);

                Write(Data, tx);
                ClockBits(rx >> 1, 7, halfPeriod: 500);
                // Both IPC writes land between the seventh sample and the next falling edge.
                machine.ScheduleAction(TimeInterval.FromNanoseconds(100), _ => bus.WriteDoubleWord(ClockControl, ClockGated));
                machine.ScheduleAction(TimeInterval.FromNanoseconds(300), _ => bus.WriteDoubleWord(ClockControl, ClockEnabled));
                CheckReceivePulse(rx, halfPeriod: 500, bits: 1);

                Write(Data, tx);
                ClockBits(rx >> 1, 7, halfPeriod: 500);
                bus.WriteDoubleWord(ClockControl, ClockGated);
                ClockBits(0, 2, halfPeriod: 125); // The faster SCK is visible, but neither zero belongs to the word.
                bus.WriteDoubleWord(ClockControl, ClockEnabled);
                Equal(fifoEmpty, spi.ReadDoubleWord(ReceiveFifo), "gated SCK edges leave the seven-bit prefix incomplete");
                CheckReceivePulse(rx, halfPeriod: 125, bits: 1);
                portC.OnGPIO(pcs, true);

                void CheckReceivePulse(uint value, ulong halfPeriod, int bits = 8)
                {
                    ClockBits(value, bits, halfPeriod);
                    Expect(spi.ReceiveDataTrigger.IsSet, "the eighth enabled rising SCK edge raises RX_DATA");
                    Equal(value, spi.ReadDoubleWord(Data), "the timed pad transfer publishes the sampled byte");
                    Run(2 * halfPeriod - 1);
                    Expect(spi.ReceiveDataTrigger.IsSet, "RX_DATA stays high until one external SCK period has elapsed");
                    Run(1);
                    Expect(!spi.ReceiveDataTrigger.IsSet, "RX_DATA falls after one SCK period even while the host is idle");
                }

                static void Run(ulong ns) => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(ns));

                void CheckInterruptedPCS(bool remux)
                {
                    Write(Data, 0xa0);
                    portC.OnGPIO(pcs, false);
                    ClockBits(0xb, 4);
                    CheckStatus(busy | ReceiveEmpty, irq: false);
                    Expect(!spi.FrameTrigger.IsSet, "PCS0 stays selected through the first four samples");
                    if(remux) bus.WriteDoubleWord(muxC + 4 * pcs, gpio);
                    else portC.ReleaseExternalInput(pcs);

                    // Losing the last PCS route ends the transfer. A floating ALT5 input has no known release level.
                    CheckStatus(ReceiveEmpty | (remux ? transferComplete : 0u), irq: remux);
                    Expect(spi.FrameTrigger.IsSet == remux, $"unexpected FRAME after interrupting PCS0, remux={remux}");
                    ClockBits(0xc, 4);
                    portC.OnGPIO(pcs, true);
                    if(remux) bus.WriteDoubleWord(muxC + 4 * pcs, alt5);
                    CheckStatus(ReceiveEmpty | (remux ? transferComplete : 0u), irq: remux);
                    Equal(untouched, bus.ReadByte(destination), "the interrupted 0xbc must not reach SRAM");
                    Equal(0, (DmaRequests | dma.ReadDoubleWord(0x24)) & 1, "RX DMA waits for a fresh complete byte");
                    Write(Status, transferComplete);
                    CheckStatus(ReceiveEmpty, irq: false);
                }

                void Reselect(bool high)
                {
                    if(!high) return;
                    selectedAt = machine.ClockSource.CurrentValue.Ticks;
                    portC.OnGPIO(pcs, false);
                }

                void ClockBits(uint value, int count, ulong halfPeriod = 0)
                {
                    for(var bit = count - 1; bit >= 0; bit--)
                    {
                        if(halfPeriod != 0) Run(halfPeriod);
                        portC.OnGPIO(sck, false);
                        portD.OnGPIO(sin, (value & (1u << bit)) != 0);
                        if(halfPeriod != 0)
                        {
                            Run(halfPeriod);
                            Expect(!spi.ReceiveDataTrigger.IsSet, "RX_DATA waits for the last rising SCK edge");
                        }
                        portC.OnGPIO(sck, true);
                    }
                }

                void CheckStatus(uint expected, bool irq)
                {
                    const uint observed = receiveReady | frameComplete | transferComplete | StartOfFrame | ReceiveEmpty | busy | fifoErrors;
                    Equal(expected, spi.ReadDoubleWord(Status) & observed, "SPI4 status during PCS0 interruption and reselection");
                    Expect(spi.IRQ.IsSet == irq, $"SPI4 transfer IRQ should be {irq} with status 0x{expected:x}");
                }
            }

            private void ArmSingleByteRxDMA(uint destination)
            {
                const ulong dmaBase = 0x40008000, descriptor = dmaBase + 0x400;
                const uint spi4RxRequest = 66, disableRequestAtCompletion = 1u << 3;
                bus.WriteDoubleWord(DmaMux, spi4RxRequest);
                bus.WriteDoubleWord(descriptor, (uint)(SpiBase + Data));
                bus.WriteDoubleWord(descriptor + 4, 0);
                bus.WriteDoubleWord(descriptor + 8, 1);
                bus.WriteDoubleWord(descriptor + 0x10, destination);
                bus.WriteDoubleWord(descriptor + 0x14, 0x10001);
                bus.WriteDoubleWord(descriptor + 0x1c, 0x10000 | disableRequestAtCompletion);
                bus.WriteDoubleWord(dmaBase + 0x18, 1);
            }

            public void CheckPadResetDMA(IMachine machine)
            {
                const int sck = 2, pcs = 3, sout = 6, sin = 7;
                const uint mode3 = 0xc0000007, rxDmaEnable = 1u << 28, destination = 0x20002000;
                const uint receiveReady = 1, frameComplete = 8, transferComplete = 16, fifoErrors = 32 | 64;
                const uint observed = receiveReady | frameComplete | transferComplete | fifoErrors;
                const uint fifoEmpty = 2u << 24, fifoOneWord = fifoEmpty | (1u << 8);
                const byte canary = 0xcd, replacementTx = 0x97, replacementRx = 0x36;
                var portC = (YuntuGPIO)machine["sysbus.gpioc"];
                var portD = (YuntuGPIO)machine["sysbus.gpiod"];
                portC.OnGPIO(sck, true);
                portC.OnGPIO(pcs, true);
                MuxHostLinkPins();
                bus.WriteByte(destination, canary);
                ArmSingleByteRxDMA(destination);
                Configure(0x6a);
                portC.OnGPIO(pcs, false);
                var assertions = 0u;
                spi.IRQ.AddStateChangedHook(CountIRQ);
                try
                {
                    // Leave the last low TX bit on PD6 with its matching sample still outstanding.
                    LaunchByte(0xff, 0x6a);
                    bus.WriteDoubleWord(ClockControl, ClockReset);
                    Expect(!portD.IsDrivingLow(sout) && !portD.IsDrivingHigh(sout), "IPC46 reset releases PD6");
                    CheckPending();

                    Configure(replacementTx);
                    portC.OnGPIO(sck, true);
                    Equal(fifoOneWord, spi.ReadDoubleWord(TransmitFifo), "a rise without a new launch leaves TX queued");
                    portC.ReleaseExternalInput(sck);
                    Equal(fifoOneWord, spi.ReadDoubleWord(TransmitFifo), "floating SCK without a pull cannot launch a TX bit");
                    portC.OnGPIO(sck, true);
                    Equal(fifoOneWord, spi.ReadDoubleWord(TransmitFifo), "restoring high SCK leaves the replacement queued");
                    CheckPending();
                    // With a pull-down, releasing the same high SCK really does launch bit 7.
                    const ulong clockPad = 0x40014000 + 4 * sck;
                    const uint alt5 = 5u << 8, pullEnable = 1u << 1;
                    bus.WriteDoubleWord(clockPad, alt5 | pullEnable);
                    portC.ReleaseExternalInput(sck);
                    Equal(fifoEmpty, spi.ReadDoubleWord(TransmitFifo), "a pulled-low clock launches the queued word");
                    Expect(portD.IsDrivingHigh(sout), "the pull-down launches the first high TX bit");
                    portD.OnGPIO(sin, false);
                    portC.OnGPIO(sck, true);
                    LaunchByte(replacementRx, replacementTx, firstBit: 6);
                    portC.OnGPIO(sck, true);
                    Equal(replacementRx, bus.ReadByte(destination), "only the eight fresh samples reach RAM");
                    Equal(1, dma.ReadDoubleWord(0x24) & 1, "the replacement completes RX DMA");
                    Equal(0, DmaRequests & 1, "DMA drains the replacement request");
                    Equal(fifoEmpty, spi.ReadDoubleWord(ReceiveFifo), "no stale RX word remains");
                    Equal(frameComplete, spi.ReadDoubleWord(Status) & observed, "the frame completes under continuous PCS");
                    Equal(1, assertions, "the eighth new rising edge raises the first SPI IRQ");
                    portC.OnGPIO(pcs, true);
                }
                finally
                {
                    spi.IRQ.RemoveStateChangedHook(CountIRQ);
                }

                void Configure(byte tx)
                {
                    bus.WriteDoubleWord(ClockControl, ClockEnabled);
                    Write(Configuration, mode3);
                    Write(Interrupts, observed);
                    Write(Control, 1 | rxDmaEnable);
                    Write(Data, tx);
                }

                void LaunchByte(byte rx, byte tx, int firstBit = 7)
                {
                    for(var bit = firstBit; bit >= 0; bit--)
                    {
                        portC.OnGPIO(sck, false);
                        portD.OnGPIO(sin, (rx & (1 << bit)) != 0);
                        Expect((tx & (1 << bit)) != 0 ? portD.IsDrivingHigh(sout) : portD.IsDrivingLow(sout),
                            $"PD6 drives TX bit {bit} on the falling edge");
                        CheckPending();
                        if(bit != 0) portC.OnGPIO(sck, true);
                    }
                }

                void CheckPending()
                {
                    Equal(0, assertions, "an incomplete frame cannot raise the SPI IRQ");
                    Equal(0, spi.ReadDoubleWord(Status) & observed, "no receive, completion or error flag before the last sample");
                    Equal(fifoEmpty, spi.ReadDoubleWord(ReceiveFifo), "partial data stays out of RX FIFO");
                    Equal(0, (DmaRequests | dma.ReadDoubleWord(0x24)) & 1, "RX DMA stays idle before a complete frame");
                    Equal(canary, bus.ReadByte(destination), "RX DMA preserves RAM before the final sample");
                }

                void CountIRQ(bool high)
                {
                    if(high) assertions++;
                }
            }

            public void CheckAutomaticPads(IMachine machine)
            {
                const ulong muxC = 0x40014000, muxD = 0x40015000, portDInput = 0x40011310;
                const int sck = 2, pcs = 3, sout = 6, sin = 7;
                const uint alt5 = 5u << 8, gpio = 1u << 8, mode3 = 0xc0000007;
                const uint automaticPcs = 1u << 25, pcs0ActiveHigh = 1u << 10, rxDmaEnable = 1u << 28;
                const uint enabled = 1 | pcs0ActiveHigh | rxDmaEnable, spi4RxRequest = 66;
                const uint receiveReady = 1, frameComplete = 8, transferComplete = 16, fifoErrors = 32 | 64, busy = 1u << 18;
                const uint completion = frameComplete | transferComplete;
                const uint fifoEmpty = 2u << 24, fifoOneWord = fifoEmpty | (1u << 8), fifoTwoWords = fifoEmpty | (2u << 8);
                var portA = (YuntuGPIO)machine["sysbus.gpioa"];
                var portC = (YuntuGPIO)machine["sysbus.gpioc"];
                var portD = (YuntuGPIO)machine["sysbus.gpiod"];

                portC.OnGPIO(sck, true);
                portC.OnGPIO(pcs, false);
                portD.OnGPIO(sin, false);
                bus.WriteDoubleWord(muxC + 4 * sck, alt5);
                bus.WriteDoubleWord(muxC + 4 * pcs, gpio);
                bus.WriteDoubleWord(muxD + 4 * sin, alt5);
                bus.WriteDoubleWord(muxD + 4 * sout, alt5);
                bus.WriteDoubleWord(ClockControl, ClockEnabled);
                bus.WriteByte(DmaMux, (byte)spi4RxRequest);
                Write(Configuration, mode3);
                Write(Interrupts, transferComplete);
                Write(Control, enabled);
                Write(Data, 0x97);
                Write(Data, 0x34);

                ClockFrame(0x13, fifoEmpty);
                Equal(fifoTwoWords, spi.ReadDoubleWord(TransmitFifo), "clocking with AUTOPCS off preserves both TX words");
                Equal(fifoEmpty, spi.ReadDoubleWord(ReceiveFifo), "an unmuxed PCS with AUTOPCS off leaves RX empty");
                Equal(0, spi.ReadDoubleWord(Status) & (busy | completion | fifoErrors), "unselected clocks do not start or finish a frame");
                Equal(0, DmaRequests & 1, "unselected clocks do not request RX DMA");

                Write(Control, enabled | automaticPcs);
                CheckTwoFrames(externalPcsHeld: false);

                Write(Status, completion);
                bus.WriteDoubleWord(muxC + 4 * pcs, alt5);
                portC.OnGPIO(pcs, true);
                Write(Data, 0x97);
                Write(Data, 0x34);
                CheckTwoFrames(externalPcsHeld: true);
                portC.OnGPIO(pcs, false);

                // With active-low PCS, a falling SCK while deselected cannot launch the first mode 3 bit.
                Write(Control, 0);
                portC.OnGPIO(pcs, true);
                Write(Status, completion);
                Write(Control, 1 | automaticPcs | rxDmaEnable);
                Write(Data, 0x97);
                portC.OnGPIO(sck, false);
                portC.OnGPIO(pcs, false);
                portC.OnGPIO(sck, true);
                Equal(fifoOneWord, spi.ReadDoubleWord(TransmitFifo), "asserting PCS with SCK low does not consume TX");
                Equal(0, spi.ReadDoubleWord(Status) & (busy | completion | fifoErrors), "a trailing edge alone leaves AUTOPCS idle");
                const ulong tmuClock = 0x4007d120, tmuOut0 = 0x40048004, pa1Mux = 0x40012004;
                const uint spi4FrameSource = 81, alt7 = 7u << 8, frameOut = 1u << 1;
                bus.WriteDoubleWord(tmuClock, 1);
                bus.WriteDoubleWord(pa1Mux, alt7);
                bus.WriteDoubleWord(tmuOut0, spi4FrameSource);
                var frameHigh = false;
                var released = false;
                portA.OutputsChanged += ObserveFrame;
                try
                {
                    Equal(0x97, ClockFrame(0x6b, fifoEmpty), "the first selected falling edge launches the first TX bit");
                    CheckCompletion(fifoOneWord, fifoEmpty, externalPcsHeld: true);
                    Equal(0x6b, spi.ReadDoubleWord(Data), "RX contains only the eight selected clock pairs");
                    Expect(frameHigh && !released, "SPI4 FRAME rises on PA1 after the eighth sample");

                    // The peer releases PCS on the falling FRAME edge of the next selection.
                    Write(Data, 0x34);
                    portC.OnGPIO(sck, false);
                    Expect(released, "the leading edge lowers FRAME and releases PCS0 through the peer");
                    Equal(fifoOneWord, spi.ReadDoubleWord(TransmitFifo), "the canceled edge leaves the next TX word queued");
                    Equal(0, spi.ReadDoubleWord(Status) & busy, "the canceled edge cannot restart SPI4 while PCS0 is high");
                    portC.OnGPIO(sck, true);
                    Equal(fifoEmpty, spi.ReadDoubleWord(ReceiveFifo), "the unselected trailing edge cannot publish RX");

                    Write(Status, completion);
                    portC.OnGPIO(pcs, false);
                    Equal(0x34, ClockFrame(0xa6, fifoEmpty), "the next selection transfers the preserved TX word");
                    CheckCompletion(fifoOneWord, fifoEmpty, externalPcsHeld: true);
                    Equal(0xa6, spi.ReadDoubleWord(Data), "the next selection receives eight fresh RX bits");
                    Equal(fifoEmpty, spi.ReadDoubleWord(ReceiveFifo), "the second complete frame drains both FIFOs");
                }
                finally
                {
                    portA.OutputsChanged -= ObserveFrame;
                    portC.OnGPIO(pcs, true);
                    bus.WriteDoubleWord(tmuOut0, 0);
                }

                void ObserveFrame(uint outputs)
                {
                    var previous = frameHigh;
                    frameHigh = (outputs & frameOut) != 0;
                    if(!previous || frameHigh || released) return;
                    released = true;
                    portC.OnGPIO(pcs, true);
                }

                void CheckTwoFrames(bool externalPcsHeld)
                {
                    var first = ClockFrame(0x6b, fifoEmpty);
                    CheckCompletion(fifoOneWord, fifoOneWord, externalPcsHeld);
                    Equal(0x97, first, "the first automatic frame drives the queued SOUT byte");
                    Write(Status, completion);
                    Expect(!spi.IRQ.IsSet, "acknowledging the first TCIF drops the IRQ with RX still queued");
                    Equal(0, spi.ReadDoubleWord(Status) & busy, "acknowledging TCIF leaves automatic selection idle until another SCK edge");

                    var second = ClockFrame(0xa6, fifoOneWord);
                    CheckCompletion(fifoTwoWords, fifoEmpty, externalPcsHeld);
                    Equal(0x34, second, "the second automatic frame drives the next SOUT byte");
                    Equal(0x6b, spi.ReadDoubleWord(Data), "the first automatic frame publishes its own SIN byte");
                    Equal(1, DmaRequests & 1, "one RX word keeps DMA requested after reading the first");
                    Equal(0xa6, spi.ReadDoubleWord(Data), "the second automatic frame publishes its own SIN byte");
                    Equal(0, DmaRequests & 1, "reading both frames clears the RX DMA request");
                }

                uint ClockFrame(byte incoming, uint rxBefore)
                {
                    var outgoing = 0u;
                    for(var bit = 7; bit >= 0; bit--)
                    {
                        portC.OnGPIO(sck, false);
                        portD.OnGPIO(sin, (incoming & (1u << bit)) != 0);
                        outgoing = (outgoing << 1) | ((bus.ReadDoubleWord(portDInput) >> sout) & 1);
                        Equal(rxBefore, spi.ReadDoubleWord(ReceiveFifo), "RX waits for the eighth rising edge");
                        Equal(0, spi.ReadDoubleWord(Status) & completion, "frame completion waits for the eighth rising edge");
                        Expect(!spi.IRQ.IsSet, "TCIE remains inactive before the last sample");
                        portC.OnGPIO(sck, true);
                    }
                    return outgoing;
                }

                void CheckCompletion(uint rxFifo, uint txFifo, bool externalPcsHeld)
                {
                    if(externalPcsHeld)
                    {
                        EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(1_000));
                    }
                    Equal(rxFifo, spi.ReadDoubleWord(ReceiveFifo), "the last rising edge publishes one automatic frame");
                    Equal(txFifo, spi.ReadDoubleWord(TransmitFifo), "each automatic frame consumes one TX word");
                    var pcsState = externalPcsHeld ? "with external PCS still asserted" : "with PCS unmuxed";
                    Equal(completion | receiveReady, spi.ReadDoubleWord(Status) & (busy | completion | fifoErrors | receiveReady),
                        $"automatic PCS release finishes the frame and transfer {pcsState}");
                    Expect(spi.IRQ.IsSet, "TCIE signals the automatic transfer completion");
                    Equal(1, DmaRequests & 1, "each automatic frame raises the RX DMA request");
                }
            }

            public void CheckDMAClockGate(YuntuGPIO portC, YuntuGPIO portD)
            {
                const ulong muxC = 0x40014000, muxD = 0x40015000;
                const ulong dmaBase = 0x40008000, descriptor = dmaBase + 0x400;
                const ulong requestEnable = dmaBase + 0x18, done = dmaBase + 0x24;
                const uint clockValue = 0x20002000, spi4RxRequest = 66;
                const int sck = 2, pcs = 3, sout = 6, sin = 7;
                const uint alt5 = 5u << 8, mode3 = 0xc0000007, rx = 0x6b;
                const uint receiveReady = 1, rxDmaEnable = 1u << 28;
                const uint fifoEmpty = 2u << 24, fifoOneWord = fifoEmpty | (1u << 8);
                const uint channel0 = 1, disableRequestAtCompletion = 1u << 3;

                portC.OnGPIO(sck, true);
                portC.OnGPIO(pcs, true);
                bus.WriteDoubleWord(muxC + 4 * sck, alt5);
                bus.WriteDoubleWord(muxC + 4 * pcs, alt5);
                bus.WriteDoubleWord(muxD + 4 * sin, alt5);
                bus.WriteDoubleWord(muxD + 4 * sout, alt5);
                bus.WriteDoubleWord(ClockControl, ClockEnabled);

                // The SPI4 RX request copies the gate value from RAM to IPC without reading SPI DATA.
                bus.WriteDoubleWord(clockValue, ClockGated);
                bus.WriteDoubleWord(DmaMux, spi4RxRequest);
                bus.WriteDoubleWord(descriptor, clockValue);
                bus.WriteDoubleWord(descriptor + 4, 0x02020000); // 32-bit source and destination.
                bus.WriteDoubleWord(descriptor + 8, sizeof(uint));
                bus.WriteDoubleWord(descriptor + 0x10, (uint)ClockControl);
                bus.WriteDoubleWord(descriptor + 0x14, 1u << 16);
                bus.WriteDoubleWord(descriptor + 0x1c, (1u << 16) | disableRequestAtCompletion);
                bus.WriteDoubleWord(requestEnable, channel0);
                Write(Configuration, mode3);
                Write(Interrupts, receiveReady);
                Write(Control, rxDmaEnable | 1);
                Write(Data, 0x97);

                portC.OnGPIO(pcs, false);
                for(var bit = 7; bit >= 0; bit--)
                {
                    portC.OnGPIO(sck, false);
                    portD.OnGPIO(sin, (rx & (1u << bit)) != 0);
                    Equal(ClockEnabled, bus.ReadDoubleWord(ClockControl), "DMA leaves the clock running before the final sample");
                    Equal(fifoEmpty, spi.ReadDoubleWord(ReceiveFifo), "only the eighth rising edge publishes RX");
                    Expect(!spi.IRQ.IsSet, "the IRQ stays low during the incomplete word");
                    portC.OnGPIO(sck, true);
                }

                Equal(ClockGated, bus.ReadDoubleWord(ClockControl), "the RX DMA gates SPI4 at word completion");
                Equal(channel0, bus.ReadDoubleWord(done) & channel0, "the DMA gate write completes the one descriptor");
                Equal(0, DmaRequests & channel0, "gating lowers the RX DMA request");
                Equal(fifoOneWord, spi.ReadDoubleWord(ReceiveFifo), "the DMA clock write leaves the received word queued");
                Equal(receiveReady, spi.ReadDoubleWord(Status) & receiveReady, "the queued word keeps RXIF set while gated");
                Expect(!spi.IRQ.IsSet, "the same word that gates SPI cannot reassert IRQ while the gate is closed");

                bus.WriteDoubleWord(ClockControl, ClockEnabled);
                Expect(spi.IRQ.IsSet, "reopening the gate exposes the retained RXIF interrupt");
                Equal(rx, spi.ReadDoubleWord(Data), "the original received word survives the clock gate");
                Expect(!spi.IRQ.IsSet, "draining the RX FIFO clears the IRQ");
                portC.OnGPIO(pcs, true);

                // The next command releases SOUT before the completed word's RX request is published.
                const uint maskTransmit = 1u << 18;
                Write(Data, 0xff);
                Write(Configuration, mode3 | maskTransmit);
                portC.OnGPIO(pcs, false);
                var gated = false;
                portD.OutputsChanged += GateOnRelease;
                try
                {
                    for(var bit = 7; bit >= 0; bit--)
                    {
                        portC.OnGPIO(sck, false);
                        portD.OnGPIO(sin, (rx & (1u << bit)) != 0);
                        Expect(!gated, "SOUT stays high until the frame completes");
                        portC.OnGPIO(sck, true);
                    }
                }
                finally
                {
                    portD.OutputsChanged -= GateOnRelease;
                }
                Expect(gated && !spi.IRQ.IsSet, "masking TX gates SPI4 before the receive IRQ");
                Equal(0, DmaRequests & channel0, "the gated slave cannot assert RX DMA after releasing SOUT");
                bus.WriteDoubleWord(ClockControl, ClockEnabled);
                Equal(channel0, DmaRequests & channel0, "reopening the gate publishes the retained request");
                Equal(rx, spi.ReadDoubleWord(Data), "the queued byte survives the command change");
                Equal(0, DmaRequests & channel0, "the RX request clears after reading DATA");
                portC.OnGPIO(pcs, true);

                void GateOnRelease(uint levels)
                {
                    if((levels & (1u << sout)) != 0) return;
                    gated = true;
                    bus.WriteDoubleWord(ClockControl, ClockGated);
                }
            }

            public void CheckReceiveTriggerReset()
            {
                const uint enableWithAutoPCS = (1u << 25) | 1;
                const uint mode3 = 0xc0000000, frame8 = 7, frame16 = 15;
                const uint frameComplete = 8, transferComplete = 16, busy = 1u << 18;
                const uint completionAndBusy = frameComplete | transferComplete | busy;
                const uint fifoEmpty = 2u << 24, fifoOneWord = fifoEmpty | (1u << 8);
                bus.WriteDoubleWord(ClockControl, ClockEnabled);
                Write(Configuration, mode3 | frame8);
                Write(Control, enableWithAutoPCS);
                Write(Data, 0x97);

                uint pulses = 0, firstNewOctet = 0;
                spi.ReceiveDataTrigger.AddStateChangedHook(ResetAndStartSelection);
                try
                {
                    Equal(0x97, spi.Transmit(0x6b), "the original frame sends its queued byte");
                    Equal(1, pulses, "the original frame raises RX_DATA and starts the replacement selection");
                    Equal(0x12, firstNewOctet, "the first octet comes from the replacement TX word");
                    Equal(busy, spi.ReadDoubleWord(Status) & completionAndBusy,
                        "the expired frame cannot close the incomplete replacement selection");
                    Equal(fifoEmpty, spi.ReadDoubleWord(ReceiveFifo), "only a complete replacement word can reach RX FIFO");

                    Equal(0x34, spi.Transmit(0xb2), "the second octet comes from the same replacement TX word");
                    Equal(2, pulses, "only the completed replacement word raises the next RX_DATA pulse");
                    Equal(frameComplete | transferComplete, spi.ReadDoubleWord(Status) & completionAndBusy,
                        "the replacement selection completes when its own last octet arrives");
                    Equal(fifoOneWord, spi.ReadDoubleWord(ReceiveFifo), "the reset removed old RX data and the new word arrives once");
                    Equal(0xa1b2, spi.ReadDoubleWord(Data), "the new word contains both replacement octets");
                }
                finally
                {
                    spi.ReceiveDataTrigger.RemoveStateChangedHook(ResetAndStartSelection);
                }

                void ResetAndStartSelection(bool level)
                {
                    if(!level || ++pulses != 1) return;
                    bus.WriteDoubleWord(ClockControl, ClockReset);
                    bus.WriteDoubleWord(ClockControl, ClockEnabled);
                    Write(Configuration, mode3 | frame16);
                    Write(Control, enableWithAutoPCS);
                    Write(Data, 0x1234);
                    firstNewOctet = spi.Transmit(0xa1);
                }
            }

            public void CheckFrameTriggerReset(IMachine machine)
            {
                const ulong systemClock = 0x4007c000, dmaClock = 0x4007d020;
                const ulong dmaBase = 0x40008000, descriptor = dmaBase + 0x400;
                const ulong oldDestination = 0x20002000, destination = oldDestination + 1;
                const uint mode3 = 0xc0000000, frame9 = 8, frame8 = 7;
                const uint automaticPCSWithReceiveDMA = (1u << 28) | (1u << 25) | 1u;
                const uint bandwidthDelay = 2u << 4, disableRequestOnDone = 1u << 3;
                const uint dmaActive = 1u << 31, spi4RXRequest = 0x42, busy = 1u << 18;
                const byte canary = 0xa5;

                bus.WriteDoubleWord(ClockControl, ClockReset);
                Configure(frame9, oldDestination, bandwidthDelay);
                Write(Data, 0x1ff);
                Write(Data, 0x100);
                Equal(0xff, spi.Transmit(0x00), "the first eight clocks begin the old nine-bit frame");
                Equal(0xc0, spi.Transmit(0x00), "the next octet finishes one frame and starts the next under AUTOPCS");
                Expect((dma.ReadDoubleWord(0) & dmaActive) != 0 && bus.ReadByte(oldDestination) == canary,
                    "the completed frame has a pending bandwidth-delayed DMA write before machine reset");

                var reset = false;
                spi.FrameTrigger.AddStateChangedHook(ResetAtFrameEnd);
                try
                {
                    var tail = spi.Transmit(0x2d);
                    Expect(reset, "the end of the second nine-bit frame resets the machine");
                    Equal(0x3f, tail, "the expired host octet preserves two old TX bits and leaves its six remaining clocks idle");
                    Equal(0, spi.ReadDoubleWord(Status) & busy, "the expired host octet never selects the fresh controller");
                    Equal(0x91, spi.Transmit(0xe2), "the fresh frame starts with all eight bits of the replacement TX word");
                    EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(5u));
                    Equal(canary, bus.ReadByte(oldDestination), "the abandoned RX DMA never writes at its old deadline");
                    Equal(0xe2, bus.ReadByte(destination), "the replacement DMA writes only the new octet");
                    Equal(1, dma.ReadDoubleWord(0x24) & 1, "only the replacement RX DMA completes");
                }
                finally
                {
                    spi.FrameTrigger.RemoveStateChangedHook(ResetAtFrameEnd);
                }

                void Configure(uint frameSize, ulong target, uint bandwidth)
                {
                    bus.WriteDoubleWord(systemClock, 3); // 12 MHz SIRC.
                    bus.WriteDoubleWord(systemClock + 4, 0x00000300);
                    bus.WriteDoubleWord(dmaClock, 1);
                    bus.WriteDoubleWord(ClockControl, ClockEnabled);
                    bus.WriteByte(target, canary);
                    bus.WriteDoubleWord(DmaMux, spi4RXRequest);
                    bus.WriteDoubleWord(descriptor, (uint)(SpiBase + Data));
                    bus.WriteDoubleWord(descriptor + 4, 0);
                    bus.WriteDoubleWord(descriptor + 8, 1);
                    bus.WriteDoubleWord(descriptor + 0x10, (uint)target);
                    bus.WriteDoubleWord(descriptor + 0x14, 0x10000);
                    bus.WriteDoubleWord(descriptor + 0x1c, 0x10000 | disableRequestOnDone | bandwidth);
                    bus.WriteDoubleWord(dmaBase + 0x18, 1);
                    Write(Configuration, mode3 | frameSize);
                    Write(Control, automaticPCSWithReceiveDMA);
                }

                void ResetAtFrameEnd(bool level)
                {
                    if(!level || reset) return;
                    reset = true;
                    machine.Reset();
                    ((CortexM)machine["sysbus.cpu"]).IsHalted = true;
                    bus.WriteByte(oldDestination, canary);
                    Configure(frame8, destination, 0);
                    Write(Data, 0x91);
                }
            }

            public void CheckFrameTriggerPadSelection(IMachine machine)
            {
                const ulong tmuClock = 0x4007d120, tmuOut0 = 0x40048004, pa1Mux = 0x40012004;
                const uint spi4FrameSource = 81, alt7 = 7u << 8, mode3NineBits = 0xc0000008;
                const uint enableWithAutoPCS = (1u << 25) | 1, fifoEmpty = 2u << 24;
                const uint oldTransmit = 0x12c, replacementTransmit = 0x1aa, replacementReceive = 0x1a2;
                const int frameOut = 1, sck = 2, pcs = 3, sin = 7;
                var portA = (YuntuGPIO)machine["sysbus.gpioa"];
                var portC = (YuntuGPIO)machine["sysbus.gpioc"];
                var portD = (YuntuGPIO)machine["sysbus.gpiod"];

                bus.WriteDoubleWord(ClockControl, ClockReset);
                portC.OnGPIO(sck, true);
                portC.OnGPIO(pcs, true);
                MuxHostLinkPins();
                bus.WriteDoubleWord(tmuClock, 1);
                bus.WriteDoubleWord(pa1Mux, alt7);
                bus.WriteDoubleWord(tmuOut0, spi4FrameSource);
                bus.WriteDoubleWord(ClockControl, ClockEnabled);
                Write(Configuration, mode3NineBits);
                Write(Control, enableWithAutoPCS);
                Write(Data, oldTransmit);
                Write(Data, replacementTransmit);

                var replacementStarted = false;
                portA.OutputsChanged += StartAtFrame;
                try
                {
                    Equal(0x96, spi.Transmit(0x6b), "the virtual peer shifts the first eight bits of its nine-bit frame");
                    Expect(!replacementStarted, "FRAME has not risen on the TMU output before the ninth sample");
                    var tail = spi.Transmit(0x9d);
                    Expect(replacementStarted, "the ninth sample causes TMU OUT0 to start a physical-pad selection");
                    Equal(0x7f, tail, "the old octet returns its last TX bit followed by seven idle bits");
                    Equal(0xd7, spi.ReadDoubleWord(Data), "the old frame keeps its nine original RX bits");
                    Equal(fifoEmpty, spi.ReadDoubleWord(ReceiveFifo), "only the first pad sample has reached the new shifter");

                    for(var bit = 7; bit > 0; bit--) ClockReplacementBit(bit);
                    Equal(fifoEmpty, spi.ReadDoubleWord(ReceiveFifo), "eight physical samples leave the replacement frame incomplete");
                    ClockReplacementBit(0);
                    Equal(replacementReceive, spi.ReadDoubleWord(Data), "the replacement frame receives exactly its nine physical samples");
                    Equal(fifoEmpty, spi.ReadDoubleWord(ReceiveFifo), "the virtual tail leaves no extra RX word");
                }
                finally
                {
                    portA.OutputsChanged -= StartAtFrame;
                    portC.OnGPIO(pcs, true);
                    bus.WriteDoubleWord(tmuOut0, 0);
                }

                void StartAtFrame(uint outputs)
                {
                    if(replacementStarted || (outputs & (1u << frameOut)) == 0) return;
                    replacementStarted = true;
                    portC.OnGPIO(pcs, false);
                    ClockReplacementBit(8);
                }

                void ClockReplacementBit(int bit)
                {
                    portC.OnGPIO(sck, false);
                    portD.OnGPIO(sin, (replacementReceive & (1u << bit)) != 0);
                    portC.OnGPIO(sck, true);
                }
            }

            public void CheckQueuedSPIExpirations(IMachine machine)
            {
                const ulong master0 = 0x4002a000, master1 = 0x4002b000, ipc0 = 0x4007d0a8, ipc1 = 0x4007d0ac;
                const ulong portB = 0x40013000, portD = 0x40015000, portE = 0x40016000;
                const uint alt3 = 3u << 8, mode3 = 0xc0000007, divideByTwo = 1u << 27;
                const uint slowSCK = 0x0517022e, fastSCK = 0x05020204;
                const uint receiveReady = 1;
                var firstMaster = (YuntuSPI)machine["sysbus.spi0"];
                var secondMaster = (YuntuSPI)machine["sysbus.spi1"];
                var gpioe = (YuntuGPIO)machine["sysbus.gpioe"];

                bus.WriteDoubleWord(0x4007c000, 3); // 12 MHz SIRC.
                bus.WriteDoubleWord(0x4007c004, 0x00000300);
                for(var pin = 0; pin < 4; pin++) bus.WriteDoubleWord(portB + (ulong)(4 * pin), alt3);
                bus.WriteDoubleWord(portD + 2 * 4, alt3); // SPI1 SOUT.
                bus.WriteDoubleWord(portD + 3 * 4, alt3); // SPI1 PCS0.
                bus.WriteDoubleWord(portE + 3 * 4, alt3); // SPI1 SIN.
                bus.WriteDoubleWord(portE + 9 * 4, alt3); // SPI1 SCK.
                MuxHostLinkPins();

                bus.WriteDoubleWord(ClockControl, ClockReset);
                bus.WriteDoubleWord(ClockControl, ClockEnabled);
                Write(Configuration, mode3);
                Write(Control, 1);

                // SPI1's master timer was registered before SPI4's pulse timer. Their deadlines coincide at 72 us.
                ConfigureMaster(master0, ipc0, slowSCK);
                firstMaster.Register(spi, 0);
                try
                {
                    bus.WriteDoubleWord(master0 + (ulong)Data, 0x37);
                    Run(63_999);
                    Expect(!spi.ReceiveDataTrigger.IsSet, "the slow SPI4 frame has not reached its final sample");
                    Run(1);
                    Expect(spi.ReceiveDataTrigger.IsSet, "the slow frame starts an eight-microsecond RX_DATA pulse");
                    Equal(0x37, spi.ReadDoubleWord(Data), "SPI4 receives the slow master's byte");
                }
                finally
                {
                    bus.WriteDoubleWord(master0 + (ulong)Control, 0);
                    firstMaster.Unregister(spi);
                }

                ConfigureMaster(master1, ipc1, fastSCK);
                secondMaster.Register(spi, 0);
                uint pulseFalls = 0;
                spi.ReceiveDataTrigger.AddStateChangedHook(CountPulseFall);
                try
                {
                    bus.WriteDoubleWord(master1 + (ulong)Data, 0x5b);
                    Run(7_999);
                    Expect(spi.ReceiveDataTrigger.IsSet, "the slow RX_DATA pulse is high immediately before the coincident deadlines");
                    Run(1);
                    Equal(0x5b, spi.ReadDoubleWord(Data), "the fast master's final sample rearms the slave pulse at the old deadline");
                    Expect(spi.ReceiveDataTrigger.IsSet, "the queued slow pulse expiration cannot end the replacement RX_DATA pulse");
                    Equal(0, pulseFalls, "the handoff at the old pulse deadline leaves RX_DATA continuously high");
                    Run(999);
                    Expect(spi.ReceiveDataTrigger.IsSet, "the replacement pulse stays high for its full SCK period");
                    Run(1);
                    Expect(!spi.ReceiveDataTrigger.IsSet, "only the replacement pulse expiration lowers RX_DATA");
                    Equal(1, pulseFalls, "the merged pulses produce exactly one falling edge");
                }
                finally
                {
                    spi.ReceiveDataTrigger.RemoveStateChangedHook(CountPulseFall);
                    bus.WriteDoubleWord(master1 + (ulong)Control, 0);
                    secondMaster.Unregister(spi);
                }

                CheckMasterRearm(gateReplacement: false);
                CheckMasterRearm(gateReplacement: true);

                void CountPulseFall(bool high)
                {
                    if(!high) pulseFalls++;
                }

                void ConfigureMaster(ulong address, ulong clockControl, uint timing)
                {
                    bus.WriteDoubleWord(clockControl, ClockReset);
                    bus.WriteDoubleWord(clockControl, ClockEnabled);
                    bus.WriteDoubleWord(address + 8, timing);
                    bus.WriteDoubleWord(address + (ulong)Configuration, mode3 | divideByTwo);
                    bus.WriteDoubleWord(address + (ulong)Control, 5);
                }

                void CheckMasterRearm(bool gateReplacement)
                {
                    ConfigureMaster(master0, ipc0, fastSCK);
                    ConfigureMaster(master1, ipc1, fastSCK);
                    var restarted = false;
                    uint secondWordCompletions = 0;
                    var replacement = gateReplacement ? "gated replacement" : "replacement";
                    firstMaster.ReceiveDataTrigger.AddStateChangedHook(RestartSecondMaster);
                    secondMaster.ReceiveDataTrigger.AddStateChangedHook(CountSecondWord);
                    try
                    {
                        bus.WriteDoubleWord(master0 + (ulong)Data, 0x86);
                        bus.WriteDoubleWord(master1 + (ulong)Data, 0xc2);
                        Run(7_999);
                        Expect(!restarted, "both master words await their final sample");
                        Run(1);
                        Expect(restarted && gpioe.IsDrivingHigh(9), $"the queued last edge cannot shift the {replacement} master word");
                        Equal(0, secondWordCompletions, "the old second master word cannot publish RX_DATA after the same-tick reset");
                        if(gateReplacement)
                        {
                            Equal(ClockGated, bus.ReadDoubleWord(ipc1), "the replacement SPI1 clock was gated before the old deadline callback");
                            Run(2_000);
                            Expect(gpioe.IsDrivingHigh(9), "the replacement master holds SCK high while IPC is gated");
                            Equal(0, secondWordCompletions, "the gated replacement publishes no early RX_DATA");
                            bus.WriteDoubleWord(ipc1, ClockEnabled);
                        }
                        Run(499);
                        Expect(gpioe.IsDrivingHigh(9), $"the {replacement} master retains its PCS-to-SCK setup delay");
                        Run(1);
                        Expect(!gpioe.IsDrivingHigh(9), $"the {replacement}'s first leading edge follows its own setup delay");
                        Run(7_499);
                        Equal(0, secondMaster.ReadDoubleWord(Status) & receiveReady, "replacement RX waits for all eight samples");
                        Run(1);
                        Equal(receiveReady, secondMaster.ReadDoubleWord(Status) & receiveReady, "only the replacement word reaches the master RX FIFO");
                        Equal(1, secondWordCompletions, "the fresh word publishes the only RX_DATA event");
                    }
                    finally
                    {
                        firstMaster.ReceiveDataTrigger.RemoveStateChangedHook(RestartSecondMaster);
                        secondMaster.ReceiveDataTrigger.RemoveStateChangedHook(CountSecondWord);
                    }

                    void CountSecondWord(bool high)
                    {
                        if(high) secondWordCompletions++;
                    }

                    void RestartSecondMaster(bool level)
                    {
                        if(!level || restarted) return;
                        restarted = true;
                        ConfigureMaster(master1, ipc1, fastSCK);
                        bus.WriteDoubleWord(master1 + (ulong)Data, 0x31);
                        if(gateReplacement) bus.WriteDoubleWord(ipc1, ClockGated);
                    }
                }

                static void Run(ulong ns) => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(ns));
            }

            public void CheckMode0Pads(YuntuGPIO portC, YuntuGPIO portD)
            {
                const ulong muxC = 0x40014000, muxD = 0x40015000, portDInput = 0x40011310;
                const int sck = 2, pcs = 3, sout = 6, sin = 7;
                const uint alt5 = 5u << 8, mode0 = 7, releaseOutput = 1u << 14;
                const uint frameComplete = 8, transferComplete = 16, fifoErrors = 32 | 64;
                const uint fifoEmpty = 2u << 24, fifoOneWord = fifoEmpty | (1u << 8);

                portC.OnGPIO(sck, false);
                portC.OnGPIO(pcs, true);
                portD.OnGPIO(sin, false);
                portD.OnGPIO(sout, false);
                bus.WriteDoubleWord(muxC + 4 * sck, alt5);
                bus.WriteDoubleWord(muxC + 4 * pcs, alt5);
                bus.WriteDoubleWord(muxD + 4 * sin, alt5);
                bus.WriteDoubleWord(muxD + 4 * sout, alt5);
                bus.WriteDoubleWord(ClockControl, ClockEnabled);
                Write(Configuration, mode0);
                Write(Control, 1 | releaseOutput);
                Write(Data, 0xa5);
                Write(Data, 0xd7);

                Exchange(0xa5, 0xe6, fifoOneWord);
                Exchange(0xd7, 0x4b, fifoEmpty);

                uint SOUT() => (bus.ReadDoubleWord(portDInput) >> sout) & 1;

                void Exchange(uint tx, uint rx, uint txFifoAfterFrame)
                {
                    Write(Status, frameComplete | transferComplete | fifoErrors);
                    Equal(0, SOUT(), "SOUT follows the external low bias before selection");
                    portC.OnGPIO(pcs, false);
                    Equal(1, SOUT(), "asserting mode 0 PCS preloads the first bit before any SCK edge");

                    for(var bit = 7; bit >= 0; bit--)
                    {
                        var input = (rx & (1u << bit)) != 0;
                        portD.OnGPIO(sin, input);
                        Equal((tx >> bit) & 1, SOUT(), "SOUT is stable before the leading edge");
                        Equal(fifoEmpty, spi.ReadDoubleWord(ReceiveFifo), "RX is empty before the eighth leading edge");
                        portC.OnGPIO(sck, true);
                        Equal((tx >> bit) & 1, SOUT(), "the leading edge captures data without changing SOUT");
                        Equal(bit == 0 ? fifoOneWord : fifoEmpty, spi.ReadDoubleWord(ReceiveFifo),
                            "the eighth rising edge publishes the RX word");
                        portD.OnGPIO(sin, !input);
                        portC.OnGPIO(sck, false);
                        if(bit != 0)
                        {
                            Equal((tx >> (bit - 1)) & 1, SOUT(), "the trailing edge changes SOUT for the next sample");
                        }
                    }

                    Equal(txFifoAfterFrame, spi.ReadDoubleWord(TransmitFifo), "the last trailing edge does not consume a second TX word");
                    Equal(frameComplete, spi.ReadDoubleWord(Status) & (frameComplete | transferComplete | fifoErrors),
                        "the frame ends without TX underrun while PCS is asserted");
                    Equal(rx, spi.ReadDoubleWord(Data), "mode 0 samples SIN on rising SCK, before SIN changes for falling SCK");
                    Equal(1, SOUT(), "SOUT remains driven high while PCS stays asserted");

                    portC.OnGPIO(pcs, true);
                    Equal(frameComplete | transferComplete, spi.ReadDoubleWord(Status) & (frameComplete | transferComplete | fifoErrors),
                        "PCS deassertion completes the transfer without a speculative TX underrun");
                    Equal(0, SOUT(), "DHZEN releases the driven SOUT high to the external low level");
                    portD.OnGPIO(sout, true);
                    Equal(1, SOUT(), "the released SOUT also follows an external high level");
                    portD.OnGPIO(sout, false);
                }
            }

            public void CheckDualPads(YuntuGPIO portC, YuntuGPIO portD)
            {
                const ulong muxC = 0x40014000, muxD = 0x40015000, portDInput = 0x40011310;
                const int sck = 2, pcs = 3, data0 = 6, data1 = 7; // SOUT and SIN.
                const uint alt5 = 5u << 8, mode3 = 0xc0000007, dual = 1u << 16, releaseOutput = 1u << 14;
                const uint maskTransmit = 1u << 18, maskReceive = 1u << 19;
                const uint receiveReady = 1, frameComplete = 8, transferComplete = 16, fifoErrors = 32 | 64;
                const uint completionFlags = frameComplete | transferComplete | fifoErrors;
                const uint fifoEmpty = 2u << 24, fifoOneWord = fifoEmpty | (1u << 8);
                const uint tx = 0xb1, rx = 0x4e;
                const uint transmitConfiguration = mode3 | dual | maskReceive;
                const uint receiveConfiguration = mode3 | dual | maskTransmit, externalFinalSymbol = (tx ^ 3) & 3;

                portC.OnGPIO(pcs, true);
                portC.OnGPIO(sck, true);
                DriveDataPads(0);
                bus.WriteDoubleWord(muxC + 4 * sck, alt5);
                bus.WriteDoubleWord(muxC + 4 * pcs, alt5);
                bus.WriteDoubleWord(muxD + 4 * data0, alt5);
                bus.WriteDoubleWord(muxD + 4 * data1, alt5);
                bus.WriteDoubleWord(ClockControl, ClockEnabled);
                Write(Control, 1 | releaseOutput);

                TransmitFrame();
                portC.OnGPIO(pcs, true);
                Equal(frameComplete | transferComplete, spi.ReadDoubleWord(Status) & completionFlags, "PCS ends the physical dual transmit transfer");
                DriveDataPads(3);
                Equal(3, ReadDataPads(), "DHZEN releases both data outputs after PCS deasserts");
                DriveDataPads(0);
                Equal(0, ReadDataPads(), "both released data pads follow external levels");

                Write(Status, completionFlags);
                TransmitFrame(queueReceive: true);
                Equal(receiveConfiguration, spi.ReadDoubleWord(Configuration), "MSKTX takes effect at the completed frame boundary");
                Equal(externalFinalSymbol, ReadDataPads(), "MSKTX releases both data pads before the next clock with PCS still asserted");
                Write(Status, frameComplete);
                Write(Interrupts, receiveReady);
                Write(Data, 0xff);
                for(var shift = 6; shift >= 0; shift -= 2)
                {
                    portC.OnGPIO(sck, false);
                    var symbol = (rx >> shift) & 3;
                    DriveDataPads(symbol);
                    Equal(symbol, ReadDataPads(), "MSKTX leaves both data pads available as inputs");
                    Equal(fifoEmpty, spi.ReadDoubleWord(ReceiveFifo), "dual receive waits for the fourth rising edge");
                    Expect(!spi.IRQ.IsSet, "the RX IRQ stays low while the dual frame is incomplete");
                    portC.OnGPIO(sck, true);
                }
                Equal(fifoOneWord, spi.ReadDoubleWord(TransmitFifo), "MSKTX preserves the queued TX word");
                Equal(fifoOneWord, spi.ReadDoubleWord(ReceiveFifo), "four rising edges publish exactly one RX word");
                Equal(frameComplete, spi.ReadDoubleWord(Status) & completionFlags, "dual receive completes while PCS remains asserted");
                Expect(spi.IRQ.IsSet, "publishing the dual RX word signals its IRQ");
                Equal(rx, spi.ReadDoubleWord(Data), "dual receive assembles DATA1:DATA0 symbols most-significant first");
                Expect(!spi.IRQ.IsSet, "draining the dual RX word clears its IRQ");
                portC.OnGPIO(pcs, true);
                Equal(frameComplete | transferComplete, spi.ReadDoubleWord(Status) & completionFlags, "PCS ends the physical dual receive transfer");

                void TransmitFrame(bool queueReceive = false)
                {
                    Write(Configuration, transmitConfiguration);
                    Write(Data, tx);
                    portC.OnGPIO(pcs, false);
                    for(var shift = 6; shift >= 0; shift -= 2)
                    {
                        portC.OnGPIO(sck, false);
                        Equal((tx >> shift) & 3, ReadDataPads(), "dual transmit drives one DATA1:DATA0 symbol on each falling edge");
                        Equal(0, spi.ReadDoubleWord(Status) & completionFlags, "the falling edge does not complete a dual frame");
                        if(queueReceive && shift == 0)
                        {
                            DriveDataPads(externalFinalSymbol);
                            Write(Configuration, receiveConfiguration);
                            Equal(transmitConfiguration, spi.ReadDoubleWord(Configuration), "the queued command waits for the final rising edge");
                            Equal(tx & 3, ReadDataPads(), "the last TX symbol still drives both data pads");
                        }
                        portC.OnGPIO(sck, true);
                    }
                    Equal(fifoEmpty, spi.ReadDoubleWord(TransmitFifo), "dual transmit consumes one TX FIFO word");
                    Equal(fifoEmpty, spi.ReadDoubleWord(ReceiveFifo), "MSKRX keeps the RX FIFO empty");
                    Equal(frameComplete, spi.ReadDoubleWord(Status) & completionFlags, "dual transmit completes after four clocks while PCS remains asserted");
                }

                void DriveDataPads(uint symbol)
                {
                    portD.OnGPIO(data0, (symbol & 1) != 0);
                    portD.OnGPIO(data1, (symbol & 2) != 0);
                }

                uint ReadDataPads() => (bus.ReadDoubleWord(portDInput) >> data0) & 3;
            }

            public void CheckQuadPads(YuntuSPI controller, YuntuGPIO portB, YuntuGPIO portE)
            {
                const ulong spi0Base = 0x4002a000, spi0Clock = 0x4007d0a8;
                const ulong muxB = 0x40013000, muxE = 0x40016000, inputsB = 0x40011110, inputsE = 0x40011410;
                const int pcs = 0, data0 = 1, sck = 2, data1 = 3, data2 = 6;
                const uint alt2 = 2u << 8, alt3 = 3u << 8;
                const uint mode3 = 0xc0000007, quad = 2u << 16, chipSelectAsData = 1u << 15, releaseOutput = 1u << 14;
                const uint maskTransmit = 1u << 18, maskReceive = 1u << 19;
                const uint frameComplete = 8, transferComplete = 16, completionFlags = frameComplete | transferComplete | 32 | 64;
                const uint fifoEmpty = 2u << 24, fifoOneWord = fifoEmpty | (1u << 8);
                const uint tx = 0xe1, rx = 0x52; // DATA3 has no pad in LQFP64.

                portB.OnGPIO(pcs, true);
                portB.OnGPIO(sck, true);
                DriveDataPads(0);
                bus.WriteDoubleWord(muxB + 4 * pcs, alt3);
                bus.WriteDoubleWord(muxB + 4 * sck, alt3);
                bus.WriteDoubleWord(muxB + 4 * data0, alt3);
                bus.WriteDoubleWord(muxB + 4 * data1, alt3);
                bus.WriteDoubleWord(muxE + 4 * data2, alt2);
                bus.WriteDoubleWord(spi0Clock, ClockEnabled);
                WriteSpi0(Configuration, mode3 | quad | maskReceive);
                WriteSpi0(Control, 1 | chipSelectAsData | releaseOutput);
                WriteSpi0(Data, tx);

                portB.OnGPIO(pcs, false);
                for(var shift = 4; shift >= 0; shift -= 4)
                {
                    portB.OnGPIO(sck, false);
                    Equal((tx >> shift) & 7, ReadDataPads(), "each falling SCK edge drives a quad symbol on all three bonded lanes");
                    Equal(0, controller.ReadDoubleWord(Status) & completionFlags, "a falling edge does not complete the quad frame");
                    portB.OnGPIO(sck, true);
                }
                Equal(frameComplete, controller.ReadDoubleWord(Status) & completionFlags, "two quad clocks complete the TX frame");
                Equal(fifoEmpty, controller.ReadDoubleWord(TransmitFifo), "quad transmission consumes one FIFO word");
                Equal(fifoEmpty, controller.ReadDoubleWord(ReceiveFifo), "MSKRX keeps the RX FIFO empty in quad mode");
                DriveDataPads(6);
                Equal(1, ReadDataPads(), "the last quad symbol stays driven while PCS is asserted");
                portB.OnGPIO(pcs, true);
                Equal(6, ReadDataPads(), "negating PCS releases all three bonded data outputs");
                Equal(frameComplete | transferComplete, controller.ReadDoubleWord(Status) & completionFlags, "PCS completes the quad TX transfer");

                WriteSpi0(Status, completionFlags);
                WriteSpi0(Configuration, mode3 | quad | maskTransmit);
                WriteSpi0(Data, 0xff);
                portB.OnGPIO(pcs, false);
                for(var shift = 4; shift >= 0; shift -= 4)
                {
                    portB.OnGPIO(sck, false);
                    var symbol = (rx >> shift) & 7;
                    DriveDataPads(symbol);
                    Equal(symbol, ReadDataPads(), "MSKTX leaves the three bonded lanes as inputs");
                    Equal(fifoEmpty, controller.ReadDoubleWord(ReceiveFifo), "quad RX waits for the second rising edge");
                    portB.OnGPIO(sck, true);
                }
                Equal(fifoOneWord, controller.ReadDoubleWord(ReceiveFifo), "two quad clocks publish one RX FIFO word");
                Equal(rx | 0x88, controller.ReadDoubleWord(Data), "quad RX samples unbonded DATA3 high on each clock");
                Equal(fifoOneWord, controller.ReadDoubleWord(TransmitFifo), "MSKTX preserves the queued TX word in quad mode");
                portB.OnGPIO(pcs, true);
                Equal(frameComplete | transferComplete, controller.ReadDoubleWord(Status) & completionFlags, "PCS completes the quad RX transfer");

                void WriteSpi0(long offset, uint value) => bus.WriteDoubleWord(spi0Base + (ulong)offset, value);

                void DriveDataPads(uint value)
                {
                    portB.OnGPIO(data0, (value & 1) != 0);
                    portB.OnGPIO(data1, (value & 2) != 0);
                    portE.OnGPIO(data2, (value & 4) != 0);
                }

                uint ReadDataPads()
                {
                    var levelsB = bus.ReadDoubleWord(inputsB);
                    return ((levelsB >> data0) & 1) | (((levelsB >> data1) & 1) << 1)
                        | (((bus.ReadDoubleWord(inputsE) >> data2) & 1) << 2);
                }
            }

            public void CheckDMABandwidth(YuntuSPI master)
            {
                const ulong systemClock = 0x4007c000, masterIPC = 0x4007d0a8, masterBase = 0x4002a000;
                const ulong masterConfiguration = masterBase + (ulong)Configuration, masterData = masterBase + (ulong)Data;
                const ulong portB = 0x40013000, portC = 0x40014000, portD = 0x40015000, portE = 0x40016000;
                const ulong dmaBase = 0x40008000, complete = dmaBase + 4, errors = dmaBase + 0x0c;
                const ulong requestEnable = dmaBase + 0x18, done = dmaBase + 0x24;
                const ulong txCts = dmaBase + 0x400, rxCts = txCts + 0x20;
                const uint source = 0x20001900, destination = 0x20001a00, dataPort = (uint)(SpiBase + Data);
                const uint mode3 = 0xc0000007, pcs2 = 2u << 24, holdPcs = 1u << 21, masterCommand = mode3 | pcs2;
                const uint txChannelBit = 1, rxChannelBit = 2, channels = txChannelBit | rxChannelBit;
                const uint fourCycles = 2u << 4, disableRequest = 1u << 3, interruptOnDone = 1u << 15;
                const uint fifoEmpty = 2u << 24, fifoOneWord = fifoEmpty | (1u << 8);
                const uint completion = 8 | 16, fifoErrors = 32 | 64;
                const byte untouched = 0xcd;
                var emulation = EmulationManager.Instance.CurrentEmulation;

                bus.WriteDoubleWord(systemClock, 3); // 12 MHz SIRC.
                bus.WriteDoubleWord(systemClock + 4, 0x000b0300); // 1 MHz DMA core bus.
                SelectPad(portB, 1, 3); // SPI0 SOUT.
                SelectPad(portB, 2, 3); // SPI0 SCK.
                SelectPad(portB, 3, 3); // SPI0 SIN.
                SelectPad(portE, 6, 2); // SPI0 PCS2.
                SelectPad(portC, 2, 5); // SPI4 SCK.
                SelectPad(portC, 3, 5); // SPI4 PCS0.
                SelectPad(portD, 6, 5); // SPI4 SOUT.
                SelectPad(portD, 7, 5); // SPI4 SIN.
                bus.WriteDoubleWord(masterIPC, ClockEnabled);
                bus.WriteDoubleWord(masterBase + 8, 0x1717172e); // 250 kHz SCK with 2 µs PCS setup and hold.
                bus.WriteDoubleWord(masterBase + (ulong)Control, 5);
                bus.WriteDoubleWord(ClockControl, ClockEnabled);
                Write(Configuration, mode3);
                Write(Interrupts, 16);
                Write(Control, 0x30000001);
                bus.WriteDoubleWord(DmaMux, 0x4243); // Channel 0 TX/67, channel 1 RX/66.
                bus.WriteByte(source, 0x64);
                bus.WriteByte(destination, untouched);
                SetDescriptor(txCts, source, 1, dataPort, 0);
                SetDescriptor(rxCts, dataPort, 0, destination, 1);

                master.Register(spi, 2);
                try
                {
                    Write(Data, 0x9e);
                    bus.WriteDoubleWord(masterConfiguration, masterCommand | holdPcs);
                    bus.WriteDoubleWord(masterData, 0xa1);
                    RunFor(32_000);
                    Equal(0x9e, bus.ReadDoubleWord(masterData), "the priming frame exchanges data over the selected pads");
                    Equal(channels, DmaRequests & channels, "both raw requests overlap with DMA disabled");
                    bus.WriteDoubleWord(requestEnable, channels);
                    Equal(source + 1, bus.ReadDoubleWord(txCts), "TX channel 0 reads SRAM at the initial grant");
                    Equal(fifoOneWord, spi.ReadDoubleWord(ReceiveFifo), "RX channel 1 waits while the TX grant is active");

                    RunFor(3_999);
                    Equal(fifoEmpty, spi.ReadDoubleWord(TransmitFifo), "the TX FIFO write waits four full cycles");
                    RunFor(1);
                    Equal(fifoOneWord, spi.ReadDoubleWord(TransmitFifo), "TX writes the SPI FIFO on cycle four");
                    Equal(rxChannelBit, DmaRequests & channels, "RX remains requested after TX fills its FIFO");
                    RunFor(3_999);
                    Equal(0, bus.ReadDoubleWord(done) & channels, "TX does not retire during its final wait");
                    RunFor(1);
                    Equal(txChannelBit, bus.ReadDoubleWord(done) & channels, "TX retires on cycle eight");
                    Equal(txChannelBit, bus.ReadDoubleWord(complete) & channels, "only TX has completed on cycle eight");
                    Expect(dma.Connections[0].IsSet && !dma.Connections[1].IsSet, "TX asserts its own completion IRQ");
                    Equal(fifoEmpty, spi.ReadDoubleWord(ReceiveFifo), "the newly granted RX channel now reads the SPI FIFO");
                    Equal(untouched, bus.ReadByte(destination), "RX has not yet written the read byte to RAM");

                    RunFor(3_999);
                    Equal(untouched, bus.ReadByte(destination), "the RX store waits four full cycles");
                    RunFor(1);
                    Equal(0xa1, bus.ReadByte(destination), "RX writes RAM on cycle twelve");
                    RunFor(3_999);
                    Equal(txChannelBit, bus.ReadDoubleWord(done) & channels, "RX does not retire during its final wait");
                    RunFor(1);
                    Equal(channels, bus.ReadDoubleWord(done) & channels, "RX retires on cycle sixteen");
                    Equal(channels, bus.ReadDoubleWord(complete) & channels, "both channels retain their completion flags");
                    Expect(dma.Connections[1].IsSet, "RX asserts its own completion IRQ after retirement");
                    Equal(0, bus.ReadDoubleWord(requestEnable) & channels, "DREQ disarms both finished channels");

                    // Start the next wire byte only after the slave has data and both DMA waits have elapsed.
                    bus.WriteDoubleWord(masterData, 0xb2);
                    bus.WriteDoubleWord(masterConfiguration, masterCommand);
                    RunFor(36_000);
                    Equal(0x64, bus.ReadDoubleWord(masterData), "the next mode 3 frame returns the DMA-loaded byte");
                    Equal(0xb2, spi.ReadDoubleWord(Data), "the next incoming byte remains in the FIFO after DREQ");
                    Equal(0xa1, bus.ReadByte(destination), "the disarmed channel preserves the completed RX buffer");
                    Equal(completion, spi.ReadDoubleWord(Status) & (completion | fifoErrors), "paced SPI completes without FIFO errors");
                    Expect(spi.IRQ.IsSet, "PCS release raises the SPI transfer IRQ");
                    Equal(0, bus.ReadDoubleWord(errors) & channels, "neither DMA channel reports an error");
                    bus.WriteDoubleWord(complete, channels);
                    Expect(!dma.Connections[0].IsSet && !dma.Connections[1].IsSet, "acknowledging DMA completion lowers both IRQs");
                    Write(Status, 16);
                    Expect(!spi.IRQ.IsSet, "acknowledging SPI transfer completion lowers the SPI IRQ");
                }
                finally
                {
                    master.Unregister(spi);
                }

                void RunFor(ulong ns) => emulation.RunFor(TimeInterval.FromNanoseconds(ns));
                void SelectPad(ulong port, ulong pin, uint alt) => bus.WriteDoubleWord(port + 4 * pin, alt << 8);

                void SetDescriptor(ulong cts, uint readAddress, ushort readStep, uint writeAddress, ushort writeStep)
                {
                    bus.WriteDoubleWord(cts, readAddress);
                    bus.WriteDoubleWord(cts + 4, readStep); // Byte-wide source and destination.
                    bus.WriteDoubleWord(cts + 8, 1);
                    bus.WriteDoubleWord(cts + 0x10, writeAddress);
                    bus.WriteDoubleWord(cts + 0x14, (1u << 16) | writeStep);
                    bus.WriteDoubleWord(cts + 0x1c, (1u << 16) | interruptOnDone | disableRequest | fourCycles);
                }
            }

            public void CheckLinkPins(YuntuSPILink link)
            {
                const ulong portC = 0x40014000, portD = 0x40015000;
                const uint dmaEnabled = 0x30000001, mode3EightBits = 0xc0000007, alt5 = 5u << 8;
                bus.WriteDoubleWord(portC + 2 * 4, alt5); // SCK.
                bus.WriteDoubleWord(portC + 3 * 4, alt5); // PCS0.
                bus.WriteDoubleWord(portD + 7 * 4, alt5); // SIN.
                bus.WriteDoubleWord(portD + 6 * 4, alt5); // SOUT.
                bus.WriteDoubleWord(DmaMux, 0x4342);
                bus.WriteDoubleWord(ClockControl, ClockEnabled);
                Write(Configuration, mode3EightBits);

                // Exercise the same decoded payload handler the socket uses, without host scheduling.
                var exchange = typeof(YuntuSPILink).GetMethod("Exchange", BindingFlags.Instance | BindingFlags.NonPublic)
                    .CreateDelegate<Action<byte[]>>(link);

                for(uint pinConfig = 0; pinConfig < 4; pinConfig++)
                {
                    Write(Control, dmaEnabled | (pinConfig << 8));
                    Write(Data, 0xb0 + pinConfig);
                    Equal(0, DmaRequests, "the queued TX word and empty RX FIFO leave both DMA requests low");
                    var incoming = (byte)(0x31 + pinConfig);
                    var frame = new byte[] { 1, 0, incoming };
                    exchange(frame);
                    Equal(1, frame[0] | ((uint)frame[1] << 8), "host reply contains one data byte");
                    Equal((pinConfig & 1) == 0 ? 0xb0 + pinConfig : 0xff, frame[2], $"PINCFG={pinConfig} routes the reply to the SoC");
                    Equal(3, DmaRequests, "each clocked frame creates one RX word and empties TX");
                    Equal((pinConfig & 2) == 0 ? incoming : 0xffu, spi.ReadDoubleWord(Data), $"PINCFG={pinConfig} selects the MCU input");
                    Equal(2, DmaRequests, "draining RX clears only the RX request");
                    spi.FinishTransmission();
                }

                bus.WriteDoubleWord(portD + 5 * 4, alt5); // PCS1 is muxed, but the host is wired to PC3/PCS0.
                Write(Control, dmaEnabled);
                Write(Configuration, mode3EightBits | (1u << 24));
                Write(Data, 0x6b);
                Write(Status, uint.MaxValue);
                var idleStatus = spi.ReadDoubleWord(Status);
                var wrongSelect = new byte[] { 1, 0, 0x42 };
                exchange(wrongSelect);
                Equal(0xff, wrongSelect[2], "The host cannot select SPI4 via PCS1");
                Equal(idleStatus, spi.ReadDoubleWord(Status), "Wrong PCS does not start a frame or set completion flags");
                Equal(0x2000100, spi.ReadDoubleWord(TransmitFifo), "Wrong PCS preserves queued TX data");
                Equal(0x2000000, spi.ReadDoubleWord(ReceiveFifo), "Wrong PCS leaves RX empty");
                Equal(0, DmaRequests, "Wrong PCS leaves DMA requests unchanged");

                Write(TransmitFifo, 1u << 15);
                Write(Configuration, mode3EightBits);
                Write(Data, 0x6b);
                var selected = new byte[] { 1, 0, 0x42 };
                exchange(selected);
                Equal(0x6b, selected[2], "The board link resumes when PCS0 is selected");
                Equal(0x42, spi.ReadDoubleWord(Data), "PCS0 clocks the host byte into RX");
                spi.FinishTransmission();

                Write(Status, uint.MaxValue);
                Write(Data, 0x97);
                var highLevel = new byte[] { 1, 0x80, 0xa4 };
                exchange(highLevel);
                Equal(0xff, highLevel[2], "A high PCS cannot select an active-low slave");
                Equal(idleStatus, spi.ReadDoubleWord(Status), "A polarity mismatch leaves the SPI idle");
                Equal(0, DmaRequests, "A polarity mismatch preserves both DMA requests");

                const uint pcs0ActiveHigh = 1u << 10, transferComplete = 1u << 4;
                Write(Control, dmaEnabled & ~1u);
                Write(Control, dmaEnabled | pcs0ActiveHigh);
                Write(Interrupts, transferComplete);
                var lowLevel = new byte[] { 1, 0, 0x57 };
                exchange(lowLevel);
                Equal(0xff, lowLevel[2], "A low PCS cannot select an active-high slave");
                Equal(0, DmaRequests, "The reversed mismatch also preserves the FIFOs");

                var matchedHighLevel = new byte[] { 1, 0x80, 0xa4 };
                exchange(matchedHighLevel);
                Equal(1, matchedHighLevel[0] | ((uint)matchedHighLevel[1] << 8), "Replies carry just the data length");
                Equal(0x97, matchedHighLevel[2], "An asserted active-high PCS clocks out the queued word");
                Equal(0xa4, spi.ReadDoubleWord(Data), "An asserted active-high PCS clocks in the host word");
                Expect(!spi.IRQ.IsSet, "Transfer completion waits for the end of selection");
                Write(Control, dmaEnabled);
                Equal(dmaEnabled | pcs0ActiveHigh, spi.ReadDoubleWord(Control), "Enabled SPI4 retains its polarity during selection");
                spi.FinishTransmission();
                Expect(spi.IRQ.IsSet, "Ending the active-high selection raises the completion IRQ");

                var exchangeTimed = typeof(YuntuSPILink).GetMethod("ExchangeTimed", BindingFlags.Instance | BindingFlags.NonPublic)
                    .CreateDelegate<Action<byte[], TimeInterval, Action<byte[]>>>(link);
                var endSelection = typeof(YuntuSPILink).GetMethod("EndHostSelection", BindingFlags.Instance | BindingFlags.NonPublic)
                    .CreateDelegate<Action>(link);
                var emulation = EmulationManager.Instance.CurrentEmulation;
                var pacedFrame = new byte[] { 2, 0x80, 0xc1, 0xc2 };
                var replies = 0u;
                Write(Status, uint.MaxValue);
                Write(Data, 0x98);
                Write(Data, 0x99);
                exchangeTimed(pacedFrame, TimeInterval.FromMicroseconds(10u), _ => replies++);
                emulation.RunFor(TimeInterval.FromNanoseconds(9999));
                Expect(!spi.ReceiveDataTrigger.IsSet, "RX_DATA stays low until the first timed octet");
                emulation.RunFor(TimeInterval.FromNanoseconds(1));
                Expect(spi.ReceiveDataTrigger.IsSet, "The timed octet raises RX_DATA");
                emulation.RunFor(TimeInterval.FromNanoseconds(1249));
                Expect(spi.ReceiveDataTrigger.IsSet, "RX_DATA stays high for one eighth of the octet interval");
                emulation.RunFor(TimeInterval.FromNanoseconds(1));
                Expect(!spi.ReceiveDataTrigger.IsSet, "RX_DATA falls at the end of one host SCK period");
                Equal(0, replies, "The timed burst waits for the second octet");
                Equal(0xc1, spi.ReadDoubleWord(Data), "The first octet arrived at its scheduled time");
                endSelection();
                Equal(1, replies, "Early deselection completes the host reply");
                Equal(0x98, pacedFrame[2], "The host retains the first received octet");
                Equal(0xff, pacedFrame[3], "Early deselection leaves the remaining reply idle");
                Expect(spi.IRQ.IsSet, "The early deselection signals transfer completion");
                emulation.RunFor(TimeInterval.FromMicroseconds(20u));
                Equal(1, replies, "The interrupted burst sends just one reply");
                Equal(0x2000000, spi.ReadDoubleWord(TransmitFifo), "The second TX word was already latched before deselection");
                Equal(0x2000000, spi.ReadDoubleWord(ReceiveFifo), "The canceled second octet never reaches RX");
            }

            public void CheckTimedDataRemux(YuntuSPILink link, bool useControl)
            {
                const ulong portD = 0x40015000, sin = portD + 7 * 4, sout = portD + 6 * 4;
                const uint alt5 = 5u << 8, mode3EightBits = 0xc0000007, rxReady = 1;
                const uint outputOnSIN = 1u << 8, inputOnSOUT = 1u << 9;
                spi.Reset();
                MuxHostLinkPins();
                bus.WriteDoubleWord(ClockControl, ClockEnabled);
                Write(Configuration, mode3EightBits);
                Write(Control, 1);
                Write(Data, 0x00);
                Write(Data, 0x93);

                var exchange = typeof(YuntuSPILink).GetMethod("ExchangeTimed", BindingFlags.Instance | BindingFlags.NonPublic)
                    .CreateDelegate<Action<byte[], TimeInterval, Action<byte[]>>>(link);
                var endSelection = typeof(YuntuSPILink).GetMethod("EndHostSelection", BindingFlags.Instance | BindingFlags.NonPublic)
                    .CreateDelegate<Action>(link);
                var frame = new byte[] { 2, 0, 0x00, 0xc5 };
                var replies = 0u;
                exchange(frame, TimeInterval.FromNanoseconds(16_000), _ => replies++);

                // Rising edges sample mode 3 every two microseconds. Disconnect the two data lines at different edges.
                Run(4_500);
                if(useControl) Write(Control, 1 | inputOnSOUT);
                else bus.WriteDoubleWord(sin, 0);
                Run(2_000);
                if(useControl) Write(Control, 1 | inputOnSOUT | outputOnSIN);
                else bus.WriteDoubleWord(sout, 0);
                Run(4_000);
                if(useControl) Write(Control, 1 | outputOnSIN);
                else bus.WriteDoubleWord(sin, alt5);
                Run(2_000);
                if(useControl) Write(Control, 1);
                else bus.WriteDoubleWord(sout, alt5);
                Run(3_499);
                Equal(0, spi.ReadDoubleWord(Status) & rxReady, "RX waits for the eighth sample through the data remux");
                Run(1);
                Equal(0x38, spi.ReadDoubleWord(Data), "only SIN samples three through five use the disconnected idle level");
                Equal(0, replies, "the host still waits for the second octet");
                Run(15_999);
                Equal(0, replies, "the data remux preserves the burst deadline");
                Run(1);
                Equal(1, replies, "the host receives the timed burst once");
                Equal(0x1c, frame[2], "only SOUT samples four through six use the disconnected idle level");
                Equal(0x93, frame[3], "the following octet returns to an ordinary full-duplex transfer");
                Equal(0xc5, spi.ReadDoubleWord(Data), "the following octet arrives intact");
                endSelection();

                static void Run(ulong ns)
                    => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(ns));
            }

            public void CheckTimedWords(YuntuSPILink link)
            {
                const ulong portC = 0x40014000, portD = 0x40015000;
                const uint mode3 = 0xc0000000, alt5 = 5u << 8, fifoEmpty = 0x02000000;
                const ulong octetTime = 16_003, firstEdge = 1_001;
                const uint txDmaEnabled = 0x20000001;
                bus.WriteDoubleWord(portC + 2 * 4, alt5);
                bus.WriteDoubleWord(portC + 3 * 4, alt5);
                bus.WriteDoubleWord(portD + 7 * 4, alt5);
                bus.WriteDoubleWord(portD + 6 * 4, alt5);
                bus.WriteDoubleWord(DmaMux, 0x43);
                bus.WriteDoubleWord(ClockControl, ClockEnabled);
                Write(Configuration, mode3 | 7);
                Write(Control, txDmaEnabled);

                var exchange = typeof(YuntuSPILink).GetMethod("ExchangeTimed", BindingFlags.Instance | BindingFlags.NonPublic)
                    .CreateDelegate<Action<byte[], TimeInterval, Action<byte[]>>>(link);
                var replies = 0u;
                Write(Data, 0x48);
                var first = new byte[] { 1, 0, 0xd1 };
                exchange(first, TimeInterval.FromNanoseconds(octetTime), _ => replies++);
                Run(firstEdge - 1);
                const uint busy = 1u << 18;
                Equal(busy, Read(Status) & busy, "manual PCS makes SPI4 busy before the first SCK edge");
                Equal(fifoEmpty | 0x100, Read(TransmitFifo), "TX stays queued before the first SCK edge");
                Equal(0, DmaRequests, "TX DMA is clear before the shifter loads");
                Run(1);
                Equal(fifoEmpty, Read(TransmitFifo), "the shifter loads TX at the first SCK edge");
                Equal(1, DmaRequests, "the TX DMA request starts at the shifter load");
                Run(octetTime - firstEdge - 1);
                Equal(fifoEmpty, Read(ReceiveFifo), "RX remains empty before the last edge");
                Equal(0, replies, "the socket reply waits for the negotiated octet interval");
                Run(1);
                Equal(1, replies, "the octet finishes at its negotiated time despite the fractional SCK period");
                Equal(0x48, first[2], "the master receives the latched TX byte");
                Equal(0xd1, Read(Data), "the received octet enters RX at the last clock");
                spi.FinishTransmission();

                var late = new byte[] { 1, 0, 0x72 };
                exchange(late, TimeInterval.FromNanoseconds(16_000), _ => replies++);
                Run(8_000);
                Write(Data, 0x93);
                Run(8_000);
                Equal(2, replies, "the second burst completes");
                Equal(0xff, late[2], "data enqueued midway cannot replace the active TX word");
                Equal(fifoEmpty | 0x100, Read(TransmitFifo), "late TX data remains queued for the next word");
                Equal(0x72, Read(Data), "TX underflow leaves reception intact");
                spi.FinishTransmission();

                Write(TransmitFifo, 1u << 15);
                Write(Configuration, mode3 | 11);
                Write(Data, 0x234);
                Write(Data, 0x567);
                var split = new byte[] { 2, 0, 0xab, 0xcd };
                exchange(split, TimeInterval.FromNanoseconds(16_000), _ => replies++);
                Run(23_999);
                Equal(fifoEmpty, Read(ReceiveFifo), "a twelve-bit frame waits for its final bit in the second octet");
                Run(1);
                Equal(0xabc, Read(Data), "RX publishes at the twelve-bit frame boundary");
                Equal(2, replies, "the wire reply still waits for all sixteen clocks");
                Run(8_000);
                Equal(3, replies, "the two-octet burst completes");
                Equal(0x23, split[2], "the first eight bits come from the first TX frame");
                Equal(0x45, split[3], "the second octet spans the two TX frames");
                spi.FinishTransmission();

                uint Read(long offset) => spi.ReadDoubleWord(offset);

                static void Run(ulong nanoseconds)
                    => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(nanoseconds));
            }

            public void CheckTimedPartialOctets(YuntuSPILink link)
            {
                const uint mode3NineBits = 0xc0000008, fifoEmpty = 0x02000000;
                const uint dmaEnabled = 0x30000001, rxDma = 1, txDma = 2;
                const ulong octetTime = 16_003, firstWordEnd = 18_004, secondWordStart = 19_004, secondWordEnd = 36_007;
                const ulong firstTriggerEnd = 20_004, secondTriggerEnd = 38_008;
                MuxHostLinkPins();
                bus.WriteDoubleWord(DmaMux, 0x4342);
                bus.WriteDoubleWord(ClockControl, ClockEnabled);
                Write(Configuration, mode3NineBits);
                Write(Control, dmaEnabled);

                var interval = TimeInterval.FromNanoseconds(octetTime);
                var exchange = typeof(YuntuSPILink).GetMethod("ExchangeTimed", BindingFlags.Instance | BindingFlags.NonPublic)
                    .CreateDelegate<Action<byte[], TimeInterval, Action<byte[]>>>(link);
                byte[] response = null;
                Write(Data, 0x134);
                Write(Data, 0x07b);
                exchange(new byte[] { 2, 0, 0xa5, 1 }, interval, reply => response = reply);
                Run(2 * octetTime - 1);
                Expect(response == null, "a legacy two-octet reply waits for sixteen clocks");
                Run(1);
                Expect(response != null, "the legacy response arrives on clock sixteen");
                Equal(fifoEmpty, Read(TransmitFifo), "legacy padding reaches the second word and consumes its TX entry");
                Equal(0x14a, Read(Data), "the legacy stream clocks the high bit of the second octet first");
                spi.FinishTransmission();

                var exchangeBitsMethod = typeof(YuntuSPILink).GetMethod("ExchangeTimedBits", BindingFlags.Instance | BindingFlags.NonPublic);
                Expect(exchangeBitsMethod != null, "the timed link accepts exact partial octet widths");
                var exchangeBits = exchangeBitsMethod.CreateDelegate<Action<byte[], TimeInterval, byte[], Action<byte[]>>>(link);
                response = null;
                Write(Data, 0x134);
                Write(Data, 0x07b);
                exchangeBits(new byte[] { 4, 0, 0xa5, 1, 0x4b, 0 }, interval, new byte[] { 8, 1, 8, 1 },
                    reply => response = reply);

                Run(firstWordEnd - 1);
                Equal(fifoEmpty, Read(ReceiveFifo), "RX stays empty before clock nine");
                Run(1);
                Equal(fifoEmpty | 0x100, Read(ReceiveFifo), "the first word arrives on clock nine");
                Equal(rxDma, DmaRequests, "the first RX word raises only the RX DMA request");
                Expect(spi.ReceiveDataTrigger.IsSet, "the first word starts an RX_DATA pulse");
                Run(secondWordStart - firstWordEnd - 1);
                Equal(fifoEmpty | 0x100, Read(TransmitFifo), "the second TX word stays queued before its first edge");
                Run(1);
                Equal(fifoEmpty, Read(TransmitFifo), "the second TX word loads on the first edge of clock ten");
                Equal(rxDma | txDma, DmaRequests, "the two FIFO DMA requests are visible together");
                Run(firstTriggerEnd - secondWordStart - 1);
                Expect(spi.ReceiveDataTrigger.IsSet, "the first RX_DATA pulse is high before the next sampling edge");
                Run(1);
                Expect(!spi.ReceiveDataTrigger.IsSet, "the first RX_DATA pulse falls at the next sampling edge");
                Run(secondWordEnd - firstTriggerEnd - 1);
                Equal(fifoEmpty | 0x100, Read(ReceiveFifo), "only the first RX word is present before clock eighteen");
                Expect(response == null, "the exact reply waits for the last bit");
                Run(1);
                Expect(response != null, "the specified widths finish the burst on clock eighteen");
                Equal(6, (uint)response.Length, "the reply contains its length header and four wire octets");
                Equal(4, response[0] | ((uint)response[1] << 8), "the reply header contains only its length");
                Equal(0x9a, response[2], "the first reply octet carries the first eight TX bits");
                Equal(0, response[3], "the first partial reply packs its zero bit into bit zero");
                Equal(0x3d, response[4], "the third octet starts the second TX word without padding clocks");
                Equal(1, response[5], "the second partial reply packs its set bit into bit zero");
                Equal(fifoEmpty | 0x200, Read(ReceiveFifo), "each nine-bit input publishes one RX entry");
                Equal(0x14b, Read(Data), "the first RX word ends with the set bit from the partial octet");
                Equal(0x096, Read(Data), "the second RX word ends with the clear bit from the partial octet");
                Equal(txDma, DmaRequests, "draining the RX words leaves only TX DMA asserted");
                Run(secondTriggerEnd - secondWordEnd - 1);
                Expect(spi.ReceiveDataTrigger.IsSet, "the second RX_DATA pulse is high before the next equivalent sampling edge");
                Run(1);
                Expect(!spi.ReceiveDataTrigger.IsSet, "the second RX_DATA pulse preserves the fractional phase through burst end");
                spi.FinishTransmission();

                uint Read(long offset) => spi.ReadDoubleWord(offset);

                static void Run(ulong nanoseconds)
                    => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(nanoseconds));
            }

            public void CheckTimedPartialRelease(YuntuSPILink link)
            {
                const uint mode3TwelveBits = 0xc000000b, fifoEmpty = 0x02000000;
                const uint frameComplete = 1u << 3, transferComplete = 1u << 4, busy = 1u << 18;
                MuxHostLinkPins();
                bus.WriteDoubleWord(ClockControl, ClockEnabled);
                Write(Configuration, mode3TwelveBits);
                Write(Interrupts, transferComplete);
                Write(Control, 1);
                Write(Data, 0x234);
                Write(Data, 0x567);

                var exchangeBits = typeof(YuntuSPILink).GetMethod("ExchangeTimedBits", BindingFlags.Instance | BindingFlags.NonPublic)
                    .CreateDelegate<Action<byte[], TimeInterval, byte[], Action<byte[]>>>(link);
                var endSelection = typeof(YuntuSPILink).GetMethod("EndHostSelection", BindingFlags.Instance | BindingFlags.NonPublic)
                    .CreateDelegate<Action>(link);
                var emulation = EmulationManager.Instance.CurrentEmulation;
                byte[] response = null;
                var replies = 0u;
                exchangeBits(new byte[] { 3, 0, 0xab, 0x19, 0 }, TimeInterval.FromMicroseconds(16u), new byte[] { 8, 5, 3 },
                    reply =>
                    {
                        response = reply;
                        replies++;
                    });

                emulation.RunFor(TimeInterval.FromMicroseconds(24u));
                Equal(fifoEmpty | 0x100, spi.ReadDoubleWord(ReceiveFifo), "clock twelve publishes one RX word");
                Equal(frameComplete | busy, spi.ReadDoubleWord(Status) & (frameComplete | transferComplete | busy),
                    "clock twelve completes the frame while PCS holds the selection");
                Equal(0, replies, "the reply still awaits the thirteenth clock");
                Expect(!spi.IRQ.IsSet, "the transfer IRQ stays clear while PCS is asserted");

                endSelection();
                Equal(1, replies, "PCS release immediately completes the reply");
                Equal(0x23, response[2], "the reply retains the completed first octet");
                Equal(0x09, response[3], "the partial octet retains four transmitted bits and one idle bit");
                Equal(0x07, response[4], "the unclocked final octet encodes only its three idle wire bits");
                Equal(frameComplete | transferComplete, spi.ReadDoubleWord(Status) & (frameComplete | transferComplete | busy),
                    "PCS release completes the transfer and clears BUSY");
                Expect(spi.IRQ.IsSet, "PCS release asserts the transfer IRQ");
                Write(Status, transferComplete);
                Expect(!spi.IRQ.IsSet, "acknowledging transfer completion clears the IRQ");

                emulation.RunFor(TimeInterval.FromMicroseconds(2u));
                Equal(1, replies, "the canceled clock never emits another reply");
                Equal(fifoEmpty | 0x100, spi.ReadDoubleWord(TransmitFifo), "the canceled clock leaves the second TX word queued");
                Equal(fifoEmpty | 0x100, spi.ReadDoubleWord(ReceiveFifo), "the canceled clock leaves the completed RX word queued");
                Equal(0xabc, spi.ReadDoubleWord(Data), "the completed RX word survives PCS release");
            }

            public void CheckMidOctetReleaseDMA(YuntuSPILink link, Interruption interruption = Interruption.Release)
            {
                const ulong systemClock = 0x4007c000, dmaBase = 0x40008000, descriptor = dmaBase + 0x420;
                const ulong complete = dmaBase + 4, errors = dmaBase + 0x0c, requestEnable = dmaBase + 0x18;
                const uint destination = 0x20001a00, rxChannel = 2, requests = 2u << 16;
                const uint flags = (1u << 15) | (2u << 4) | (1u << 3); // IRQ, BWC=2, DREQ.
                const uint busy = 1u << 18, frameComplete = 1u << 3, transferComplete = 1u << 4;
                const uint slaveReceiveDMA = 0x10000001;
                const byte canary = 0xa5, firstByte = 0x37, nextByte = 0x48;
                const byte queued = 0x57, afterReset = 0x2d;
                var interval = TimeInterval.FromNanoseconds(2_000); // 4 MHz SCK, with full octets in the host burst.
                var exchange = typeof(YuntuSPILink).GetMethod("ExchangeTimed", BindingFlags.Instance | BindingFlags.NonPublic)
                    .CreateDelegate<Action<byte[], TimeInterval, Action<byte[]>>>(link);
                var endSelection = typeof(YuntuSPILink).GetMethod("EndHostSelection", BindingFlags.Instance | BindingFlags.NonPublic)
                    .CreateDelegate<Action>(link);
                var emulation = EmulationManager.Instance.CurrentEmulation;

                bus.WriteDoubleWord(systemClock, 3); // 12 MHz SIRC and DMA core clock.
                bus.WriteDoubleWord(systemClock + 4, 0x00000300);
                MuxHostLinkPins();
                bus.WriteDoubleWord(ClockControl, ClockEnabled);
                Write(Configuration, 0xc0000007);
                Write(Control, slaveReceiveDMA);
                Write(Data, 0x96);
                Write(Data, 0xa0);
                Write(Data, queued);

                bus.WriteByte(destination, canary);
                bus.WriteByte(destination + 1, canary);
                bus.WriteByte(destination + 2, canary);
                bus.WriteDoubleWord(descriptor, (uint)(SpiBase + Data));
                bus.WriteDoubleWord(descriptor + 4, 0);
                bus.WriteDoubleWord(descriptor + 8, 1);
                bus.WriteDoubleWord(descriptor + 0x10, destination);
                bus.WriteDoubleWord(descriptor + 0x14, requests | 1);
                bus.WriteDoubleWord(descriptor + 0x1c, requests | flags);
                bus.WriteByte(DmaMux + 1, 0x42);
                bus.WriteDoubleWord(requestEnable, rxChannel);

                var interrupted = new byte[] { 2, 0, firstByte, 0xbc };
                var interruptedReplies = 0u;
                exchange(interrupted, interval, _ => interruptedReplies++);
                emulation.RunFor(TimeInterval.FromNanoseconds(3_060)); // Four samples in the second octet; fifth has yet to arrive.
                Equal(0, interruptedReplies, "PCS is still asserted in the second octet");
                Equal(firstByte, bus.ReadByte(destination), "DMA stores the first complete octet");
                Equal(canary, bus.ReadByte(destination + 1), "DMA has no second octet before the interruption");
                if(interruption != Interruption.Release)
                {
                    if(interruption == Interruption.Disable) Write(Control, 0);
                    else if(interruption == Interruption.Reset) bus.WriteDoubleWord(ClockControl, ClockReset);
                    else bus.WriteDoubleWord(0x4001400c, 1u << 8); // PC3 switches from PCS0 to GPIO.
                    emulation.RunFor(TimeInterval.FromNanoseconds(939));
                    Equal(0, interruptedReplies, "disconnecting the slave does not advance the master's wire deadline");
                    emulation.RunFor(TimeInterval.FromNanoseconds(1));
                    Equal(1, interruptedReplies, "the master completes its remaining clocks with the slave disconnected");
                }
                endSelection();
                Equal(1, interruptedReplies, "the interrupted burst replies exactly once");
                Equal(0x96, interrupted[2], "the first transmitted octet is intact");
                Equal(0xaf, interrupted[3], "the reply retains the four sampled MISO bits and fills the rest with idle ones");
                Equal(canary, bus.ReadByte(destination + 1), "the aborted RX prefix does not reach DMA");
                Equal(interruption is Interruption.Disable or Interruption.Reset ? 0u : transferComplete, spi.ReadDoubleWord(Status) & (busy | transferComplete),
                    "only an enabled PCS release signals transfer completion");
                Equal(0, bus.ReadDoubleWord(complete) & rxChannel, "DMA still waits for a full replacement octet");
                if(interruption == Interruption.Reset)
                {
                    bus.WriteDoubleWord(ClockControl, ClockEnabled);
                    Equal(2u << 24, spi.ReadDoubleWord(TransmitFifo), "SWREN discards the queued TX word");
                    Write(Configuration, 0xc0000007);
                    Write(Control, slaveReceiveDMA);
                    Write(Data, afterReset);
                }
                Write(Status, transferComplete | frameComplete);
                if(interruption == Interruption.Disable) Write(Control, slaveReceiveDMA);
                if(interruption == Interruption.Remux) MuxHostLinkPins();

                var replacement = new byte[] { 1, 0, nextByte };
                var replacementReplies = 0u;
                exchange(replacement, interval, _ => replacementReplies++);
                emulation.RunFor(TimeInterval.FromNanoseconds(3_000));
                endSelection();
                Equal(1, interruptedReplies, "the stale sample callback cannot reply during the replacement selection");
                Equal(1, replacementReplies, "the replacement replies once");
                Equal(interruption == Interruption.Reset ? afterReset : queued, replacement[2], "the next selection starts with a fresh TX word");
                Equal(nextByte, bus.ReadByte(destination + 1), "DMA stores only the replacement octet");
                Equal(canary, bus.ReadByte(destination + 2), "old clocks do not write beyond the DMA buffer");
                Equal(rxChannel, bus.ReadDoubleWord(complete) & rxChannel, "the two full octets complete RX DMA");
                Equal(0, bus.ReadDoubleWord(errors) & rxChannel, "RX DMA completes without errors");
            }

            public void CheckTimedReset(YuntuSPILink link)
            {
                const uint mode3EightBits = 0xc0000007, mode3NineBits = 0xc0000008;
                const uint fifoEmpty = 2u << 24, fifoOneWord = fifoEmpty | (1u << 8);
                MuxHostLinkPins();
                var exchange = typeof(YuntuSPILink).GetMethod("ExchangeTimed", BindingFlags.Instance | BindingFlags.NonPublic)
                    .CreateDelegate<Action<byte[], TimeInterval, Action<byte[]>>>(link);
                var interval = TimeInterval.FromMicroseconds(16u);
                RunTrial(mode3EightBits, 16, 2, 0x97, 0x42);
                RunTrial(mode3NineBits, 9, 1, 0x12e, 0x7f); // One sampled zero and seven idle bits in the second octet.
                CheckRearmWithPCS(automatic: false);
                CheckRearmWithPCS(automatic: true);
                CheckRearmWithPCS(automatic: false, betweenBursts: true);

                void CheckRearmWithPCS(bool automatic, bool betweenBursts = false)
                {
                    const uint autoPCS = 1u << 25, busy = 1u << 18, transferComplete = 1u << 4;
                    bus.WriteDoubleWord(ClockControl, ClockReset);
                    ConfigureSlave(mode3EightBits);
                    Write(Data, 0x42);
                    var replies = new List<byte[]>();
                    exchange(new byte[] { 1, 0, 0x37 }, interval, replies.Add);
                    // Reset either with the second bit launched or after the entire burst, with PCS still asserted.
                    Run(betweenBursts ? interval.Ticks : 3_250UL);
                    Equal(betweenBursts ? 1u : 0u, (uint)replies.Count, "only a completed burst replies before reset");
                    bus.WriteDoubleWord(ClockControl, ClockReset);
                    Run(250);
                    bus.WriteDoubleWord(ClockControl, ClockEnabled);
                    Write(Configuration, mode3EightBits);
                    Write(Control, automatic ? autoPCS | 1 : 1);
                    Write(Data, 0x83);
                    Equal(automatic ? 0u : busy, spi.ReadDoubleWord(Status) & busy, "only manual PCS reselects SPI4 before a fresh launch");
                    Run(1_000);
                    Equal(fifoOneWord, spi.ReadDoubleWord(TransmitFifo), "TX waits for a new falling edge after reset");
                    Equal(fifoEmpty, spi.ReadDoubleWord(ReceiveFifo), "no RX without a fresh launch after reset");
                    link.Reset();
                    Equal(automatic ? 0u : transferComplete, spi.ReadDoubleWord(Status) & (busy | transferComplete),
                        "PCS release acknowledges only a selection established after reset");
                    Equal(1, (uint)replies.Count, "the host receives exactly one reply");
                    Equal(betweenBursts ? 0x42u : 0x7fu, replies[0][2], "only bits sampled before reset survive");
                    bus.WriteDoubleWord(ClockControl, ClockReset);
                    ConfigureSlave(mode3EightBits);
                    Equal(0, spi.ReadDoubleWord(Status) & busy, "released PCS stays inactive across another reset");
                }

                void RunTrial(uint configuration, ulong resetAfterBits, uint resetOnPulse, uint firstWord, byte secondReply)
                {
                    bus.WriteDoubleWord(ClockControl, ClockReset);
                    ConfigureSlave(configuration);
                    Write(Data, firstWord);
                    Write(Data, 0x42);
                    Write(Data, 0x73);
                    var interrupted = new List<byte[]>();
                    var replacement = new List<byte[]>();
                    var pulses = 0u;
                    spi.ReceiveDataTrigger.AddStateChangedHook(ResetDuringSample);
                    try
                    {
                        exchange(new byte[] { 3, 0, 0x21, 0x32, 0x43 }, interval, interrupted.Add);
                        Run(interval.Ticks * resetAfterBits / 8 - 1);
                        Equal(resetOnPulse - 1, pulses, "the old word still awaits its last sample");
                        Equal(0, (uint)interrupted.Count, "the three-octet burst has not replied before reset");
                        Run(1);
                        Equal(resetOnPulse, pulses, "RX_DATA resets SPI4 during the host sample");
                        Equal(1, (uint)interrupted.Count, "the interrupted burst replies once on reset");
                        Equal(0x97, interrupted[0][2], "the interrupted reply preserves the earlier completed octet");
                        Equal(secondReply, interrupted[0][3], "the interrupted reply includes the bits sampled at reset");
                        Equal(0xff, interrupted[0][4], "the unclocked final octet returns idle bits");
                        Equal(0, (uint)replacement.Count, "the replacement still awaits its wire clocks");

                        Run(2 * interval.Ticks);
                        Equal(1, (uint)interrupted.Count, "the abandoned burst sends no late reply");
                        Equal(1, (uint)replacement.Count, "the replacement burst replies once");
                        Equal(0xa5, replacement[0][2], "the replacement reply comes from fresh TX data");
                        Equal(resetOnPulse + 1, pulses, "only the replacement adds an RX_DATA pulse after reset");
                        Equal(fifoOneWord, spi.ReadDoubleWord(ReceiveFifo), "only the replacement reaches RX FIFO after reset");
                        Equal(0xb6, spi.ReadDoubleWord(Data), "the retained RX word belongs to the replacement burst");
                        link.Reset();
                    }
                    finally
                    {
                        spi.ReceiveDataTrigger.RemoveStateChangedHook(ResetDuringSample);
                    }

                    void ResetDuringSample(bool level)
                    {
                        if(!level || ++pulses != resetOnPulse) return;
                        link.Reset();
                        bus.WriteDoubleWord(ClockControl, ClockReset);
                        ConfigureSlave(mode3EightBits);
                        Write(Data, 0xa5);
                        exchange(new byte[] { 1, 0, 0xb6 }, interval, replacement.Add);
                    }
                }

                void ConfigureSlave(uint configuration)
                {
                    bus.WriteDoubleWord(ClockControl, ClockEnabled);
                    Write(Configuration, configuration);
                    Write(Control, 1);
                }

                static void Run(ulong ns)
                    => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(ns));
            }

            public void CheckTimedClockGate(IMachine machine, YuntuSPILink link, YuntuGPIO portC, YuntuGPIO portD)
            {
                const int sck = 2, pcs = 3, sin = 7, sout = 6;
                const ulong portDInput = 0x40011310;
                const uint mode3EightBits = 0xc0000007, rxDmaEnable = 1u << 28, spi4RxRequest = 0x42;
                const uint rxReady = 1, frameComplete = 1u << 3, busy = 1u << 18, fifoEmpty = 2u << 24;
                const uint receiveChannel = 1, resumedWord = 0xb5;
                const byte incoming = 0xa6;
                portC.OnGPIO(sck, true);
                portC.OnGPIO(pcs, true);
                MuxHostLinkPins();
                bus.WriteDoubleWord(DmaMux, spi4RxRequest);
                ConfigureSlave(0x83);

                // Mode 3 samples rising edges. Suppress the third, fourth and fifth samples while PCS stays low.
                portC.OnGPIO(pcs, false);
                uint heldOutput = 0;
                for(var bit = 0; bit < 8; bit++)
                {
                    if(bit == 2) bus.WriteDoubleWord(ClockControl, ClockGated);
                    if(bit == 5) bus.WriteDoubleWord(ClockControl, ClockEnabled);
                    ClockInput((incoming & (0x80 >> bit)) != 0);
                    heldOutput = (heldOutput << 1) | ReadOutput();
                }
                Equal(0x80, heldOutput, "the pad holds the second TX bit low while gated");
                CheckPartialWord("pin-driven SPI4");
                ClockInput(true);
                ClockInput(false);
                CheckPartialWord("pin-driven SPI4 after two more clocks");
                ClockInput(true);
                CheckCompleteWord("pin-driven SPI4 after its last clock");
                Equal(resumedWord, spi.ReadDoubleWord(Data), "the pin-driven SPI4 retains the five enabled samples as a prefix");
                portC.OnGPIO(pcs, true);

                bus.WriteDoubleWord(ClockControl, ClockReset);
                ConfigureSlave(0x83);
                var exchange = typeof(YuntuSPILink).GetMethod("ExchangeTimed", BindingFlags.Instance | BindingFlags.NonPublic)
                    .CreateDelegate<Action<byte[], TimeInterval, Action<byte[]>>>(link);
                var exchangeBits = typeof(YuntuSPILink).GetMethod("ExchangeTimedBits", BindingFlags.Instance | BindingFlags.NonPublic)
                    .CreateDelegate<Action<byte[], TimeInterval, byte[], Action<byte[]>>>(link);
                var endSelection = typeof(YuntuSPILink).GetMethod("EndHostSelection", BindingFlags.Instance | BindingFlags.NonPublic)
                    .CreateDelegate<Action>(link);
                var interval = TimeInterval.FromNanoseconds(16_000);
                var frame = new byte[] { 1, 0, incoming };
                var replies = 0u;
                exchange(frame, interval, _ => replies++);

                Run(4_500);
                Equal(fifoEmpty, spi.ReadDoubleWord(TransmitFifo), "the host latches the TX word before the gate closes");
                bus.WriteDoubleWord(ClockControl, ClockGated);
                Run(6_000);
                bus.WriteDoubleWord(ClockControl, ClockEnabled);
                Run(5_499);
                Equal(0, replies, "the host still clocks all eight wire bits before its reply");
                Run(1);
                Equal(1, replies, "the host gets one reply at the original wire deadline");
                Equal(heldOutput, frame[2], "the host sees the held SOUT level while the slave is gated");
                CheckPartialWord("timed host SPI4");

                // The five enabled samples carry 10110. The next three enabled clocks append 101, without padding.
                var twoBits = new byte[] { 1, 0, 0b10 };
                exchangeBits(twoBits, interval, new byte[] { 2 }, _ => replies++);
                Run(4_000);
                Equal(2, replies, "the host receives a two-bit reply at its own wire deadline");
                Equal(0b01, twoBits[2], "the shifter transmits the two retained bits before the last bit");
                CheckPartialWord("timed host SPI4 after two more clocks");

                var finalBit = new byte[] { 1, 0, 1 };
                exchangeBits(finalBit, interval, new byte[] { 1 }, _ => replies++);
                Run(1_999);
                Equal(2, replies, "the host still waits for the final sampling edge");
                CheckPartialWord("timed host SPI4 before its last clock");
                Run(1);
                Equal(3, replies, "the host receives its last bit exactly once");
                Equal(1, finalBit[2], "the shifter transmits the final retained bit");
                CheckCompleteWord("timed host SPI4 after its last clock");

                // A two-minor-loop DMA descriptor consumes exactly one word from the single RX request.
                const ulong requestEnable = 0x40008018, done = 0x40008024, descriptor = 0x40008400;
                const uint dataAddress = 0x4002e024, receiveBuffer = 0x20003400, canary = 0x11223344;
                bus.WriteDoubleWord(receiveBuffer, canary);
                bus.WriteDoubleWord(descriptor, dataAddress);
                bus.WriteDoubleWord(descriptor + 4, 0); // Fixed byte source and one byte per read/write.
                bus.WriteDoubleWord(descriptor + 8, 1);
                bus.WriteDoubleWord(descriptor + 0x10, receiveBuffer);
                bus.WriteDoubleWord(descriptor + 0x14, (2u << 16) | 1);
                bus.WriteDoubleWord(descriptor + 0x1c, 2u << 16);
                bus.WriteDoubleWord(requestEnable, receiveChannel);
                Equal((canary & ~0xffu) | resumedWord, bus.ReadDoubleWord(receiveBuffer),
                    "RX DMA writes the reconstructed word and preserves the following byte");
                Equal(1, bus.ReadDoubleWord(descriptor + 0x14) >> 16, "RX DMA consumes exactly one request");
                Equal(0, bus.ReadDoubleWord(done) & receiveChannel, "RX DMA still awaits a second frame");
                Equal(0, DmaRequests & receiveChannel, "the reconstructed word's DMA request clears when drained");
                bus.WriteDoubleWord(requestEnable, 0);

                endSelection();
                Equal(0, spi.ReadDoubleWord(Status) & busy, "PCS release discards the interrupted shifter state");
                const uint dataHighImpedance = 1u << 14;
                Write(Control, rxDmaEnable | dataHighImpedance | 1);
                Write(Status, uint.MaxValue);
                Write(Data, 0x3c);
                var next = new byte[] { 1, 0, 0x57 };
                exchange(next, interval, _ => replies++);
                Run(interval.Ticks);
                Equal(4, replies, "the next selection replies once");
                Equal(0x3c, next[2], "the next selection transmits its fresh TX word");
                Equal(rxReady | frameComplete, spi.ReadDoubleWord(Status) & (rxReady | frameComplete),
                    "the next selection completes one frame");
                Equal(receiveChannel, DmaRequests & receiveChannel, "the next complete RX word asserts DMA");
                Expect(spi.IRQ.IsSet, "the completed RX word raises the IRQ");
                Equal(fifoEmpty | (1u << 8), spi.ReadDoubleWord(ReceiveFifo), "only the new selection publishes one RX word");
                Equal(0x57, spi.ReadDoubleWord(Data), "the next RX word begins on the new selection");
                endSelection();

                // DHZEN releases the low final bit of 0x3c before the next selection, even without SWREN.
                Write(Status, uint.MaxValue);
                Write(Data, 0xc3);
                CheckGatedStart();
                bus.WriteDoubleWord(ClockControl, ClockReset);
                ConfigureSlave();
                CheckGatedStart();

                const uint txReady = 1u << 1;
                bus.WriteDoubleWord(ClockControl, ClockReset);
                ConfigureSlave();
                Write(Interrupts, txReady);
                Expect(!spi.IRQ.IsSet, "one queued TX word keeps the zero-watermark IRQ inactive");
                var gateCount = 0u;
                spi.IRQ.AddStateChangedHook(GateAtTxLatch);
                try
                {
                    var interruptedLatch = new byte[] { 1, 0, incoming };
                    exchange(interruptedLatch, interval, _ => replies++);
                    Run(999);
                    Equal(0, gateCount, "the TX IRQ leaves the clock running until the first leading edge");
                    Run(1);
                    Equal(1, gateCount, "the TX IRQ closes the clock synchronously at the first latch");
                    Equal(ClockGated, bus.ReadDoubleWord(ClockControl), "the synchronous latch IRQ gates IPC46");
                    Equal(fifoEmpty, spi.ReadDoubleWord(TransmitFifo), "gating during the TX IRQ preserves the latched word");

                    Run(500);
                    Write(Interrupts, rxReady);
                    bus.WriteDoubleWord(ClockControl, ClockEnabled);
                    Run(14_499);
                    Equal(8, replies, "the latched burst waits for the eighth sampling edge");
                    CheckPartialWord("timed host SPI4 before the last clock after a synchronous latch gate");
                    Run(1);
                    Equal(9, replies, "the latched burst replies once at the original deadline");
                    Equal(0xc3, interruptedLatch[2], "reopening before the first sample preserves every latched TX bit");
                    CheckCompleteWord("timed host SPI4 after a synchronous latch gate");
                    Equal(incoming, spi.ReadDoubleWord(Data), "reopening before the first sample captures every RX bit");
                    endSelection();
                }
                finally
                {
                    spi.IRQ.RemoveStateChangedHook(GateAtTxLatch);
                }

                CheckGatedSample();
                CheckTimedClockRemux(10_500);
                CheckTimedClockRemux(9_500);
                CheckGuestClockRemux();

                uint ReadOutput() => (bus.ReadDoubleWord(portDInput) >> sout) & 1;

                void CheckGatedStart()
                {
                    var before = replies;
                    bus.WriteDoubleWord(ClockControl, ClockGated);
                    var startsGated = new byte[] { 1, 0, incoming };
                    exchange(startsGated, interval, _ => replies++);

                    // Mode 3 needs a leading edge before its matching sampling edge. The first leading edge is gated.
                    Run(1_500);
                    bus.WriteDoubleWord(ClockControl, ClockEnabled);
                    Run(1_499);
                    Equal(fifoEmpty | (1u << 8), spi.ReadDoubleWord(TransmitFifo),
                        "the first trailing edge cannot latch a word when its leading edge was gated");
                    Run(1);
                    Equal(fifoEmpty, spi.ReadDoubleWord(TransmitFifo), "the second leading edge latches the original TX word");
                    Run(12_999);
                    Equal(before, replies, "a burst starting gated still waits for its last wire edge");
                    Run(1);
                    Equal(before + 1, replies, "the burst starting gated replies once at sixteen microseconds");
                    Equal(0xe1, startsGated[2], "the first MISO bit is idle, followed by the first seven bits of 0xc3");
                    CheckPartialWord("timed host SPI4 after a gated first leading edge");

                    var remainingBit = new byte[] { 1, 0, 1 };
                    exchangeBits(remainingBit, interval, new byte[] { 1 }, _ => replies++);
                    Run(1_999);
                    CheckPartialWord("timed host SPI4 before completing the late-started word");
                    Run(1);
                    Equal(before + 2, replies, "the remaining wire bit replies once");
                    Equal(1, remainingBit[2], "the last MISO bit completes 0xc3");
                    CheckCompleteWord("timed host SPI4 after completing the late-started word");
                    Equal(0x4d, spi.ReadDoubleWord(Data), "the late-started RX word combines the last seven bits of 0xa6 and the final bit");
                    endSelection();
                }

                void CheckGatedSample()
                {
                    // Gate the first rising edge and the next falling edge without releasing PCS.
                    // The bit prepared at 1 us is sampled at 4 us, even across host FIFO batches.
                    const byte tx = 0x52;
                    bus.WriteDoubleWord(ClockControl, ClockReset);
                    ConfigureSlave(tx);
                    portC.OnGPIO(pcs, false);
                    Run(1_000);
                    portC.OnGPIO(sck, false);
                    Run(500);
                    bus.WriteDoubleWord(ClockControl, ClockGated);
                    Run(500);
                    portC.OnGPIO(sck, true);
                    Equal(0, ReadOutput(), "PD6 holds the first bit during the missed sample");
                    uint miso = 0;
                    for(var bit = 7; bit >= 0; bit--)
                    {
                        Run(1_000);
                        portC.OnGPIO(sck, false);
                        portD.OnGPIO(sin, (incoming & (1 << bit)) != 0);
                        Run(500);
                        if(bit == 7) bus.WriteDoubleWord(ClockControl, ClockEnabled);
                        miso = (miso << 1) | ReadOutput();
                        Run(500);
                        CheckPartialWord("pads before the last sample");
                        portC.OnGPIO(sck, true);
                    }
                    CheckCompleteWord("pads at 18 us");
                    Equal(incoming, spi.ReadDoubleWord(Data), "the eight enabled samples reach RX");
                    Equal(tx, miso, "PD6 shifts all eight bits");
                    portC.OnGPIO(pcs, true);

                    foreach(var split in new[] { false, true })
                    {
                        bus.WriteDoubleWord(ClockControl, ClockReset);
                        ConfigureSlave(tx);
                        var samples = new List<byte>();
                        void Collect(byte[] reply) => samples.AddRange(reply[2..]);
                        if(split) exchangeBits(new byte[] { 1, 0, 0 }, interval, new byte[] { 1 }, Collect);
                        else exchangeBits(new byte[] { 2, 0, 0, incoming }, interval, new byte[] { 1, 8 }, Collect);
                        Run(1_500);
                        bus.WriteDoubleWord(ClockControl, ClockGated);
                        Run(500);
                        Equal(split ? 1u : 0u, (uint)samples.Count, "only the separate one-bit burst has replied");
                        if(split) exchangeBits(new byte[] { 1, 0, incoming }, interval, new byte[] { 8 }, Collect);
                        Run(1_500);
                        bus.WriteDoubleWord(ClockControl, ClockEnabled);
                        Run(14_499);
                        CheckPartialWord("bridge before the last sample");
                        Equal(split ? 1u : 0u, (uint)samples.Count, "no early host reply");
                        Run(1);
                        CheckCompleteWord("bridge at 18 us");
                        Equal(incoming, spi.ReadDoubleWord(Data), "the host preserves the latched bit across bursts");
                        Equal(2, (uint)samples.Count, "both widths have a reply");
                        Equal(0, samples[0], "the host samples the held PD6 level while gated");
                        Equal(miso, samples[1], "the host agrees with the physical pad shifter");
                        endSelection();
                    }

                    bus.WriteDoubleWord(ClockControl, ClockReset);
                    ConfigureSlave(tx);
                    var released = new List<byte[]>();
                    exchangeBits(new byte[] { 2, 0, 0, incoming }, interval, new byte[] { 1, 8 }, released.Add);
                    Run(1_500);
                    bus.WriteDoubleWord(ClockControl, ClockGated);
                    Run(5_000);
                    Equal(0, (uint)released.Count, "the host still awaits the gated burst at 6.5 us");
                    endSelection();
                    Equal(1, (uint)released.Count, "PCS release replies once while gated");
                    Equal(0, released[0][2], "the first field samples PD6 low at 2 us");
                    Equal(0x3f, released[0][3], "the second field keeps the low samples at 4 and 6 us before the idle tail");
                    bus.WriteDoubleWord(ClockControl, ClockEnabled);
                    Run(12_000);
                    Equal(1, (uint)released.Count, "the original burst deadline cannot reply again after PCS release");
                    Equal(0, spi.ReadDoubleWord(Status) & busy, "the gated selection stays released after clock recovery");
                    CheckPartialWord("bridge after gated PCS release");
                }

                void GateAtTxLatch(bool level)
                {
                    if(!level || gateCount != 0) return;
                    gateCount++;
                    bus.WriteDoubleWord(ClockControl, ClockGated);
                }

                void CheckTimedClockRemux(ulong reconnectAt)
                {
                    const ulong clockPad = 0x40014000 + 4 * sck;
                    const uint spiFunction = 5u << 8;
                    bus.WriteDoubleWord(ClockControl, ClockReset);
                    ConfigureSlave(0x83);
                    var remuxed = new byte[] { 1, 0, incoming };
                    var remuxReplies = 0u;
                    exchange(remuxed, interval, _ => remuxReplies++);
                    Run(4_500);
                    Equal(fifoEmpty, spi.ReadDoubleWord(TransmitFifo), "the host latches TX before SCK is remuxed");
                    bus.WriteDoubleWord(clockPad, 0); // ALT0 disconnects SCK while PCS stays selected.
                    Run(reconnectAt - 4_500);
                    bus.WriteDoubleWord(clockPad, spiFunction);
                    Run(15_999 - reconnectAt);
                    Equal(0, remuxReplies, "SCK remux preserves the host's original octet deadline");
                    Run(1);
                    Equal(1, remuxReplies, "the host receives one octet reply after SCK remux");
                    Equal(heldOutput, remuxed[2], $"MISO holds the last driven zero when PC2 reconnects at {reconnectAt} ns");
                    CheckPartialWord("timed host SPI4 with SCK remux");

                    var tail = new byte[] { 1, 0, 0b101 };
                    exchangeBits(tail, interval, new byte[] { 3 }, _ => remuxReplies++);
                    Run(5_999);
                    Equal(1, remuxReplies, "the host still awaits the third new wire clock");
                    CheckPartialWord("timed host SPI4 before the last clock after SCK remux");
                    Run(1);
                    Equal(2, remuxReplies, "exactly three later wire clocks finish the retained word");
                    Equal(0b011, tail[2], "SCK remux preserves the last three TX bits");
                    CheckCompleteWord("timed host SPI4 after completing the retained word after SCK remux");
                    Equal(resumedWord, spi.ReadDoubleWord(Data), "SCK remux omits only the three disconnected samples");
                    endSelection();
                }

                void CheckGuestClockRemux()
                {
                    var cpu = (YuntuCortexM)machine["sysbus.cpu"];
                    if(!cpu.GetRuntimeCapabilities().Contains(" mmio_prefix_sync=1", StringComparison.Ordinal)) return;
                    const uint vectors = 0x20000000, entry = 0x20000100;
                    const ulong clockPad = 0x40014000 + 4 * sck;
                    var pinControl = (YuntuPinControl)machine["sysbus.pctrlc"];
                    cpu.Reset();
                    bus.WriteDoubleWord(ClockControl, ClockReset);
                    ConfigureSlave();
                    bus.WriteDoubleWord(vectors, 0x20003000);
                    bus.WriteDoubleWord(vectors + 4, entry | 1);
                    cpu.VectorTableOffset = vectors;
                    cpu.PerformanceInMips = 10;
                    cpu.AssembleBlock(entry, $@"
movw r0, #{clockPad & 0xffff}
movt r0, #{clockPad >> 16}
movs r1, #0
.rept 42
nop
.endr
str r1, [r0]
b .");
                    ulong? startedAt = null, remuxedAt = null;
                    cpu.AddHook(entry, RecordEntry);
                    pinControl.FunctionChanged += RecordRemux;
                    try
                    {
                        exchange(new byte[] { 1, 0, incoming }, interval, _ => { });
                        cpu.IsHalted = false;
                        cpu.TimeHandle.Enabled = true;
                        Run(8_000);
                    }
                    finally
                    {
                        cpu.IsHalted = true;
                        pinControl.FunctionChanged -= RecordRemux;
                        cpu.RemoveHook(entry, RecordEntry);
                        endSelection();
                        MuxHostLinkPins();
                    }
                    var delay = remuxedAt - startedAt;
                    Expect(delay is >= 4_500 and <= 4_600, $"PC2 remux follows the guest STR after 45 instructions, got {delay} ns from entry");

                    void RecordEntry(ICpuSupportingGdb _, ulong address)
                    {
                        cpu.SyncTime();
                        startedAt ??= machine.ClockSource.CurrentValue.Ticks;
                    }

                    void RecordRemux(int pin)
                    {
                        if(pin == sck) remuxedAt ??= machine.ClockSource.CurrentValue.Ticks;
                    }
                }

                void ConfigureSlave(byte tx = 0xc3)
                {
                    bus.WriteDoubleWord(ClockControl, ClockEnabled);
                    Write(Configuration, mode3EightBits);
                    Write(Interrupts, rxReady);
                    Write(Control, rxDmaEnable | 1);
                    Write(Data, tx);
                }

                void CheckPartialWord(string peer)
                {
                    Equal(fifoEmpty, spi.ReadDoubleWord(ReceiveFifo), $"{peer} omits gated samples and leaves RX empty");
                    Equal(0, spi.ReadDoubleWord(Status) & (rxReady | frameComplete), $"{peer} leaves the partially clocked frame incomplete");
                    Equal(0, DmaRequests & receiveChannel, $"{peer} leaves RX DMA inactive");
                    Expect(!spi.IRQ.IsSet, $"{peer} leaves the RX IRQ inactive");
                }

                void CheckCompleteWord(string peer)
                {
                    Equal(fifoEmpty | (1u << 8), spi.ReadDoubleWord(ReceiveFifo), $"{peer} publishes exactly one RX word");
                    Equal(rxReady | frameComplete, spi.ReadDoubleWord(Status) & (rxReady | frameComplete), $"{peer} completes a frame");
                    Equal(receiveChannel, DmaRequests & receiveChannel, $"{peer} raises one RX DMA level");
                    Expect(spi.IRQ.IsSet, $"{peer} raises the RX IRQ");
                }

                void ClockInput(bool high)
                {
                    portC.OnGPIO(sck, false);
                    portD.OnGPIO(sin, high);
                    portC.OnGPIO(sck, true);
                }

                static void Run(ulong ns)
                    => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(ns));
            }

            private void MuxHostLinkPins()
            {
                const ulong portC = 0x40014000, portD = 0x40015000;
                const uint alt5 = 5u << 8;
                bus.WriteDoubleWord(portC + 2 * 4, alt5); // SCK.
                bus.WriteDoubleWord(portC + 3 * 4, alt5); // PCS0.
                bus.WriteDoubleWord(portD + 7 * 4, alt5); // SIN.
                bus.WriteDoubleWord(portD + 6 * 4, alt5); // SOUT.
            }

            public void CheckClock()
            {
                bus.WriteDoubleWord(DmaMux, 0x4342);
                bus.WriteDoubleWord(ClockControl, 1);
                Write(Configuration, 0xc0000007);
                Write(Interrupts, 1);
                Write(TransmitFifo, 1);
                Write(Control, 0x30000001);
                Write(Data, 0xab);
                Write(Data, 0xcd);
                Equal(0xff, spi.Transmit(0x61), "disconnected functional clock blocks transfers");
                Equal(0x20000, spi.ReadDoubleWord(Status), "disconnected clock leaves the FIFOs idle");
                bus.WriteDoubleWord(ClockControl, ClockGated);
                Equal(0xff, spi.Transmit(0x62), "gate off blocks SPI even with a selected clock source");
                bus.WriteDoubleWord(ClockControl, ClockEnabled);
                Equal(0xab, spi.Transmit(0x63), "enabling the clock resumes the TX FIFO");
                Expect(spi.IRQ.IsSet, "active SPI asserts the RX IRQ");
                Equal(1, DmaRequests, "at the TX watermark only RX DMA requests service");
                bus.WriteDoubleWord(ClockControl, ClockGated);
                Expect(!spi.IRQ.IsSet, "clock gate suppresses the IRQ");
                Equal(0, DmaRequests, "clock gate suppresses DMA requests");
                Equal(0xff, spi.Transmit(0x64), "gated SPI blocks transfers");
                Equal(0x2000100, spi.ReadDoubleWord(ReceiveFifo), "gated SPI retains queued RX data");
                bus.WriteDoubleWord(ClockControl, ClockEnabled);
                Expect(spi.IRQ.IsSet, "ungating reasserts the pending IRQ");
                Equal(1, DmaRequests, "ungating reasserts the pending RX DMA request");
                Equal(0x63, spi.ReadDoubleWord(Data), "ungating exposes queued RX data");
                Equal(0xcd, spi.Transmit(0x65), "gated SPI retains queued TX data");
                Equal(3, DmaRequests, "draining TX below its watermark asserts both DMA requests");
                bus.WriteDoubleWord(ClockControl, ClockReset);
                Write(Control, 0x30000001);
                Write(Data, 0xee);
                bus.WriteDoubleWord(ClockControl, ClockEnabled);
                Equal(0, spi.ReadDoubleWord(Control), "software reset restores CTRL and drops writes");
                Equal(0x1f, spi.ReadDoubleWord(Configuration), "software reset restores TXCFG");
                Equal(0x20002, spi.ReadDoubleWord(Status), "software reset clears status");
                Equal(0x2000000, spi.ReadDoubleWord(TransmitFifo), "software reset clears TX FIFO");
                Equal(0x2000000, spi.ReadDoubleWord(ReceiveFifo), "software reset clears RX FIFO");
                Expect(!spi.IRQ.IsSet, "software reset clears the IRQ");
                Equal(0, DmaRequests, "software reset clears DMA requests");
            }

            public void CheckCommandFifo()
            {
                bus.WriteDoubleWord(ClockControl, ClockEnabled);
                Write(Configuration, 0xc0000007);
                Write(TransmitFifo, 1);
                bus.WriteByte(DmaMux, 0x43);
                Write(Control, 0x20000001);
                Equal(0xc0000007, spi.ReadDoubleWord(Configuration), "front command becomes active on enable");
                Equal(0x2000001, spi.ReadDoubleWord(TransmitFifo), "initial TX FIFO is empty");
                Equal(1, DmaRequests & 1, "initial TX FIFO asserts DMA");
                Write(Data, 0xb2);
                Write(Configuration, 0xc0880007);
                Write(Data, 0x96);
                Equal(0x2000301, spi.ReadDoubleWord(TransmitFifo), "configuration occupies the shared TX FIFO");
                Equal(0, DmaRequests & 1, "the queued command counts toward the TX watermark");
                Equal(0xb2, spi.Transmit(0x34), "earlier TX data retains the previous configuration");
                Equal(0x34, spi.ReadDoubleWord(Data), "earlier RX data retains the previous configuration");
                Equal(0x2000101, spi.ReadDoubleWord(TransmitFifo), "consuming the data and command reaches the watermark");
                Equal(0, DmaRequests & 1, "reaching the TX watermark leaves DMA clear");
                Equal(0x69, spi.Transmit(0x74), "following data uses LSB-first");
                Equal(1, DmaRequests & 1, "draining the last word reasserts TX DMA");
                Equal(ReceiveEmpty, spi.ReadDoubleWord(Status) & ReceiveEmpty, "following data masks the receiver");
                spi.FinishTransmission();
                bus.WriteByte(SpiBase + Configuration + 2, 0);
                bus.WriteWord(SpiBase + Configuration, 0x1f);
                Equal(0xc0880007, spi.ReadDoubleWord(Configuration), "TXCFG ignores 8- and 16-bit writes");
                for(uint value = 1; value <= 4; value++)
                {
                    spi.WriteDoubleWord(Data, value);
                }
                Write(Configuration, 0xc0000007);
                Equal(0x2000401, spi.ReadDoubleWord(TransmitFifo), "full TX FIFO rejects the command");
                foreach(var expected in new uint[] { 0x80, 0x40, 0xc0, 0x20 })
                {
                    Equal(expected, spi.Transmit(0x34), "full TX FIFO preserves queued words");
                }
                spi.FinishTransmission();
                Write(Data, 0xb2);
                Write(Configuration, 0xc0000007);
                Write(TransmitFifo, 0x8001);
                Equal(0xc0880007, spi.ReadDoubleWord(Configuration), "FIFO reset discards the pending command");
                Equal(0x2000001, spi.ReadDoubleWord(TransmitFifo), "FIFO reset clears queued data");
                bus.WriteDoubleWord(ClockControl, ClockGated);
                Write(Configuration, 0xc0000007);
                Write(Data, 0xb2);
                Equal(0xff, spi.Transmit(0x34), "the gate suspends transfers");
                Equal(0x2000201, spi.ReadDoubleWord(TransmitFifo), "the gate suspends command and data consumption");
                bus.WriteDoubleWord(ClockControl, ClockEnabled);
                Equal(0xb2, spi.Transmit(0x34), "gate release applies the queued command before TX");
                Equal(0x34, spi.ReadDoubleWord(Data), "gate release applies the queued command before RX");
            }

            public void CheckReceiveMatch()
            {
                bus.WriteByte(DmaMux, 0x42);
                SetUpMatch(2);
                Receive(0x66, 0x43);
                Expect(!Matched && !spi.IRQ.IsSet, "first-word mode ignores later matches");
                Equal(0x66, spi.ReadDoubleWord(Data), "normal receive mode retains the first unmatched word");
                Equal(0x43, spi.ReadDoubleWord(Data), "normal receive mode retains the second unmatched word");
                spi.FinishTransmission();
                Receive(0x65);
                Expect(Matched && spi.IRQ.IsSet, "first word matching MATCH1 sets MATIF and IRQ");
                bus.WriteByte(SpiBase + Status, MatchFlag);
                Expect(!Matched && !spi.IRQ.IsSet, "acknowledging the match clears MATIF and IRQ");
                Equal(0x65, spi.ReadDoubleWord(Data), "acknowledging the match preserves the FIFO");

                SetUpMatch(3);
                Receive(0x66, 0x43);
                Expect(Matched, "any-word mode checks later words");
                SetUpMatch(4);
                Receive(0x66, 0x43, 0x65);
                Expect(!Matched, "first-pair mode only compares the first two words");
                SetUpMatch(4);
                Receive(0x43, 0x65);
                Expect(Matched, "first-pair mode matches an ordered pair");

                SetUpMatch(5, receiveOnly: true);
                Receive(0x43);
                spi.FinishTransmission();
                Receive(0x65);
                Expect(!Matched, "ordered pairs cannot straddle chip-select");
                Equal(0, DmaRequests & 1, "an interrupted pair leaves RX DMA clear");
                Receive(0x43, 0x66, 0x65);
                Expect(!Matched, "ordered pairs must be consecutive");
                Equal(ReceiveEmpty, spi.ReadDoubleWord(Status) & ReceiveEmpty, "unmatched words leave RX FIFO empty");
                Receive(0x43, 0x65, 0x66);
                Expect(Matched && spi.IRQ.IsSet, "RXMO asserts MATIF and IRQ after a match");
                Equal(1, DmaRequests & 1, "RXMO enables DMA after a match");
                Equal(0x65, spi.ReadDoubleWord(Data), "RXMO stores the word completing the match");
                Equal(0x66, spi.ReadDoubleWord(Data), "RXMO stores the word following the match");
                bus.WriteByte(SpiBase + Status, MatchFlag);
                Receive(0x66);
                Expect(!Matched, "acknowledging MATIF re-arms RXMO");
                Equal(0, DmaRequests & 1, "RXMO clears RX DMA after acknowledgement");

                SetUpMatch(6, 0xb2, 0xf0);
                Receive(0x66, 0xba);
                Expect(!Matched, "the first masked comparator ignores later words");
                spi.FinishTransmission();
                Receive(0xba);
                Expect(Matched, "the first masked comparator uses MATCH1 as a mask");
                SetUpMatch(7, 0xb2, 0xf0, configuration: 0xc0800007);
                Receive(0x66, 0x5d);
                Expect(Matched, "the any-word masked comparator checks decoded LSBF data");
                Equal(0x66, spi.ReadDoubleWord(Data), "first decoded LSBF word");
                Equal(0xba, spi.ReadDoubleWord(Data), "second decoded LSBF word");
                SetUpMatch(3, configuration: 0xc0080007);
                Receive(0x43);
                Expect(!Matched, "receive mask prevents matching");
                Equal(ReceiveEmpty, spi.ReadDoubleWord(Status) & ReceiveEmpty, "receive mask prevents FIFO writes");
            }

            public void CheckFrames()
            {
                const uint mode3 = 0xc0000000, byteSwap = 1u << 22, lsbFirst = 1u << 23;
                const uint frame16 = 15, frame24 = 23, frame40 = 39, frameComplete = 8, transferComplete = 16;
                const uint fifoSize = 2u << 24, oneWord = fifoSize | (1u << 8);
                bus.WriteDoubleWord(ClockControl, ClockEnabled);
                bus.WriteByte(DmaMux, 0x42);
                Write(Configuration, mode3 | frame16);
                Write(Control, 0x10000001);
                Write(Interrupts, 1);
                Write(Data, 0x1234);
                Write(Configuration, mode3 | lsbFirst | byteSwap | frame24);
                Write(Data, 0x13579bdf);
                Equal(0x12, spi.Transmit(0xa5), "16-bit slave emits first wire byte from its TX word");
                Equal(mode3 | frame16, spi.ReadDoubleWord(Configuration), "queued command waits for the active frame");
                Equal(fifoSize, spi.ReadDoubleWord(ReceiveFifo), "incomplete word stays outside RX FIFO");
                Equal(0, spi.ReadDoubleWord(Status) & (frameComplete | StartOfFrame), "first byte leaves FCIF and SOF clear");
                Expect(!spi.IRQ.IsSet && (DmaRequests & 1) == 0, "partial RX word keeps IRQ and DMA inactive");
                Equal(0x34, spi.Transmit(0x5a), "second wire byte uses the same TX word");
                Equal(oneWord, spi.ReadDoubleWord(ReceiveFifo), "last byte publishes exactly one RX word");
                Equal(frameComplete | StartOfFrame, spi.ReadDoubleWord(Status) & (frameComplete | transferComplete | StartOfFrame),
                    "first 16-bit reception sets FCIF and marks the queued word");
                Expect(spi.IRQ.IsSet && (DmaRequests & 1) != 0, "completed RX word asserts IRQ and DMA");
                Equal(0xa55a, spi.ReadDoubleWord(Data), "MSB-first word is reconstructed in RX FIFO");
                Expect(!spi.IRQ.IsSet && (DmaRequests & 1) == 0, "draining the whole word clears IRQ and DMA");

                Write(Status, frameComplete);
                Equal(mode3 | lsbFirst | byteSwap | frame24, spi.ReadDoubleWord(Configuration), "queued TXCFG activates at frame boundary");
                Equal(0xc8, spi.Transmit(0x96), "24-bit TX applies BSW before LSB-first serialization");
                Equal(0xea, spi.Transmit(0x2c), "24-bit TX shifts the second swapped byte");
                Equal(fifoSize, spi.ReadDoubleWord(ReceiveFifo), "24-bit RX waits for its third byte");
                Equal(0xd9, spi.Transmit(0xf0), "24-bit TX shifts the final swapped byte");
                Equal(0x69340f00, spi.ReadDoubleWord(Data), "24-bit RX applies full-word BSW after LSB-first decoding");
                spi.FinishTransmission();
                Equal(frameComplete | transferComplete, spi.ReadDoubleWord(Status) & (frameComplete | transferComplete),
                    "ending PCS completes the transfer");

                Write(Status, uint.MaxValue);
                Write(Configuration, mode3 | frame40);
                Write(Data, 0x89674523);
                Write(Data, 0xab);
                Equal(0x89, spi.Transmit(0x01), "40-bit frame starts its 32-bit FIFO word");
                Equal(0x67, spi.Transmit(0x23), "40-bit frame shifts the same FIFO word");
                Equal(0x45, spi.Transmit(0x45), "40-bit frame shifts all four word bytes");
                Equal(0x23, spi.Transmit(0x67), "40-bit frame completes the 32-bit FIFO word");
                Equal(oneWord, spi.ReadDoubleWord(ReceiveFifo), "32-bit prefix is visible in RX FIFO");
                Equal(StartOfFrame, spi.ReadDoubleWord(Status) & StartOfFrame, "first 32-bit word carries SOF before the 40-bit frame ends");
                Equal(0x01234567, spi.ReadDoubleWord(Data), "40-bit frame exposes the first word before frame end");
                Equal(0, spi.ReadDoubleWord(Status) & frameComplete, "32-bit prefix does not complete a 40-bit frame");
                bus.WriteDoubleWord(ClockControl, ClockGated);
                Equal(0xff, spi.Transmit(0xff), "clock gate leaves the last byte pending");
                bus.WriteDoubleWord(ClockControl, ClockEnabled);
                Equal(0xab, spi.Transmit(0x5a), "final byte consumes its own FIFO word after the gate reopens");
                Equal(0, spi.ReadDoubleWord(Status) & StartOfFrame, "last word of the same frame carries no SOF");
                Equal(0x5a, spi.ReadDoubleWord(Data), "40-bit frame publishes its shorter final word separately");
                Equal(frameComplete, spi.ReadDoubleWord(Status) & frameComplete, "last byte completes the 40-bit frame");
                spi.FinishTransmission();

                Write(Status, uint.MaxValue);
                Write(Configuration, mode3 | frame16);
                Write(Data, 0xaa55);
                Write(Data, 0x0102);
                Equal(0xaa, spi.Transmit(0x55), "last selection starts a new 16-bit word");
                spi.FinishTransmission();
                Equal(fifoSize, spi.ReadDoubleWord(ReceiveFifo), "PCS release discards an incomplete RX word");
                Equal(0, spi.ReadDoubleWord(Status) & frameComplete, "incomplete word leaves FCIF clear");
                Equal(0x01, spi.Transmit(0x11), "next selection starts the next TX FIFO word");
                Equal(0x02, spi.Transmit(0x22), "next selection does not resume previous partial data");
                Equal(0x1122, spi.ReadDoubleWord(Data), "next selection receives only its own bytes");
                spi.FinishTransmission();

                Write(Status, uint.MaxValue);
                Write(Configuration, mode3 | 11); // Two 12-bit frames span three octets on the wire.
                Write(Data, 0xa95);
                Write(Data, 0xc37);
                Equal(0xa9, spi.Transmit(0xb5), "octet peer shifts the first eight bits of a partial frame");
                Equal(fifoSize, spi.ReadDoubleWord(ReceiveFifo), "eight bits are insufficient to publish a 12-bit word");
                Equal(0x5c, spi.Transmit(0x34), "one wire octet finishes the first frame and begins the next");
                Equal(0xb53, spi.ReadDoubleWord(Data), "first 12-bit frame ends partway through the octet");
                Write(Status, frameComplete);
                Equal(0x37, spi.Transmit(0xf1), "third octet finishes the second TX word");
                Equal(0x4f1, spi.ReadDoubleWord(Data), "low bits of the preceding octet belong to the second RX frame");
                Equal(frameComplete, spi.ReadDoubleWord(Status) & frameComplete, "second 12-bit frame completes independently");
                spi.FinishTransmission();
                CheckStartOfFrame();
            }

            private void CheckStartOfFrame()
            {
                const uint mode3EightBits = 0xc0000007, maskReceive = 1u << 19;
                bus.WriteDoubleWord(ClockControl, ClockReset);
                bus.WriteDoubleWord(ClockControl, ClockEnabled);
                Write(Configuration, mode3EightBits);
                Write(Control, 1);
                Receive(0xa1, 0xa2);
                spi.FinishTransmission();
                Receive(0xb1);
                spi.FinishTransmission();
                Equal(StartOfFrame, spi.ReadDoubleWord(Status) & StartOfFrame, "SOF describes the oldest queued word across PCS changes");

                Write(Status, StartOfFrame);
                Equal(StartOfFrame, spi.ReadDoubleWord(Status) & StartOfFrame, "status acknowledgement leaves the queued SOF marker intact");
                bus.WriteDoubleWord(ClockControl, ClockGated);
                Equal(StartOfFrame, spi.ReadDoubleWord(Status) & StartOfFrame, "clock gate preserves the oldest queued SOF marker");
                bus.WriteDoubleWord(ClockControl, ClockEnabled);
                Equal(0xa1, spi.ReadDoubleWord(Data), "read consumes the first word of the first selection");
                Equal(0, spi.ReadDoubleWord(Status) & StartOfFrame, "later data under the first PCS has no SOF marker");
                Equal(0xa2, spi.ReadDoubleWord(Data), "read consumes the second word of the first selection");
                Equal(StartOfFrame, spi.ReadDoubleWord(Status) & StartOfFrame, "the first word of the second selection now provides SOF");
                Equal(0xb1, spi.ReadDoubleWord(Data), "read consumes the first word of the second selection");
                Equal(0, spi.ReadDoubleWord(Status) & StartOfFrame, "empty RX FIFO clears SOF");

                Write(Configuration, mode3EightBits | maskReceive);
                Receive(0xc1);
                Equal(0, spi.ReadDoubleWord(Status) & StartOfFrame, "masked reception leaves SOF clear");
                spi.FinishTransmission();
            }

            private void SetUpMatch(uint mode, uint first = 0x43, uint second = 0x65, bool receiveOnly = false,
                uint configuration = 0xc0000007)
            {
                bus.WriteDoubleWord(ClockControl, ClockReset);
                bus.WriteDoubleWord(ClockControl, ClockEnabled);
                Write(Configuration, configuration);
                Write(Match0, first);
                Write(Match1, second);
                Write(Interrupts, MatchFlag);
                Write(Control, (mode << 16) | (receiveOnly ? 0x10000080u : 0) | 1);
            }

            private void Receive(params byte[] values)
            {
                foreach(var value in values)
                {
                    spi.Transmit(value);
                }
            }

            private void Write(long offset, uint value) => bus.WriteDoubleWord((ulong)(SpiBase + offset), value);

            private bool Matched => (spi.ReadDoubleWord(Status) & MatchFlag) != 0;
            private uint DmaRequests => dma.ReadDoubleWord(0x1c);

            private const uint StartOfFrame = 1u << 16;

            private readonly IBusController bus;
            private readonly YuntuSPI spi;
            private readonly YuntuDMA dma;

            private const long ClockControl = 0x4007d0b8;
            private const long DmaMux = 0x40008040;
            private const long SpiBase = 0x4002e000;
            private const long Control = 0x00;
            private const long Configuration = 0x04;
            private const long Status = 0x0c;
            private const long Interrupts = 0x10;
            private const long Match0 = 0x14;
            private const long Match1 = 0x18;
            private const long TransmitFifo = 0x1c;
            private const long ReceiveFifo = 0x20;
            private const long Data = 0x24;
            private const uint ClockEnabled = 0x201;
            private const uint ClockGated = 0x200;
            private const uint ClockReset = 0x203;
            private const uint ReceiveEmpty = 0x20000;
            private const byte MatchFlag = 0x80;
        }

        private static void Equal(uint expected, uint actual, string description)
            => Expect(expected == actual, $"{description}, expected 0x{expected:x}, got 0x{actual:x}");

        private static void Expect(bool condition, string description)
        {
            if(!condition)
            {
                throw new RecoverableException(description);
            }
        }
    }
}
