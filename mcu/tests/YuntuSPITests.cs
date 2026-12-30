using System;
using System.Collections.Generic;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Peripherals.SPI;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuSPITests
    {
        public static void CheckYuntuSPI4GuestReceiveOverflowIRQTiming(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint vectors = 0x20000000, entry = 0x20000100;
            const uint receiveOverflow = 1u << 6, maskTransmit = 1u << 18;
            const int instructionsBeforeStore = 42;
            const ulong expectedDelay = instructionsBeforeStore * 100; // CPU at 10 MIPS.
            var bus = machine.SystemBus;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            var spi = (YuntuSPI)machine["sysbus.spi4"];
            var instance = Instances[4];
            var ipc = IPCBase + 4 * (ulong)instance.ClockIndex;
            var irqRegister = NvicSetPending + 4 * (ulong)(instance.IRQ / 32);
            var irqMask = 1u << (instance.IRQ % 32);

            cpu.IsHalted = true;
            bus.WriteDoubleWord(ipc, ClockRunning | SoftwareReset);
            bus.WriteDoubleWord(ipc, ClockRunning);
            bus.WriteDoubleWord(instance.BaseAddress + Control, 1);
            bus.WriteDoubleWord(instance.BaseAddress + TxConfig, Mode3EightBits | maskTransmit);
            for(byte octet = 0; octet < 5; octet++)
            {
                spi.Transmit(octet);
            }
            spi.FinishTransmission();
            Equal(receiveOverflow, bus.ReadDoubleWord(instance.BaseAddress + Status) & receiveOverflow,
                "the fifth octet latches RXOVIF while RXOVIE is masked");
            Equal(0, bus.ReadDoubleWord(irqRegister) & irqMask, "the masked overflow does not pend an interrupt");

            // The ME0 SDK reads and updates INTE when enabling fault interrupts.
            cpu.AssembleBlock(entry, $@"
cpsid i
movw r0, #{instance.BaseAddress & 0xffff}
movt r0, #{instance.BaseAddress >> 16}
ldr r1, [r0, #{InterruptEnable}]
movs r2, #{receiveOverflow}
orrs r1, r2
.rept {instructionsBeforeStore - 6}
nop
.endr
str r1, [r0, #{InterruptEnable}]
wfi
b .");
            bus.WriteDoubleWord(vectors, 0x20003000);
            bus.WriteDoubleWord(vectors + 4, entry | 1);
            cpu.VectorTableOffset = vectors;
            cpu.PerformanceInMips = 10;

            ulong? started = null, asserted = null;
            cpu.AddHook(entry, RecordEntry);
            spi.IRQ.AddStateChangedHook(RecordIRQ);
            try
            {
                cpu.IsHalted = false;
                RunFor(20_000);
            }
            finally
            {
                cpu.IsHalted = true;
                spi.IRQ.RemoveStateChangedHook(RecordIRQ);
                cpu.RemoveHook(entry, RecordEntry);
            }

            var delay = asserted - started;
            if(delay != expectedDelay)
            {
                throw new RecoverableException($"SPI4 RXOVIE asserts the pending overflow IRQ at the guest store: expected {expectedDelay} ns, got {delay} ns");
            }
            Equal(irqMask, bus.ReadDoubleWord(irqRegister) & irqMask, "RXOVIE pends the SPI4 NVIC line");
            bus.WriteDoubleWord(instance.BaseAddress + Status, receiveOverflow);
            Equal(0, spi.IRQ.IsSet ? 1u : 0u, "clearing RXOVIF releases the SPI4 IRQ");
            Console.WriteLine("SPI4 RX overflow IRQ follows the guest INTE write");
            Environment.ExitCode = 0;

            void RecordEntry(ICpuSupportingGdb _, ulong __)
            {
                cpu.SyncTime();
                started ??= machine.ClockSource.CurrentValue.Ticks;
            }

            void RecordIRQ(bool level)
            {
                if(level) asserted ??= machine.ClockSource.CurrentValue.Ticks;
            }
        }

        public static void CheckYuntuSPI4GuestRxDMAWatermark(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint vectors = 0x20000000, entry = 0x20000100, observations = 0x20001000, destination = observations + 8;
            const ulong dmaControl = 0x40008000, systemClock = 0x4007c000;
            const int rxChannel = 9;
            const ulong descriptor = dmaControl + 0x400 + rxChannel * 0x20;
            const uint rx = 1u << rxChannel, disableRequest = 1u << 3, bandwidthFourCycles = 2u << 4;
            const uint slaveWithRxDMA = 0x10000001, maskTransmit = 1u << 18, initialWatermark = 1;
            const byte payload = 0x96, canary = 0x5a;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var spi = (YuntuSPI)machine["sysbus.spi4"];
            var sram = (IBusPeripheral)machine["sysbus.sram"];
            var instance = Instances[4];
            var ipc = IPCBase + 4 * (ulong)instance.ClockIndex;

            bus.WriteDoubleWord(systemClock, 3); // 12 MHz SIRC.
            bus.WriteDoubleWord(systemClock + 4, 0x000b0300); // DMA CORE_CLK at 1 MHz.
            bus.WriteDoubleWord(IPCBase + 8 * 4, 1);
            bus.WriteDoubleWord(ipc, ClockRunning | SoftwareReset);
            bus.WriteDoubleWord(ipc, ClockRunning);
            bus.WriteDoubleWord(instance.BaseAddress + RxFifo, initialWatermark);
            bus.WriteDoubleWord(instance.BaseAddress + Control, slaveWithRxDMA);
            bus.WriteDoubleWord(instance.BaseAddress + TxConfig, Mode3EightBits | maskTransmit);
            spi.Transmit(payload);
            spi.FinishTransmission();
            Equal(FifoSize | (1u << 8) | initialWatermark, bus.ReadDoubleWord(instance.BaseAddress + RxFifo),
                "SPI4 queues one receive word at the initial watermark");
            Equal(0, bus.ReadDoubleWord(instance.BaseAddress + Status) & ReceiveReady, "RXIF excludes equality at the watermark");

            bus.WriteByte(destination, canary);
            SetDMADescriptor(bus, descriptor, instance.BaseAddress + Data, 0, destination, 0, 1,
                disableRequest | bandwidthFourCycles);
            bus.WriteByte(DmaMux + rxChannel, instance.RxRequest);
            bus.WriteDoubleWord(dmaControl + 0x18, rx);
            Equal(0, bus.ReadDoubleWord(DmaRequests) & rx, "SPI4 RX DMA waits while the count equals the watermark");

            bus.WriteDoubleWord(vectors, 0x20003000);
            bus.WriteDoubleWord(vectors + 4, entry | 1);
            bus.WriteDoubleWord(observations, uint.MaxValue);
            bus.WriteDoubleWord(observations + 4, uint.MaxValue);
            cpu.VectorTableOffset = vectors;
            cpu.PerformanceInMips = 100;
            cpu.AssembleBlock(entry, $@"
cpsid i
ldr r0, ={instance.BaseAddress}
ldr r1, ={observations}
ldr r2, [r0, #{RxFifo}]
ldr r3, ={initialWatermark}
bics r2, r3
.rept 230
nop
.endr
str r2, [r0, #{RxFifo}]
.rept 300
nop
.endr
ldrb r4, [r1, #8]
str r4, [r1]
.rept 200
nop
.endr
ldrb r4, [r1, #8]
str r4, [r1, #4]
b .
");
            ulong? start = null;
            var reads = new List<(byte Value, ulong Time)>();
            var writes = new List<(byte Value, ulong Time)>();
            void RecordEntry(ICpuSupportingGdb _, ulong address)
            {
                cpu.SyncTime();
                start = machine.ClockSource.CurrentValue.Ticks;
            }
            byte RecordRead(byte value, long offset)
            {
                if(offset == (long)Data)
                {
                    reads.Add((value, machine.ClockSource.CurrentValue.Ticks));
                }
                return value;
            }
            byte RecordWrite(byte value, long offset)
            {
                if(offset == destination - 0x1fff0000L)
                {
                    writes.Add((value, machine.ClockSource.CurrentValue.Ticks));
                }
                return value;
            }

            bus.SetHookAfterPeripheralRead<byte>(spi, RecordRead);
            bus.SetHookBeforePeripheralWrite<byte>(sram, RecordWrite);
            cpu.AddHook(entry, RecordEntry);
            cpu.IsHalted = false;
            try
            {
                RunFor(20_000);
            }
            finally
            {
                cpu.IsHalted = true;
                cpu.RemoveHook(entry, RecordEntry);
                bus.SetHookAfterPeripheralRead<byte>(spi, null);
                bus.SetHookBeforePeripheralWrite<byte>(sram, null);
            }

            Equal(1, (uint)reads.Count, "SPI4 provides exactly one DMA source read");
            var readDelay = reads[0].Time - start;
            if(readDelay is not (>= 2_360 and <= 2_370))
            {
                throw new RecoverableException($"SPI4 RX DMA reads at the guest RXFIFO.WATER store after 236 instructions, got {readDelay} ns from entry");
            }
            Equal(payload, reads[0].Value, "DMA reads the queued receive byte");
            Equal(1, (uint)writes.Count, "DMA writes one byte to the destination");
            Equal(payload, writes[0].Value, "DMA writes the received byte");
            if(writes[0].Time - reads[0].Time != 4_000)
            {
                throw new RecoverableException($"SPI4 RX DMA writes four core cycles after the read, got {writes[0].Time - reads[0].Time} ns");
            }
            Equal(canary, bus.ReadDoubleWord(observations), "the CPU sees the unchanged destination before the bandwidth deadline");
            Equal(payload, bus.ReadDoubleWord(observations + 4), "the CPU sees the received byte after the bandwidth deadline");
            Equal(FifoSize, bus.ReadDoubleWord(instance.BaseAddress + RxFifo), "DMA drains the RX FIFO with the new watermark");
            Equal(rx, bus.ReadDoubleWord(dmaControl + 0x24), "the SPI4 RX descriptor completes");
            Equal(0, bus.ReadDoubleWord(dmaControl + 0x18), "the SPI4 RX descriptor applies DREQ");
            Console.WriteLine("SPI4 RX DMA starts at the guest RXFIFO.WATER write");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuSPI4GuestTxDMAEnable(this IMachine machine)
            => CheckYuntuSPI4GuestTxDMAAdmission(machine, byWatermark: false);

        public static void CheckYuntuSPI4GuestTxDMAWatermark(this IMachine machine)
            => CheckYuntuSPI4GuestTxDMAAdmission(machine, byWatermark: true);

        private static void CheckYuntuSPI4GuestTxDMAAdmission(IMachine machine, bool byWatermark)
        {
            Environment.ExitCode = 1;
            const uint vectors = 0x20000000, entry = 0x20000100, observations = 0x20001000;
            const ulong dmaControl = 0x40008000, systemClock = 0x4007c000, source = 0x50000200;
            const int txChannel = 9;
            const ulong descriptor = dmaControl + 0x400 + txChannel * 0x20;
            const uint tx = 1u << txChannel, disableRequest = 1u << 3, bandwidthFourCycles = 2u << 4;
            const uint slaveWithRxDMA = 0x10000001, txDMAEnable = 1u << 29, fifoCount = 0xfu << 8;
            const uint txInterruptFlag = 1u << 1, initialWatermark = 2, raisedWatermark = 3;
            const byte payload = 0x96;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var spi = (YuntuSPI)machine["sysbus.spi4"];
            var instance = Instances[4];
            var ipc = IPCBase + 4 * (ulong)instance.ClockIndex;
            var register = byWatermark ? "TXFIFO.WATER" : "CTRL";
            var registerOffset = byWatermark ? TxFifo : Control;
            var admissionBit = byWatermark ? raisedWatermark ^ initialWatermark : txDMAEnable;
            var initialCount = byWatermark ? initialWatermark : 0;
            var expectedWatermark = byWatermark ? raisedWatermark : 0;
            var readTimes = new List<ulong>();
            var writes = new List<(byte Value, ulong Time)>();
            ulong? start = null;
            bus.Register(new DMAByteSource(() =>
            {
                readTimes.Add(machine.ClockSource.CurrentValue.Ticks);
                return payload;
            }), new BusRangeRegistration(source, 1));

            bus.WriteDoubleWord(systemClock, 3); // 12 MHz SIRC.
            bus.WriteDoubleWord(systemClock + 4, 0x000b0300); // DMA CORE_CLK at 1 MHz.
            bus.WriteDoubleWord(IPCBase + 8 * 4, 1);
            bus.WriteDoubleWord(ipc, ClockRunning | SoftwareReset);
            bus.WriteDoubleWord(ipc, ClockRunning);
            bus.WriteDoubleWord(instance.BaseAddress + Control, slaveWithRxDMA);
            bus.WriteDoubleWord(instance.BaseAddress + TxConfig, Mode3EightBits);
            if(byWatermark)
            {
                bus.WriteDoubleWord(instance.BaseAddress + TxFifo, initialWatermark);
                bus.WriteDoubleWord(instance.BaseAddress + Data, 0x43);
                bus.WriteDoubleWord(instance.BaseAddress + Data, 0x65);
                bus.WriteDoubleWord(instance.BaseAddress + Control, slaveWithRxDMA | txDMAEnable);
                // TXIF includes equality, while TXDMA requires a count below the watermark or an empty FIFO.
                Equal(txInterruptFlag, bus.ReadDoubleWord(instance.BaseAddress + Status) & txInterruptFlag,
                    "SPI4 TXIF is high at equality before the guest raises the TX DMA watermark");
            }
            SetDMADescriptor(bus, descriptor, source, 0, instance.BaseAddress + Data, 0, 1,
                disableRequest | bandwidthFourCycles);
            bus.WriteByte(DmaMux + txChannel, instance.TxRequest);
            bus.WriteDoubleWord(dmaControl + 0x18, tx);
            Equal(0, bus.ReadDoubleWord(DmaRequests) & tx, $"SPI4 TX DMA has no request before the guest writes {register}");
            Equal(initialCount << 8, bus.ReadDoubleWord(instance.BaseAddress + TxFifo) & fifoCount,
                "SPI4 starts with the expected TX FIFO occupancy");
            Equal(0, (uint)readTimes.Count, "arming the DMA does not read the source before SPI4 requests it");

            bus.WriteDoubleWord(vectors, 0x20003000);
            bus.WriteDoubleWord(vectors + 4, entry | 1);
            bus.WriteDoubleWord(observations, uint.MaxValue);
            bus.WriteDoubleWord(observations + 4, uint.MaxValue);
            cpu.VectorTableOffset = vectors;
            cpu.PerformanceInMips = 100;
            // Use the same read/modify/write form as the ME0 SDK for CTRL and TXFIFO.WATER.
            cpu.AssembleBlock(entry, $@"
cpsid i
ldr r0, ={instance.BaseAddress}
ldr r1, ={observations}
ldr r2, [r0, #{registerOffset}]
ldr r3, ={admissionBit}
orrs r2, r3
.rept 230
nop
.endr
str r2, [r0, #{registerOffset}]
.rept 300
nop
.endr
ldr r4, [r0, #{TxFifo}]
str r4, [r1]
.rept 200
nop
.endr
ldr r4, [r0, #{TxFifo}]
str r4, [r1, #4]
b .
");
            void RecordEntry(ICpuSupportingGdb _, ulong address)
            {
                cpu.SyncTime();
                start = machine.ClockSource.CurrentValue.Ticks;
            }
            byte RecordWrite(byte value, long offset)
            {
                if(offset == (long)Data)
                {
                    writes.Add((value, machine.ClockSource.CurrentValue.Ticks));
                }
                return value;
            }
            bus.SetHookBeforePeripheralWrite<byte>(spi, RecordWrite);
            cpu.AddHook(entry, RecordEntry);
            cpu.IsHalted = false;
            try
            {
                RunFor(20_000);
            }
            finally
            {
                cpu.IsHalted = true;
                cpu.RemoveHook(entry, RecordEntry);
                bus.SetHookBeforePeripheralWrite<byte>(spi, null);
            }

            Equal(1, (uint)readTimes.Count, "SPI4 requests exactly one DMA source read");
            var readDelay = readTimes[0] - start;
            if(readDelay is not (>= 2_360 and <= 2_370))
            {
                throw new RecoverableException($"SPI4 TX DMA reads at the guest {register} store after 236 instructions, got {readDelay} ns from entry");
            }
            Equal(1, (uint)writes.Count, "DMA writes one byte to SPI4.DATA");
            Equal(payload, writes[0].Value, "DMA writes the source byte to SPI4.DATA");
            if(writes[0].Time - readTimes[0] != 4_000)
            {
                throw new RecoverableException($"SPI4 TX FIFO write occurs four DMA core cycles after the read, got {writes[0].Time - readTimes[0]} ns");
            }
            Equal(FifoSize | (initialCount << 8) | expectedWatermark, bus.ReadDoubleWord(observations),
                "the guest sees the original FIFO occupancy before the bandwidth deadline");
            Equal(FifoSize | ((initialCount + 1) << 8) | expectedWatermark, bus.ReadDoubleWord(observations + 4),
                "the guest sees the queued byte after the bandwidth deadline");
            Equal(tx, bus.ReadDoubleWord(dmaControl + 0x24), "the SPI4 TX descriptor completes");
            Equal(0, bus.ReadDoubleWord(dmaControl + 0x18), "the SPI4 TX descriptor applies DREQ");
            Console.WriteLine($"SPI4 TX DMA starts at the guest {register} write");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuSPI4GuestGateFault(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint vectors = 0x20000000, entry = 0x20001000, handler = 0x20001100, results = 0x20002000;
            const uint match = 0x4002e014, faultStatus = 0xe000ed28;
            const uint original = 0x39, replacement = 0xa5;
            const ulong ipc = IPCBase + 4 * 46;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            bus.WriteDoubleWord(ipc, 1);
            bus.WriteDoubleWord(match, original);
            bus.WriteDoubleWord(ipc, 0);
            Equal(0, bus.ReadDoubleWord(ipc), "IPC46 starts closed");
            bus.WriteDoubleWord(vectors, 0x20003000);
            bus.WriteDoubleWord(vectors + 4, entry | 1);
            bus.WriteDoubleWord(vectors + 12, handler | 1);
            bus.WriteDoubleWord(results, 0);
            cpu.AssembleBlock(entry, $@"
ldr r0, ={match}
movs r1, #{replacement}
str.n r1, [r0]
ldr r2, ={results}
ldr r3, ={ipc}
movs r1, #1
str r1, [r3]
ldr r1, [r0]
str r1, [r2, #12]
movs r1, #{replacement}
str r1, [r0]
ldr r1, [r0]
str r1, [r2, #16]
wfi
b .");
            cpu.AssembleBlock(handler, $@"
ldr r0, ={results}
mrs r1, ipsr
str r1, [r0]
ldr r2, ={faultStatus}
ldr r1, [r2]
str r1, [r0, #4]
ldr r1, [r2, #16]
str r1, [r0, #8]
ldr r1, [sp, #24]
adds r1, #2
str r1, [sp, #24]
bx lr");
            cpu.VectorTableOffset = vectors;
            cpu.PerformanceInMips = 10;
            cpu.IsHalted = false;
            RunFor(1_000_000);

            Equal(3, bus.ReadDoubleWord(results), "a store to SPI4.MATCH0 with IPC46 closed raises HardFault");
            Equal(0x8200, bus.ReadDoubleWord(results + 4) & 0xff00, "the BusFault is precise and records its address");
            Equal(match, bus.ReadDoubleWord(results + 8), "BFAR identifies SPI4.MATCH0");
            Equal(original, bus.ReadDoubleWord(results + 12), "the faulting store leaves SPI4.MATCH0 unchanged");
            Equal(1, bus.ReadDoubleWord(ipc), "only the SPI4 bus clock is enabled");
            Equal(replacement, bus.ReadDoubleWord(results + 16), "the store succeeds with only the SPI4 bus clock");

            Console.WriteLine("SPI4 guest register access requires the IPC46 bus clock");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuSPI0MasterPads(this IMachine machine)
        {
            Environment.ExitCode = 1;
            CheckMasterPads(machine, machine.SystemBus);
            Console.WriteLine("SPI0 mode 0 master shifts through the muxed pads");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuSPI0GuestMasterStart(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint vectors = 0x20000000, entry = 0x20000100;
            const uint frame = (1u << 27) | 7, receiveOnly = 1u << 18;
            const uint frameComplete = 8, transferComplete = 16, busy = 1u << 18;
            const uint statusMask = busy | frameComplete | transferComplete | ReceiveReady;
            const uint pcsMask = 1, clockMask = 1u << 2;
            var bus = machine.SystemBus;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            var port = (YuntuGPIO)machine["sysbus.gpiob"];
            var controller = (YuntuSPI)machine["sysbus.spi0"];
            foreach(var split in new[] { true, false })
            {
                TryStart(Data, 0x96, split);
                TryStart(TxConfig, frame | receiveOnly, split);
            }
            Console.WriteLine("SPI0 guest status reads follow the last SCK edge and PCS release");
            Environment.ExitCode = 0;

            void TryStart(ulong register, uint value, bool split)
            {
                cpu.Reset();
                cpu.IsHalted = true;
                foreach(var pin in new[] { 0, 1, 2, 3 })
                {
                    SelectPad(bus, PinControlB, pin, 3);
                }
                port.OnGPIO(3, true);
                var spi = ConfigureMasterForPinCheck(bus, 0, 0x05020204);
                if(register == Data)
                {
                    bus.WriteDoubleWord(spi + TxConfig, frame);
                }
                Equal(1, port.IsDrivingHigh(0) ? 1u : 0u, "PCS0 idles high before the store");

                var boundary = split ? "b.n start_master" : "nop";
                bus.WriteDoubleWord(vectors, 0x20003000);
                bus.WriteDoubleWord(vectors + 4, entry | 1);
                cpu.VectorTableOffset = vectors;
                cpu.PerformanceInMips = 10;
                // At 1 MHz the last falling edge is 8 us after the store, then PCS holds for 1 us.
                cpu.AssembleBlock(entry, $@"
cpsid i
movw r0, #{spi & 0xffff}
movt r0, #{spi >> 16}
movw r1, #{value & 0xffff}
movt r1, #{value >> 16}
.rept 35
nop
.endr
{boundary}
start_master:
str.n r1, [r0, #{register}]
.rept 78
nop
.endr
ldr.n r2, [r0, #{Status}]
nop
ldr.n r3, [r0, #{Status}]
.rept 9
nop
.endr
ldr.n r4, [r0, #{Status}]
wfi
b .");

                ulong? entryTime = null, pcsTime = null, firstClock = null;
                var reads = new List<ulong>();
                cpu.AddHook(entry, RecordEntry);
                port.OutputsChanged += RecordPads;
                bus.SetHookAfterPeripheralRead<uint>(controller, RecordStatus);
                try
                {
                    cpu.IsHalted = false;
                    RunFor(20_000);
                    var operation = register == TxConfig ? "TXCFG.MSKTX" : "DATA";
                    if(pcsTime - entryTime != 4100 || firstClock - pcsTime != 500)
                    {
                        throw new RecoverableException($"SPI0 PCS at guest {operation} expects 4100 ns and SCK 500 ns later, " +
                            $"observed PCS={pcsTime - entryTime} ns, SCK offset={firstClock - pcsTime} ns, split={split}");
                    }
                    if(reads.Count != 3 || reads[0] != 12_000 || reads[1] != 12_200 || reads[2] != 13_200)
                    {
                        throw new RecoverableException($"SPI0 {operation} status loads at 12000, 12200 and 13200 ns, got {string.Join(", ", reads)}, split={split}");
                    }
                    Equal(busy, (uint)cpu.GetRegister(2).RawValue & statusMask, "the final SCK high phase still has an empty RX FIFO");
                    Equal(busy | frameComplete | ReceiveReady, (uint)cpu.GetRegister(3).RawValue & statusMask,
                        "the falling edge publishes RXIF and FCIF while PCS remains asserted");
                    Equal(frameComplete | transferComplete | ReceiveReady, (uint)cpu.GetRegister(4).RawValue & statusMask,
                        "PCS release sets TCIF and clears BUSY without consuming the received byte");
                    Equal(0xff, bus.ReadDoubleWord(spi + Data), "the guest transfer captures the eight SIN bits");
                }
                finally
                {
                    cpu.IsHalted = true;
                    bus.SetHookAfterPeripheralRead<uint>(controller, null);
                    port.OutputsChanged -= RecordPads;
                    cpu.RemoveHook(entry, RecordEntry);
                    port.ReleaseExternalInput(3);
                }

                void RecordEntry(ICpuSupportingGdb _, ulong __)
                {
                    cpu.SyncTime();
                    entryTime ??= machine.ClockSource.CurrentValue.Ticks;
                }

                uint RecordStatus(uint value, long offset)
                {
                    if(offset == (long)Status && entryTime.HasValue && bus.TryGetTransactionInitiator(out var initiator)
                        && ReferenceEquals(initiator, cpu))
                    {
                        reads.Add(machine.ClockSource.CurrentValue.Ticks - entryTime.Value);
                    }
                    return value;
                }

                void RecordPads(uint levels)
                {
                    var now = machine.ClockSource.CurrentValue.Ticks;
                    if((levels & pcsMask) == 0) pcsTime ??= now;
                    if((levels & clockMask) != 0) firstClock ??= now;
                }
            }
        }

        public static void CheckYuntuSPI0GuestReceiveResume(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint vectors = 0x20000000, observation = 0x20000300;
            const uint clockMask = 1u << 2, fifoFull = FifoSize | (4u << 8), frameDone = 8 | 16;
            var bus = machine.SystemBus;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            var port = (YuntuGPIO)machine["sysbus.gpiob"];

            RunTrial(split: true, readAtPageEnd: false);
            RunTrial(split: false, readAtPageEnd: false);
            RunTrial(split: false, readAtPageEnd: true);
            if(cpu.GetRuntimeCapabilities().Contains(" architectural_debug_halt=1", StringComparison.Ordinal))
            {
                RunDebuggerSteps(architectural: true);
            }
            RunDebuggerSteps(architectural: false);
            RunDMAWithoutClockFeedback(split: true);
            RunDMAWithoutClockFeedback(split: false);
            Console.WriteLine("SPI0 master resumes after the guest DATA read frees an RX slot");
            Environment.ExitCode = 0;

            void RunTrial(bool split, bool readAtPageEnd)
            {
                // The 90-byte prefix places the narrow LDR at 0x20000ffe.
                var entry = readAtPageEnd ? 0x20000fa4u : 0x20000100u;
                var spi = PrepareStalledMaster();

                var address = spi + Data;
                var boundary = split ? "b.n read_data" : "nop";
                var resultBoundary = split ? "b.n write_result" : "nop";
                bus.WriteDoubleWord(vectors, 0x20003000);
                bus.WriteDoubleWord(vectors + 4, entry | 1);
                bus.WriteDoubleWord(observation, 0);
                cpu.VectorTableOffset = vectors;
                cpu.PerformanceInMips = 10;
                cpu.AssembleBlock(entry, $@"
cpsid i
movw r0, #{address & 0xffff}
movt r0, #{address >> 16}
movw r1, #{observation & 0xffff}
movt r1, #{observation >> 16}
.rept 35
nop
.endr
{boundary}
read_data:
ldr.n r2, [r0]
{resultBoundary}
write_result:
.rept 7
nop
.endr
str r2, [r1]
wfi
b .");

                ulong? entryTime = null, firstClock = null;
                uint? resultAtFirstClock = null;
                cpu.AddHook(entry, RecordEntry);
                port.OutputsChanged += RecordPads;
                try
                {
                    cpu.IsHalted = false;
                    RunFor(20_000);
                    var firstEdge = firstClock - entryTime;
                    if(firstEdge != 4600)
                    {
                        throw new RecoverableException($"SPI0 resumes SCK 500 ns after the guest DATA read, expected 4600 ns after entry, got {firstEdge} ns, split={split}, readAtPageEnd={readAtPageEnd}");
                    }
                    Equal(0, resultAtFirstClock ?? uint.MaxValue, $"the awakened SCK edge precedes the guest result store, split={split}, readAtPageEnd={readAtPageEnd}");
                    Equal(uint.MaxValue, bus.ReadDoubleWord(observation), "the guest reads the oldest complete RX word");
                    Equal(fifoFull, bus.ReadDoubleWord(spi + RxFifo), "the resumed octet refills the RX FIFO");
                    Equal(frameDone, bus.ReadDoubleWord(spi + Status) & frameDone, "the last octet completes the frame and releases PCS");
                    for(var word = 0; word < 3; word++)
                    {
                        Equal(uint.MaxValue, bus.ReadDoubleWord(spi + Data), "the queued RX words keep their order");
                    }
                    Equal(0, bus.ReadDoubleWord(spi + Data), "the resumed octet samples the new SIN level");
                    Equal(FifoSize, bus.ReadDoubleWord(spi + RxFifo), "the resumed octet enters RX FIFO exactly once");
                }
                finally
                {
                    cpu.IsHalted = true;
                    port.OutputsChanged -= RecordPads;
                    cpu.RemoveHook(entry, RecordEntry);
                    port.ReleaseExternalInput(3);
                }

                void RecordEntry(ICpuSupportingGdb _, ulong __)
                {
                    cpu.SyncTime();
                    entryTime ??= machine.ClockSource.CurrentValue.Ticks;
                }

                void RecordPads(uint levels)
                {
                    if((levels & clockMask) != 0 && !firstClock.HasValue)
                    {
                        firstClock = machine.ClockSource.CurrentValue.Ticks;
                        resultAtFirstClock = bus.ReadDoubleWord(observation);
                    }
                }
            }
            void RunDMAWithoutClockFeedback(bool split)
            {
                const uint entry = 0x20000100, source = observation + 4, dmaWord = 0x89;
                const uint masterWithTxDMA = 5 | (1u << 29), bandwidthFourCycles = 2u << 4, disableRequestOnDone = 1u << 3;
                const ulong scu = 0x4007c000, dmaBase = 0x40008000, requestEnable = dmaBase + 0x18, descriptor = dmaBase + 0x400;
                var previousClockSource = bus.ReadDoubleWord(scu);
                var previousDividers = bus.ReadDoubleWord(scu + 4);
                bus.WriteDoubleWord(scu, 3); // SIRC at 12 MHz.
                bus.WriteDoubleWord(scu + 4, 0x000b0300); // DMA CORE_CLK at 1 MHz.
                var spi = PrepareStalledMaster();
                var controller = (IBusPeripheral)machine["sysbus.spi0"];
                SelectPad(bus, PinControlB, 2, 0); // The pending shifter cannot receive SCK feedback.
                bus.WriteDoubleWord(spi + TxFifo, 1);
                bus.WriteDoubleWord(spi + Control, masterWithTxDMA);
                bus.WriteDoubleWord(IPCBase + 4 * 8, ClockRunning | SoftwareReset);
                bus.WriteDoubleWord(IPCBase + 4 * 8, ClockRunning);
                bus.WriteDoubleWord(source, dmaWord);
                SetDMADescriptor(bus, descriptor, source, 0, spi + Data, 0, 1,
                    bandwidthFourCycles | disableRequestOnDone, accessSizeShift: 2);
                bus.WriteByte(DmaMux, Instances[0].TxRequest);
                bus.WriteDoubleWord(requestEnable, 1);
                Equal(0, bus.ReadDoubleWord(DmaRequests) & 1, "TX DMA waits while the last queued word occupies the FIFO");

                var address = spi + Data;
                var boundary = split ? "b.n read_fifo" : "nop";
                var afterRead = split ? "b.n save_result" : "nop";
                bus.WriteDoubleWord(vectors, 0x20003000);
                bus.WriteDoubleWord(vectors + 4, entry | 1);
                bus.WriteDoubleWord(observation, 0);
                cpu.VectorTableOffset = vectors;
                cpu.PerformanceInMips = 10;
                cpu.AssembleBlock(entry, $@"
cpsid i
movw r0, #{address & 0xffff}
movt r0, #{address >> 16}
movw r1, #{observation & 0xffff}
movt r1, #{observation >> 16}
.rept 35
nop
.endr
{boundary}
read_fifo:
ldr.n r2, [r0]
{afterRead}
save_result:
.rept 50
nop
.endr
str r2, [r1]
wfi
b .");

                ulong? origin = null, dmaWrite = null;
                uint? observationAtDMAWrite = null;
                var writes = 0;
                cpu.AddHook(entry, RecordEntry);
                bus.SetHookBeforePeripheralWrite<uint>(controller, RecordDMAWrite);
                try
                {
                    cpu.IsHalted = false;
                    RunFor(20_000);
                    var elapsed = dmaWrite - origin;
                    if(elapsed != 8100)
                    {
                        throw new RecoverableException($"SPI TX DMA writes 4000 ns after the guest pop, expected 8100 ns from entry, got {elapsed}, split={split}");
                    }
                    Equal(1, (uint)writes, "the resumed TX request performs one DMA write");
                    Equal(0, observationAtDMAWrite ?? uint.MaxValue, $"the TX DMA write precedes the subsequent guest SRAM store, split={split}");
                    Equal(uint.MaxValue, bus.ReadDoubleWord(observation), "the CPU receives the oldest RX word");
                    Equal(FifoSize | (3u << 8), bus.ReadDoubleWord(spi + RxFifo), "unavailable SCK feedback prevents RX refill");
                    Equal(FifoSize | (1u << 8) | 1, bus.ReadDoubleWord(spi + TxFifo), "the pending shifter holds the old word and DMA supplies one queued word");
                }
                finally
                {
                    cpu.IsHalted = true;
                    bus.SetHookBeforePeripheralWrite<uint>(controller, null);
                    cpu.RemoveHook(entry, RecordEntry);
                    port.ReleaseExternalInput(3);
                    bus.WriteDoubleWord(scu, previousClockSource);
                    bus.WriteDoubleWord(scu + 4, previousDividers);
                }

                void RecordEntry(ICpuSupportingGdb _, ulong __)
                {
                    cpu.SyncTime();
                    origin ??= machine.ClockSource.CurrentValue.Ticks;
                }

                uint RecordDMAWrite(uint value, long offset)
                {
                    if(offset == (long)Data)
                    {
                        writes++;
                        dmaWrite ??= machine.ClockSource.CurrentValue.Ticks;
                        observationAtDMAWrite ??= bus.ReadDoubleWord(observation);
                    }
                    return value;
                }
            }

            void RunDebuggerSteps(bool architectural)
            {
                const uint entry = 0x20000100, load = 0x20000120, dhcsr = 0xe000edf0, dfsr = 0xe000ed30;
                const uint debugKey = 0xa05f0000, debugEnable = 1, haltRequest = 2, stepRequest = 4;
                const uint debugHalt = 1u << 17, haltedEvent = 1, debugStatus = debugHalt | haltRequest | stepRequest;
                var spi = PrepareStalledMaster();
                var address = spi + Data;
                bus.WriteDoubleWord(vectors, 0x20003000);
                bus.WriteDoubleWord(vectors + 4, entry | 1);
                bus.WriteDoubleWord(observation, 0);
                cpu.VectorTableOffset = vectors;
                cpu.PerformanceInMips = 10;
                cpu.AssembleBlock(entry, $@"
cpsid i
movw r0, #{address & 0xffff}
movt r0, #{address >> 16}
movw r1, #{observation & 0xffff}
movt r1, #{observation >> 16}
wait_for_step:
nop
b.n wait_for_step");
                cpu.AssembleBlock(load, "ldr.n r2, [r0]\nstr.n r2, [r1]\nb.n .");
                var emulation = EmulationManager.Instance.CurrentEmulation;
                var previousStepBlocking = emulation.SingleStepBlocking;
                cpu.IsHalted = false;
                try
                {
                    RunFor(4_000);
                    if(architectural)
                    {
                        bus.WriteDoubleWord(dhcsr, debugKey | debugEnable | haltRequest);
                        Equal(debugHalt, bus.ReadDoubleWord(dhcsr) & debugHalt, "the debugger halts before stepping the DATA load");
                        cpu.PC = load | 1;
                        bus.WriteDoubleWord(dfsr, haltedEvent);
                        bus.WriteDoubleWord(dhcsr, debugKey | debugEnable | stepRequest);
                        RunFor(1_000);
                        Equal(load + 2, (uint)cpu.PC.RawValue, "one debug step ends at the instruction following the DATA load");
                        Equal(debugStatus, bus.ReadDoubleWord(dhcsr) & debugStatus, "the completed load reenters Debug state");
                        Equal(haltedEvent, bus.ReadDoubleWord(dfsr), "the DATA load records a completed step");
                        Equal(uint.MaxValue, (uint)cpu.GetRegister(2).RawValue, "one step consumes and returns the oldest RX word");
                        Equal(0, bus.ReadDoubleWord(observation), "one step does not execute the following store");

                        bus.WriteDoubleWord(dhcsr, debugKey | debugEnable | stepRequest);
                        RunFor(15_000);
                        Equal(fifoFull, bus.ReadDoubleWord(spi + RxFifo), "the resumed octet replenishes exactly one RX entry");
                        Equal(frameDone, bus.ReadDoubleWord(spi + Status) & frameDone, "SCK completes the frame while the debugger is halted");
                    }
                    else
                    {
                        emulation.SingleStepBlocking = false;
                        cpu.PC = load | 1;
                        Equal(load + 4, (uint)cpu.Step(2), "the monitor finishes both requested steps after the DATA load reschedules SCK");
                        emulation.PauseAll();
                        cpu.IsHalted = true;
                    }
                    Equal(load + 4, (uint)cpu.PC.RawValue, "the debugger ends the second step after the SRAM store");
                    Equal(uint.MaxValue, bus.ReadDoubleWord(observation), "the store uses the value from the completed load");
                }
                finally
                {
                    cpu.IsHalted = true;
                    if(architectural)
                    {
                        bus.WriteDoubleWord(dhcsr, debugKey | debugEnable);
                    }
                    else
                    {
                        emulation.PauseAll();
                        cpu.ExecutionMode = ExecutionMode.Continuous;
                        emulation.SingleStepBlocking = previousStepBlocking;
                    }
                    port.ReleaseExternalInput(3);
                }
            }

            ulong PrepareStalledMaster()
            {
                cpu.Reset();
                cpu.IsHalted = true;
                foreach(var pin in new[] { 0, 1, 2, 3 })
                {
                    SelectPad(bus, PinControlB, pin, 3);
                }
                port.OnGPIO(3, true);
                var spi = ConfigureMasterForPinCheck(bus, 0, 0x05020204);
                bus.WriteDoubleWord(spi + TxConfig, (1u << 27) | 135);
                foreach(var word in new[] { 0x01020304u, 0x11121314u, 0x21222324u, 0x31323334u, 0x5cu })
                {
                    bus.WriteDoubleWord(spi + Data, word);
                }
                RunFor(138_000);
                Equal(fifoFull, bus.ReadDoubleWord(spi + RxFifo), "RX FIFO holds four words before the guest read");
                Equal(FifoSize | (1u << 8), bus.ReadDoubleWord(spi + TxFifo), "the last octet is still waiting in TX FIFO");
                Equal(0, port.IsDrivingHigh(0) || port.IsDrivingHigh(2) ? 1u : 0u, "PCS stays selected with SCK idle");
                port.OnGPIO(3, false);
                return spi;
            }
        }

        public static void CheckYuntuSPI0Mode3MasterPads(this IMachine machine)
        {
            Environment.ExitCode = 1;
            CheckMode3MasterPads(machine, machine.SystemBus);
            Console.WriteLine("SPI0 mode 3 master shifts LSB-first through swapped pads");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuSPI0DualMasterPads(this IMachine machine)
        {
            Environment.ExitCode = 1;
            CheckDualMasterPads(machine, machine.SystemBus);
            Console.WriteLine("SPI0 dual master transmits and receives through both data pads");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuSPI0QuadMasterPads(this IMachine machine)
        {
            Environment.ExitCode = 1;
            CheckQuadMasterPads(machine, machine.SystemBus);
            Console.WriteLine("SPI0 quad master shifts through all three bonded data pads");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuSPI0MasterPadRestart(this IMachine machine)
        {
            Environment.ExitCode = 1;
            CheckMasterPadRestart(machine, machine.SystemBus);
            Console.WriteLine("SPI0 master pad restart preserves the new word and setup delay");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuSPIAlternatePads(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint pcs = 1, sck = 1u << 2, frame8 = (1u << 27) | 7;
            var bus = machine.SystemBus;
            var portB = (YuntuGPIO)machine["sysbus.gpiob"];
            var ipc = IPCBase + 4 * (ulong)Instances[0].ClockIndex;
            ((CortexM)machine["sysbus.cpu"]).IsHalted = true;
            SelectPad(bus, PinControlB, 0, 3);
            SelectPad(bus, PinControlB, 2, 3);
            CheckReset(onClock: false);
            CheckReset(onClock: true);
            Console.WriteLine("SPI0 reset during PCS0 and SCK edges releases all alternate pads");
            Environment.ExitCode = 0;

            void CheckReset(bool onClock)
            {
                var edge = onClock ? "SCK rising" : "PCS0 falling";
                var spi = ConfigureMasterForPinCheck(bus, 0, 0x05020204);
                bus.WriteDoubleWord(spi + TxConfig, frame8);
                CheckAlternates(released: false);
                Equal(pcs, bus.ReadDoubleWord(0x40011110) & (pcs | sck), "mode 0 idles with PCS0 high and SCK low");
                var reset = false;
                portB.OutputsChanged += ResetOnEdge;
                try
                {
                    bus.WriteDoubleWord(spi + Data, 0x96);
                    if(onClock)
                    {
                        RunFor(499);
                        Equal(0, reset ? 1u : 0u, "SCK waits for the full PCS setup interval");
                        RunFor(1);
                    }
                    Equal(1, reset ? 1u : 0u, $"SWREN was triggered by {edge}");
                }
                finally
                {
                    portB.OutputsChanged -= ResetOnEdge;
                }
                CheckAlternates(released: true);
                RunFor(10_000);
                CheckResetRegisters(bus, spi, $"SPI0 after reset on {edge}");

                void ResetOnEdge(uint levels)
                {
                    if(reset || (onClock ? (levels & sck) == 0 : (levels & pcs) != 0)) return;
                    reset = true;
                    bus.WriteDoubleWord(ipc, ClockRunning | SoftwareReset);
                    bus.WriteDoubleWord(ipc, ClockRunning);
                }
            }

            void CheckAlternates(bool released)
            {
                CheckPad(PinControlB, 0x40011110, 5, 4, true, "PB5 PCS0");
                CheckPad(PinControlD, 0x40011310, 15, 4, false, "PD15 SCK");
                CheckPad(PinControlE, 0x40011410, 0, 2, false, "PE0 SCK");

                void CheckPad(ulong mux, ulong input, int pin, uint function, bool idleHigh, string name)
                {
                    const uint pullDown = 2, pullUp = 3;
                    var register = mux + 4 * (ulong)pin;
                    var bit = 1u << pin;
                    bus.WriteDoubleWord(register, (function << 8) | pullDown);
                    Equal(!released && idleHigh ? bit : 0, bus.ReadDoubleWord(input) & bit, $"{name} with pull-down, released={released}");
                    bus.WriteDoubleWord(register, (function << 8) | pullUp);
                    Equal(released || idleHigh ? bit : 0, bus.ReadDoubleWord(input) & bit, $"{name} with pull-up, released={released}");
                    // Leave only the primary route selected when the master starts shifting.
                    bus.WriteDoubleWord(register, 0);
                }
            }
        }

        public static void CheckYuntuSPIPolarity(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint pcs = 1, sout = 1u << 1, sck = 1u << 2;
            const uint mode2 = 1u << 31, frame8 = (1u << 27) | 7;
            var bus = machine.SystemBus;
            var port = (YuntuGPIO)machine["sysbus.gpiob"];
            ((CortexM)machine["sysbus.cpu"]).IsHalted = true;
            for(var pin = 0; pin <= 2; pin++) SelectPad(bus, PinControlB, pin, 3);
            var spi = ConfigureMasterForPinCheck(bus, 0, 0x05020204);
            var submitted = false;
            uint previous = pcs, samples = 0, payload = 0;
            var releases = new List<uint>();
            port.OutputsChanged += ObserveClock;
            try
            {
                bus.WriteDoubleWord(spi + TxConfig, mode2 | frame8);
                Equal(1, submitted ? 1u : 0u, "changing CPOL raises SCK while PCS0 is idle");
                Equal(FifoSize | (1u << 8), bus.ReadDoubleWord(spi + TxFifo), "the second word waits behind the first");
                RunFor(20_000);
                Equal(2, (uint)releases.Count, "each mode 2 frame releases PCS0 once");
                Equal(8, releases[0], "the first selection clocks one octet");
                Equal(16, releases[1], "the second selection clocks one more octet");
                Equal(0x1234, payload, "the falling SCK edges sample both words in order");
            }
            finally
            {
                port.OutputsChanged -= ObserveClock;
            }
            Console.WriteLine("SPI0 CPOL change preserves both words queued by the idle clock edge");
            Environment.ExitCode = 0;

            void ObserveClock(uint levels)
            {
                var rising = levels & ~previous;
                var falling = previous & ~levels;
                previous = levels;
                if((rising & pcs) != 0) releases.Add(samples);
                if((falling & sck) != 0 && (levels & pcs) == 0)
                {
                    payload = (payload << 1) | ((levels & sout) != 0 ? 1u : 0u);
                    samples++;
                }
                if(!submitted && (rising & sck) != 0 && (levels & pcs) != 0)
                {
                    submitted = true;
                    bus.WriteDoubleWord(spi + Data, 0x12);
                    bus.WriteDoubleWord(spi + Data, 0x34);
                }
            }
        }

        public static void CheckYuntuSPI0MasterPCSReleaseRestart(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const int pcs0 = 0, pcs1 = 5;
            const uint pcs0Mask = 1u << pcs0, frame8 = (1u << 27) | 7, selectPCS1 = 1u << 24;
            const uint timing = 0x05020204;
            var bus = machine.SystemBus;
            var portB = (YuntuGPIO)machine["sysbus.gpiob"];
            var target0 = (YuntuSPITestTarget)machine["sysbus.spi0.target0"];
            var target1 = (YuntuSPITestTarget)machine["sysbus.spi0.target1"];
            foreach(var pin in new[] { pcs0, 1, 2, 3, pcs1 })
            {
                SelectPad(bus, PinControlB, pin, 3);
            }
            var spi = ConfigureMasterForPinCheck(bus, 0, timing);
            bus.WriteDoubleWord(spi + TxConfig, frame8);
            bus.WriteDoubleWord(spi + Data, 0xa9);
            Equal(0, portB.IsDrivingHigh(pcs0) ? 1u : 0u, "PCS0 is active before watching its release");

            var restarted = false;
            portB.OutputsChanged += RestartOnRelease;
            try
            {
                RunFor(8_999);
                Equal(1, (uint)target0.Bytes.Count, "the first target received its word before SCKPCS ends");
                Equal(0, (uint)target0.Transmissions, "old PCS remains active until its release deadline");
                RunFor(1);
                Equal(1, restarted ? 1u : 0u, "the old PCS deassertion starts a new selection");
                Equal(1, (uint)target0.Transmissions, "the old target finishes exactly once");
                Equal(0, (uint)target1.Transmissions, "releasing PCS0 cannot finish the new PCS1 target");
                Equal(0, portB.IsDrivingHigh(pcs1) ? 1u : 0u, "the replacement PCS stays asserted");

                RunFor(7_999);
                Equal(0, (uint)target1.Bytes.Count, "the replacement word waits for its own final SCK edge");
                RunFor(1);
                Equal(1, (uint)target1.Bytes.Count, "the replacement target receives one word");
                Equal(0x36, target1.Bytes[0], "the replacement target receives the new byte");
                Equal(0xc9, bus.ReadDoubleWord(spi + Data), "the replacement target returns its reply");
                RunFor(999);
                Equal(0, (uint)target1.Transmissions, "the replacement target observes its own SCKPCS delay");
                RunFor(1);
                Equal(1, (uint)target1.Transmissions, "the replacement target finishes at its own release deadline");
            }
            finally
            {
                portB.OutputsChanged -= RestartOnRelease;
            }

            Console.WriteLine("SPI0 PCS release preserves a replacement selection");
            Environment.ExitCode = 0;

            void RestartOnRelease(uint levels)
            {
                if(restarted || (levels & pcs0Mask) == 0) return;
                restarted = true;
                ConfigureMasterForPinCheck(bus, 0, timing);
                bus.WriteDoubleWord(spi + TxConfig, frame8 | selectPCS1);
                bus.WriteDoubleWord(spi + Data, 0x36);
            }
        }

        public static void CheckYuntuSPI0MasterPadClockSourceSwitch(this IMachine machine)
        {
            Environment.ExitCode = 1;
            CheckMasterPadClockSourceSwitch(machine, machine.SystemBus);
            Console.WriteLine("SPI0 master SCK and RX_DATA preserve phase across clock source changes");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuSPI0VirtualTargetReceiveClockPhase(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint fircDividedByFour = 0x00030101, frame13 = 12;
            const ulong gateAt = 233, pause = 1_000, receivedAt = 2_084, releasedAt = 2_125, pulseEnd = 2_167;
            var bus = machine.SystemBus;
            var controller = (YuntuSPI)machine["sysbus.spi0"];
            var target = (YuntuSPITestTarget)machine["sysbus.spi0.target0"];
            var portB = (YuntuGPIO)machine["sysbus.gpiob"];
            var ipc = IPCBase + 4 * (ulong)Instances[0].ClockIndex;
            for(var pin = 0; pin < 4; pin++)
            {
                SelectPad(bus, PinControlB, pin, 3);
            }
            var spi = ConfigureMasterForPinCheck(bus, 0, timing: 0);
            bus.WriteDoubleWord(ipc, fircDividedByFour); // 96 MHz FIRC / 4 gives 24 MHz functional and 12 MHz SCK.
            bus.WriteDoubleWord(spi + TxConfig, frame13);

            var start = machine.ClockSource.CurrentValue.Ticks;
            var rxEdges = new List<(bool High, ulong Elapsed)>();
            var releases = new List<ulong>();
            controller.ReceiveDataTrigger.AddStateChangedHook(ObserveRxData);
            controller.FrameTrigger.AddStateChangedHook(ObserveFrame);
            try
            {
                bus.WriteDoubleWord(spi + Data, 0x135b);
                RunFor(gateAt);
                bus.WriteDoubleWord(ipc, fircDividedByFour & ~1u);
                RunFor(pause);
                Equal(0, (uint)target.Bytes.Count, "the registered target is still waiting while IPC gates SPI0");
                Equal(0, portB.IsDrivingHigh(0) ? 1u : 0u, "the gate preserves the active PCS0 level");
                bus.WriteDoubleWord(ipc, fircDividedByFour);

                // Completion, release and RX_DATA end fall at source cycles 26, 27 and 28, respectively.
                RunFor(receivedAt - gateAt - pause - 1);
                Equal(0, (uint)target.Bytes.Count, "the thirteen-bit word waits for its final clock");
                Equal(FifoSize, bus.ReadDoubleWord(spi + RxFifo), "no RX word is present before 2084 ns");
                RunFor(1);
                Equal(2, (uint)target.Bytes.Count, "the registered target receives one octet and five remaining wire bits");
                Equal(0x9a, target.Bytes[0], "the first eight TX bits reach the target in wire order");
                Equal(0xd8, target.Bytes[1], "the final five TX bits occupy the upper bits of the target octet");
                Equal(FifoSize | 0x100, bus.ReadDoubleWord(spi + RxFifo), "all thirteen RX bits make one FIFO word");
                Equal(0x0ca4, bus.ReadDoubleWord(spi + Data), "only the target's thirteen sampled bits enter RX FIFO");
                Equal(1, (uint)rxEdges.Count, "RX_DATA produces one rising edge at the word deadline");
                Equal(1, rxEdges[0].High ? 1u : 0u, "the first RX_DATA edge rises");
                Equal((uint)receivedAt, (uint)rxEdges[0].Elapsed, "RX_DATA rises at the same instant as word completion");

                RunFor(releasedAt - receivedAt - 1);
                Equal(0, (uint)target.Transmissions, "the registered target keeps PCS until the release deadline");
                RunFor(1);
                Equal(1, (uint)target.Transmissions, "the registered target sees one PCS release");
                Equal(1, portB.IsDrivingHigh(0) ? 1u : 0u, "PCS0 deasserts on the pad");
                Equal(1, (uint)releases.Count, "FRAME has one rising edge when PCS is released");
                Equal((uint)releasedAt, (uint)releases[0], "FRAME rises at 2125 ns");

                RunFor(pulseEnd - releasedAt - 1);
                Equal(1, controller.ReceiveDataTrigger.IsSet ? 1u : 0u, "RX_DATA remains high at 2166 ns");
                RunFor(2);
                Equal(2, (uint)rxEdges.Count, "RX_DATA completes a single pulse");
                Equal(0, rxEdges[1].High ? 1u : 0u, "the second RX_DATA edge falls");
                Equal((uint)pulseEnd, (uint)rxEdges[1].Elapsed, "RX_DATA falls at 2167 ns retaining the final clock phase");
            }
            finally
            {
                controller.ReceiveDataTrigger.RemoveStateChangedHook(ObserveRxData);
                controller.FrameTrigger.RemoveStateChangedHook(ObserveFrame);
            }

            Console.WriteLine("SPI0 registered target RX_DATA retains the fractional clock phase after gating");
            Environment.ExitCode = 0;

            void ObserveRxData(bool high) => rxEdges.Add((high, machine.ClockSource.CurrentValue.Ticks - start));

            void ObserveFrame(bool high)
            {
                if(high) releases.Add(machine.ClockSource.CurrentValue.Ticks - start);
            }
        }

        public static void CheckYuntuSPI0FractionalPLLMasterPads(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            const ulong clockStatus = 0x4007c008, pllControl = 0x4007c020, portBInput = 0x40011110;
            const ulong tmuClock = 0x4007d120, tmuOut0 = 0x40048004, pa1 = 0x40012004;
            const uint pllLocked = 1u << 5, fircFractionalPll = 0x00180a11, pllDividedBySix = 0x00050501;
            const uint fircDividedBySix = 0x00050101, pllUndivided = 0x501, fircUndivided = 0x101;
            const int pcs = 0, sck = 2;
            const uint pcsLevel = 1u << pcs, clockLevel = 1u << sck;

            bus.WriteDoubleWord(pllControl, fircFractionalPll);
            RunFor(620_000);
            Equal(pllLocked, bus.ReadDoubleWord(clockStatus) & pllLocked, "the FIRC-derived PLL is locked");
            SelectPad(bus, PinControlB, pcs, 3);
            SelectPad(bus, PinControlB, sck, 3);

            var instance = Instances[0];
            var ipc = IPCBase + 4 * (ulong)instance.ClockIndex;
            StartWord();
            // The PLL runs at 1,200,000,000/11 Hz. Its IPC divide-by-six gives a 55 ns functional cycle.
            RunFor(54);
            Equal(0, Pads(), "SCK stays low one nanosecond before the PCS setup deadline");
            RunFor(1);
            Equal(clockLevel, Pads(), "SCK rises at the exact 55 ns fractional PLL deadline");

            CheckSourceSwitch(gated: false);
            CheckSourceSwitch(gated: true);

            var controller = (YuntuSPI)machine["sysbus.spi0"];
            var portA = (YuntuGPIO)machine["sysbus.gpioa"];
            bus.WriteDoubleWord(tmuClock, 1);
            bus.WriteDoubleWord(pa1, 7u << 8);
            bus.WriteDoubleWord(tmuOut0, instance.FrameTrigger + 1); // Route RX_DATA to PA1 on ALT7.
            CheckReceivePulse(fircUndivided, lastEdge: 167, pulseEnd: 188);
            // A Mode 0 octet ends at half-period 16, and RX_DATA lasts one SCK period.
            // With the PLL, 176 carrier cycles take 146 2/3 ns. At 198 cycles the pulse ends at 165 ns.
            CheckReceivePulse(pllUndivided, lastEdge: 147, pulseEnd: 165);
            CheckLinkedPulse();

            Console.WriteLine("SPI0 master SCK preserves the fractional PLL timing");
            Environment.ExitCode = 0;

            uint Pads() => bus.ReadDoubleWord(portBInput) & (pcsLevel | clockLevel);

            void CheckLinkedPulse()
            {
                var slave = (YuntuSPI)machine["sysbus.spi4"];
                var slaveAddress = Instances[4].BaseAddress;
                SelectNativeSlavePads(bus);
                bus.WriteDoubleWord(IPCBase + 4 * (ulong)Instances[4].ClockIndex, ClockRunning);
                bus.WriteDoubleWord(slaveAddress + TxConfig, 7);
                bus.WriteDoubleWord(slaveAddress + Control, 1);
                bus.WriteDoubleWord(slaveAddress + Data, 0x68);
                controller.Register(slave, 0);
                slave.ReceiveDataTrigger.AddStateChangedHook(ReleaseOutput);
                try
                {
                    StartWord(pllUndivided);
                    RunFor(146);
                    CheckPulses(false);
                    RunFor(1);
                    CheckPulses(true);
                    RunFor(17);
                    CheckPulses(true);
                    RunFor(1);
                    CheckPulses(false);
                    Equal(0x96, bus.ReadDoubleWord(slaveAddress + Data), "the linked slave receives the master octet");
                    Equal(0x68, bus.ReadDoubleWord(instance.BaseAddress + Data), "remuxing SOUT at RX_DATA preserves the sampled octet");
                }
                finally
                {
                    slave.ReceiveDataTrigger.RemoveStateChangedHook(ReleaseOutput);
                    controller.Unregister(slave);
                }

                void ReleaseOutput(bool active)
                {
                    if(active) SelectPad(bus, PinControlD, 6, 0);
                }

                void CheckPulses(bool expected)
                {
                    Equal(expected ? 1u : 0u, controller.ReceiveDataTrigger.IsSet ? 1u : 0u, "SPI0 RX_DATA pulse");
                    Equal(expected ? 1u : 0u, slave.ReceiveDataTrigger.IsSet ? 1u : 0u, "SPI4 shares the fractional SCK phase");
                }
            }

            void CheckSourceSwitch(bool gated)
            {
                StartWord();
                RunFor(5);
                if(gated)
                {
                    bus.WriteDoubleWord(ipc, pllDividedBySix & ~1u);
                    RunFor(500);
                    bus.WriteDoubleWord(ipc, fircDividedBySix & ~1u);
                    RunFor(500);
                    Equal(0, Pads(), "switching the source with the gate closed leaves PCS asserted and SCK low");
                }
                bus.WriteDoubleWord(ipc, fircDividedBySix);
                // 50/55 of the setup interval remains. At FIRC /6 this takes 56.818... ns.
                RunFor(56);
                Equal(0, Pads(), "SCK stays low at 61 active ns after switching the setup clock");
                RunFor(1);
                Equal(clockLevel, Pads(), "SCK rises at 62 active ns with the elapsed fractional setup preserved");
            }

            void CheckReceivePulse(uint clockControl, ulong lastEdge, ulong pulseEnd)
            {
                StartWord(clockControl);
                bus.WriteDoubleWord(instance.BaseAddress + InterruptEnable, ReceiveReady);
                RunFor(lastEdge - 1);
                Equal(clockLevel, Pads(), "the final half-period keeps SCK high and PCS asserted");
                Equal(0, controller.IRQ.IsSet ? 1u : 0u, "the receive IRQ waits for the last SCK edge");
                Equal(0, PulseLevel(), "the routed RX_DATA pulse waits for the last SCK edge");
                RunFor(1);
                Equal(0, Pads(), "the last trailing SCK edge completes the word while PCS is asserted");
                Equal(1, controller.IRQ.IsSet ? 1u : 0u, "the completed word raises the receive IRQ");
                Equal(1, PulseLevel(), "the completed word raises RX_DATA on the TMU output pad");
                RunFor(pulseEnd - lastEdge - 1);
                Equal(1, PulseLevel(), "RX_DATA remains high one nanosecond before the next SCK period ends");
                RunFor(1);
                Equal(0, PulseLevel(), $"RX_DATA falls at {pulseEnd} ns retaining the final edge's fractional phase");

                uint PulseLevel() => portA.IsDrivingHigh(1) ? 1u : 0u;
            }

            void StartWord(uint clockControl = pllDividedBySix)
            {
                var spi = ConfigureMasterForPinCheck(bus, 0, timing: 0); // PCSSCK=0, or one functional cycle.
                bus.WriteDoubleWord(ipc, clockControl);
                Equal(pcsLevel, Pads(), "SPI0 Mode 0 idles with PCS high and SCK low");
                bus.WriteDoubleWord(spi + Data, 0x96);
                Equal(0, Pads(), "queuing the frame asserts PCS before SCK rises");
            }
        }

        public static void CheckYuntuSPI0MasterPadDMAClockSourceSwitch(this IMachine machine)
        {
            Environment.ExitCode = 1;
            CheckMasterPadDMAClockSourceSwitch(machine, machine.SystemBus);
            Console.WriteLine("SPI0 RX DMA switches the clock before the master RX_DATA pulse starts");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuSPIInstances(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            bus.WriteDoubleWord(IPCBase + 0x20, 1); // IPC CTRL8 enables DMA's bus clock.
            for(var number = 0; number < Instances.Length; number++)
            {
                bus.WriteByte(DmaMux + (ulong)(2 * number), Instances[number].RxRequest);
                bus.WriteByte(DmaMux + (ulong)(2 * number + 1), Instances[number].TxRequest);
            }

            for(var number = 0; number < Instances.Length; number++)
            {
                CheckInstance(machine, bus, number);
            }
            CheckSlaveFifoErrors(machine, bus);
            CheckSlaveDmaThresholds(machine, bus);
            CheckSlaveMaskedTransmit(machine, bus);
            CheckSlaveAutomaticChipSelect(machine, bus);
            foreach(var pin in new[] { 0, 1, 2, 3, 5 })
            {
                SelectPad(bus, PinControlB, pin, 3);
            }
            CheckMaster(machine, bus);
            CheckMasterClockWriteProtection(machine, bus);
            CheckRoleWriteProtection(machine, bus);
            CheckMasterMinimumFrameSize(machine, bus);
            CheckMasterDividedClock(machine, bus);
            CheckMasterByteSwap(machine, bus);
            CheckSlaveByteSwap(machine, bus);
            CheckMasterDMA(machine, bus);
            CheckMasterReceiveOnly(machine, bus);
            CheckMasterHalfDuplex(machine, bus);
            CheckMasterReceiveFifoStall(machine, bus);
            CheckMasterReceiveWhileTransmitFifoEmpty(machine, bus);
            CheckMasterContinuingCommand(machine, bus);
            CheckMasterNewCommandAtWordBoundary(machine, bus);
            CheckFrameTriggers(machine, bus);
            CheckReceiveDataTriggers(machine, bus);
            CheckMasterResetFromReceiveTrigger(machine, bus);
            CheckMasterPinMux(machine, bus);
            CheckMasterClockFeedbackTie(machine, bus);
            CheckAlternateMasterPins(machine, bus);
            CheckMasterChipSelectLevels(machine, bus);
            CheckMasterClockPolarity(machine, bus);
            CheckNativePartialFrames(machine, bus);
            CheckNativeSlavePinMux(machine, bus);
            CheckSlaveDMAReload(machine, bus);
            CheckIdleDataOutput(machine, bus);
            CheckNativeDualSlave(machine, bus);
            CheckNativeSlaveChipSelectPolarity(machine, bus);
            CheckNativeSlaveChipSelectAsData(machine, bus);
            Console.WriteLine("IPK SPI instance checks passed");
            Environment.ExitCode = 0;
        }

        private static void CheckInstance(IMachine machine, IBusController bus, int number)
        {
            var instance = Instances[number];
            var name = $"SPI{number}";
            var spi = (YuntuSPI)machine[$"sysbus.spi{number}"];
            var address = instance.BaseAddress;
            var ipc = IPCBase + 4 * (ulong)instance.ClockIndex;
            var irqOffset = 4 * (ulong)(instance.IRQ / 32);
            var irqMask = 1u << (instance.IRQ % 32);
            var rxRequest = 1u << (2 * number);
            var txRequest = 1u << (2 * number + 1);
            var txValue = (byte)(0xa0 + number);
            var rxValue = (byte)(0x30 + number);

            CheckResetRegisters(bus, address, name);
            bus.WriteDoubleWord(ipc, ClockStopped);
            bus.WriteDoubleWord(address + TxConfig, Mode3EightBits);
            bus.WriteDoubleWord(address + InterruptEnable, ReceiveReady);
            bus.WriteDoubleWord(address + Control, EnableWithDMA);
            bus.WriteDoubleWord(address + Data, txValue);
            Equal(0xff, spi.Transmit(rxValue), $"{name} transfer with clock disabled");
            Equal(0, bus.ReadDoubleWord(DmaRequests), $"{name} requests with clock disabled");
            Equal(0, bus.ReadDoubleWord(NvicSetPending + irqOffset) & irqMask, $"{name} pending IRQ with clock disabled");

            bus.WriteDoubleWord(ipc, ClockRunning);
            Equal(Mode3EightBits, bus.ReadDoubleWord(address + TxConfig), $"{name} TX configuration after clock enable");
            Equal(0, bus.ReadDoubleWord(DmaRequests), $"{name} requests before shifting the queued word");
            Equal(txValue, spi.Transmit(rxValue), $"{name} transmitted word");
            Equal(rxRequest | txRequest, bus.ReadDoubleWord(DmaRequests), $"{name} RX and TX DMA routing");
            Equal(irqMask, bus.ReadDoubleWord(NvicSetPending + irqOffset) & irqMask, $"{name} NVIC routing");

            bus.WriteDoubleWord(ipc, ClockStopped);
            bus.WriteDoubleWord(NvicClearPending + irqOffset, irqMask);
            Equal(0xff, spi.Transmit(0x5a), $"{name} transfer after closing the clock gate");
            Equal(0, spi.IRQ.IsSet ? 1u : 0u, $"{name} IRQ output after closing the clock gate");
            Equal(0, bus.ReadDoubleWord(DmaRequests), $"{name} requests after closing the clock gate");
            Equal(FifoSize | (1u << 8), bus.ReadDoubleWord(address + RxFifo), $"{name} RX FIFO retains its word");

            bus.WriteDoubleWord(ipc, ClockRunning);
            Equal(rxRequest | txRequest, bus.ReadDoubleWord(DmaRequests), $"{name} DMA after reopening the clock gate");
            Equal(irqMask, bus.ReadDoubleWord(NvicSetPending + irqOffset) & irqMask, $"{name} reasserted IRQ");
            Equal(rxValue, bus.ReadDoubleWord(address + Data), $"{name} retained RX word");
            Equal(txRequest, bus.ReadDoubleWord(DmaRequests), $"{name} TX DMA after consuming the RX FIFO");
            Equal(0, spi.IRQ.IsSet ? 1u : 0u, $"{name} IRQ output after consuming the RX FIFO");

            bus.WriteDoubleWord(address + Data, txValue);
            Equal(txValue, spi.Transmit(rxValue), $"{name} transfer before software reset");
            bus.WriteDoubleWord(address + Data, txValue);
            bus.WriteDoubleWord(ipc, ClockRunning | SoftwareReset);
            bus.WriteDoubleWord(address + Control, EnableWithDMA);
            bus.WriteDoubleWord(address + Data, txValue);
            bus.WriteDoubleWord(ipc, ClockRunning);
            CheckResetRegisters(bus, address, name);
            Equal(0, spi.IRQ.IsSet ? 1u : 0u, $"{name} IRQ output after software reset");
            Equal(0, bus.ReadDoubleWord(DmaRequests), $"{name} requests after software reset");
            bus.WriteDoubleWord(NvicClearPending + irqOffset, irqMask);
            bus.WriteDoubleWord(ipc, 0);
        }

        private static void CheckResetRegisters(IBusController bus, ulong address, string name)
        {
            Equal(0, bus.ReadDoubleWord(address + Control), $"{name} reset control");
            Equal(0x1f, bus.ReadDoubleWord(address + TxConfig), $"{name} reset TX configuration");
            Equal(0x00020002, bus.ReadDoubleWord(address + Status), $"{name} reset status");
            Equal(0, bus.ReadDoubleWord(address + InterruptEnable), $"{name} reset interrupt enable");
            Equal(FifoSize, bus.ReadDoubleWord(address + TxFifo), $"{name} empty four-word TX FIFO");
            Equal(FifoSize, bus.ReadDoubleWord(address + RxFifo), $"{name} empty four-word RX FIFO");
        }

        private static void CheckSlaveFifoErrors(IMachine machine, IBusController bus)
        {
            const int number = 4;
            const uint transmitUnderflow = 1u << 5, receiveOverflow = 1u << 6, errors = transmitUnderflow | receiveOverflow;
            const uint txRequest = 1u << (2 * number + 1), rxRequest = 1u << (2 * number);
            var instance = Instances[number];
            var spi = (YuntuSPI)machine["sysbus.spi4"];
            var address = instance.BaseAddress;
            var ipc = IPCBase + 4 * (ulong)instance.ClockIndex;
            var irqOffset = 4 * (ulong)(instance.IRQ / 32);
            var irqMask = 1u << (instance.IRQ % 32);

            bus.WriteDoubleWord(ipc, ClockRunning);
            bus.WriteDoubleWord(address + TxConfig, Mode3EightBits);
            bus.WriteDoubleWord(address + RxFifo, 2);
            bus.WriteDoubleWord(address + InterruptEnable, errors);
            bus.WriteDoubleWord(address + Control, EnableWithDMA);
            for(uint offset = 0; offset < 4; offset++) bus.WriteDoubleWord(address + Data, 0x50 + offset);
            Equal(0, bus.ReadDoubleWord(DmaRequests) & (rxRequest | txRequest), "full TX FIFO and empty RX FIFO idle both DMA lines");

            for(uint offset = 0; offset < 4; offset++)
            {
                Equal(0x50 + offset, spi.Transmit((byte)(0x90 + offset)), "each of four FIFO entries is transmitted in order");
                var expectedRequests = offset == 3 ? rxRequest | txRequest : offset == 2 ? rxRequest : 0;
                Equal(expectedRequests, bus.ReadDoubleWord(DmaRequests) & (rxRequest | txRequest), "DMA follows the two FIFO watermarks");
            }
            Equal(0, bus.ReadDoubleWord(address + Status) & errors, "full RX FIFO and empty TX FIFO alone do not signal errors");
            Equal(0, bus.ReadDoubleWord(NvicSetPending + irqOffset) & irqMask, "watermarks do not pend an error-only IRQ");

            spi.Transmit(0x94);
            Equal(errors, bus.ReadDoubleWord(address + Status) & errors, "an additional frame raises both FIFO errors");
            Equal(irqMask, bus.ReadDoubleWord(NvicSetPending + irqOffset) & irqMask, "FIFO errors pend the SPI4 interrupt");
            Equal(FifoSize | (4u << 8) | 2u, bus.ReadDoubleWord(address + RxFifo), "RX FIFO stays at its four-word capacity");
            bus.WriteByte(address + Status, (byte)transmitUnderflow);
            Equal(receiveOverflow, bus.ReadDoubleWord(address + Status) & errors, "clearing TXUNIF preserves RXOVIF");
            Equal(1, spi.IRQ.IsSet ? 1u : 0u, "RXOVIF keeps IRQ asserted after TXUNIF is cleared");
            bus.WriteDoubleWord(address + Status, receiveOverflow);
            Equal(0, bus.ReadDoubleWord(address + Status) & errors, "clearing RXOVIF leaves both flags clear");
            Equal(0, spi.IRQ.IsSet ? 1u : 0u, "clearing both flags deasserts the error IRQ");
            Equal(rxRequest | txRequest, bus.ReadDoubleWord(DmaRequests) & (rxRequest | txRequest), "error acknowledgement preserves DMA requests");

            for(uint offset = 0; offset < 4; offset++)
            {
                Equal(0x90 + offset, bus.ReadDoubleWord(address + Data), "draining RX preserves the four queued words");
                var expectedRequests = offset == 0 ? rxRequest | txRequest : txRequest;
                Equal(expectedRequests, bus.ReadDoubleWord(DmaRequests) & (rxRequest | txRequest), "RX DMA deasserts on reaching its watermark");
            }
            bus.WriteDoubleWord(address + Data, 0x55);
            Equal(0, bus.ReadDoubleWord(DmaRequests) & (rxRequest | txRequest), "refilling TX deasserts its DMA request");
            Equal(0x55, spi.Transmit(0x95), "refilling TX and draining RX restores transfer");
            Equal(0x95, bus.ReadDoubleWord(address + Data), "RX publishes the first word after recovery");
            Equal(0, bus.ReadDoubleWord(address + Status) & errors, "successful recovery leaves both flags clear");
            spi.FinishTransmission();
            bus.WriteDoubleWord(ipc, ClockRunning | SoftwareReset);
            bus.WriteDoubleWord(NvicClearPending + irqOffset, irqMask);
            bus.WriteDoubleWord(ipc, 0);
        }

        private static void CheckSlaveDmaThresholds(IMachine machine, IBusController bus)
        {
            const int number = 4;
            const uint txRequest = 1u << (2 * number + 1), rxRequest = 1u << (2 * number);
            const uint transmitReady = 2;
            var instance = Instances[number];
            var spi = (YuntuSPI)machine["sysbus.spi4"];
            var address = instance.BaseAddress;
            var ipc = IPCBase + 4 * (ulong)instance.ClockIndex;

            bus.WriteDoubleWord(ipc, ClockRunning);
            bus.WriteDoubleWord(address + TxConfig, Mode3EightBits);
            bus.WriteDoubleWord(address + TxFifo, 2);
            bus.WriteDoubleWord(address + RxFifo, 4);
            bus.WriteDoubleWord(address + InterruptEnable, transmitReady | ReceiveReady);
            bus.WriteDoubleWord(address + Control, EnableWithDMA);
            for(uint word = 0; word < 4; word++) bus.WriteDoubleWord(address + Data, 0x50 + word);

            Equal(0x50, spi.Transmit(0x71), "TX starts above its watermark");
            Equal(0, bus.ReadDoubleWord(address + Status) & transmitReady, "TXIF is clear above watermark");
            Equal(0x51, spi.Transmit(0x72), "TX reaches its watermark");
            Equal(transmitReady, bus.ReadDoubleWord(address + Status) & transmitReady, "TXIF includes equality at watermark");
            Equal(1, spi.IRQ.IsSet ? 1u : 0u, "TXIF asserts the enabled IRQ at equality");
            Equal(0, bus.ReadDoubleWord(DmaRequests) & (rxRequest | txRequest), "TX DMA stays clear at a nonempty watermark");

            bus.WriteDoubleWord(address + InterruptEnable, ReceiveReady);
            Equal(0x52, spi.Transmit(0x73), "TX drops below watermark and RX is still below capacity");
            Equal(txRequest, bus.ReadDoubleWord(DmaRequests) & (rxRequest | txRequest), "TX DMA asserts strictly below watermark");
            Equal(0x53, spi.Transmit(0x74), "RX reaches its full four-word capacity");
            Equal(FifoSize | (4u << 8) | 4u, bus.ReadDoubleWord(address + RxFifo), "RX reports count equal to watermark");
            Equal(0, bus.ReadDoubleWord(address + Status) & ReceiveReady, "RXIF requires count greater than watermark");
            Equal(0, spi.IRQ.IsSet ? 1u : 0u, "full RX FIFO only asserts DMA at equality");
            Equal(rxRequest | txRequest, bus.ReadDoubleWord(DmaRequests) & (rxRequest | txRequest), "full RX FIFO asserts DMA");
            Equal(0x71, bus.ReadDoubleWord(address + Data), "reading RX drains its oldest word");
            Equal(txRequest, bus.ReadDoubleWord(DmaRequests) & (rxRequest | txRequest), "draining below full clears RX DMA");

            bus.WriteDoubleWord(address + TxFifo, 0);
            Equal(txRequest, bus.ReadDoubleWord(DmaRequests) & (rxRequest | txRequest), "empty TX requests DMA with a zero watermark");
            spi.FinishTransmission();
            bus.WriteDoubleWord(ipc, ClockRunning | SoftwareReset);
            bus.WriteDoubleWord(ipc, 0);
        }

        private static void CheckSlaveMaskedTransmit(IMachine machine, IBusController bus)
        {
            var spi = (YuntuSPI)machine["sysbus.spi4"];
            var address = Instances[4].BaseAddress;
            var ipc = IPCBase + 4 * (ulong)Instances[4].ClockIndex;
            const uint maskTransmit = 1u << 18, resetFifo = 1u << 15;
            const uint transferComplete = 16, frameComplete = 8, transmitUnderflow = 32;

            bus.WriteDoubleWord(ipc, ClockRunning | SoftwareReset);
            bus.WriteDoubleWord(ipc, ClockRunning);
            bus.WriteDoubleWord(address + TxConfig, Mode3EightBits | maskTransmit);
            bus.WriteDoubleWord(address + InterruptEnable, transmitUnderflow);
            bus.WriteDoubleWord(address + Control, 1);
            Equal(0xff, spi.Transmit(0x21), "receive-only slave leaves TX idle with an empty FIFO");
            Equal(0, spi.IRQ.IsSet ? 1u : 0u, "empty masked TX FIFO does not raise an underflow IRQ");

            bus.WriteDoubleWord(address + Data, 0x71);
            Equal(0xff, spi.Transmit(0xbe), "receive-only slave leaves TX idle with queued data");
            spi.FinishTransmission();
            Equal(0xff, spi.Transmit(0xc3), "TX mask persists across PCS release");
            spi.FinishTransmission();
            Equal(FifoSize | (1u << 8), bus.ReadDoubleWord(address + TxFifo), "receive-only transfers leave the queued TX word intact");
            Equal(Mode3EightBits | maskTransmit, bus.ReadDoubleWord(address + TxConfig), "slave keeps MSKTX armed");
            Equal(0x21, bus.ReadDoubleWord(address + Data), "receive-only slave captures the first frame");
            Equal(0xbe, bus.ReadDoubleWord(address + Data), "receive-only slave captures the second frame");
            Equal(0xc3, bus.ReadDoubleWord(address + Data), "receive-only slave captures a frame on the next PCS");
            Equal(transferComplete | frameComplete,
                bus.ReadDoubleWord(address + Status) & (transferComplete | frameComplete | transmitUnderflow),
                "receive-only slave completes transfers with no TX underflow");

            bus.WriteDoubleWord(address + TxFifo, resetFifo);
            bus.WriteDoubleWord(address + TxConfig, Mode3EightBits);
            bus.WriteDoubleWord(address + Data, 0x2b);
            Equal(0x2b, spi.Transmit(0x36), "clearing MSKTX restores transmission");
            Equal(FifoSize, bus.ReadDoubleWord(address + TxFifo), "unmasked transfer consumes the new TX word");
            Equal(0xff, spi.Transmit(0xf0), "unmasked empty TX returns the idle pattern");
            Equal(transmitUnderflow, bus.ReadDoubleWord(address + Status) & transmitUnderflow, "unmasked empty TX latches underflow");
            Equal(1, spi.IRQ.IsSet ? 1u : 0u, "unmasked underflow asserts the error IRQ");
            spi.FinishTransmission();
            bus.WriteDoubleWord(ipc, ClockRunning | SoftwareReset);
        }

        private static void CheckSlaveAutomaticChipSelect(IMachine machine, IBusController bus)
        {
            var spi = (YuntuSPI)machine["sysbus.spi4"];
            var address = Instances[4].BaseAddress;
            var ipc = IPCBase + 4 * (ulong)Instances[4].ClockIndex;
            const uint autoPcs = 1u << 25, clockPhase = 1u << 30;
            const uint startOfFrame = 1u << 16, busy = 1u << 18;
            const uint frameComplete = 8, transferComplete = 16, complete = frameComplete | transferComplete;

            bus.WriteDoubleWord(ipc, ClockRunning);
            bus.WriteDoubleWord(address + Control, autoPcs | 1);
            bus.WriteDoubleWord(address + InterruptEnable, transferComplete);
            bus.WriteDoubleWord(address + TxConfig, clockPhase | 15);
            bus.WriteDoubleWord(address + Data, 0xabcd);
            Equal(0xab, spi.Transmit(0x45), "AUTOPCS transmits the first half of a 16-bit frame");
            Equal(busy, bus.ReadDoubleWord(address + Status) & (busy | complete), "the first octet leaves the internal PCS active");
            Equal(0, spi.IRQ.IsSet ? 1u : 0u, "the partial frame leaves the transfer IRQ low");
            Equal(0xcd, spi.Transmit(0x67), "AUTOPCS transmits the second half of the same frame");
            Equal(complete | startOfFrame, bus.ReadDoubleWord(address + Status) & (busy | complete | startOfFrame),
                "CPHA=1 generates an internal release when the frame finishes");
            Equal(1, spi.IRQ.IsSet ? 1u : 0u, "internal release asserts the transfer IRQ");
            Equal(0x4567, bus.ReadDoubleWord(address + Data), "the full input word survives internal PCS release");
            bus.WriteDoubleWord(address + Status, complete);

            bus.WriteDoubleWord(address + TxConfig, clockPhase | 7);
            bus.WriteDoubleWord(address + Data, 0x12);
            bus.WriteDoubleWord(address + Data, 0x34);
            Equal(0x12, spi.Transmit(0x56), "the next frame shifts without release from the peer");
            Equal(0x34, spi.Transmit(0x78), "consecutive frames shift without release from the peer");
            Equal(startOfFrame, bus.ReadDoubleWord(address + Status) & startOfFrame, "first automatic frame carries SOF");
            Equal(0x56, bus.ReadDoubleWord(address + Data), "first automatic frame publishes its own word");
            Equal(startOfFrame, bus.ReadDoubleWord(address + Status) & startOfFrame, "next automatic frame also carries SOF");
            Equal(0x78, bus.ReadDoubleWord(address + Data), "next automatic frame publishes its own word");
            bus.WriteDoubleWord(address + Status, complete);
            spi.FinishTransmission();
            Equal(0, bus.ReadDoubleWord(address + Status) & (busy | complete), "external release does not complete the frame twice");

            bus.WriteDoubleWord(address + TxConfig, 7);
            bus.WriteDoubleWord(address + Data, 0x9a);
            Equal(0x9a, spi.Transmit(0xbc), "CPHA=0 still shifts ordinary slave data");
            Equal(busy | frameComplete, bus.ReadDoubleWord(address + Status) & (busy | complete), "CPHA=0 waits for external PCS release");
            Equal(0, spi.IRQ.IsSet ? 1u : 0u, "CPHA=0 does not raise the transfer IRQ early");
            spi.FinishTransmission();
            Equal(complete, bus.ReadDoubleWord(address + Status) & (busy | complete), "external release completes CPHA=0 transfer");
            Equal(1, spi.IRQ.IsSet ? 1u : 0u, "external release asserts the transfer IRQ");
            bus.WriteDoubleWord(ipc, ClockRunning | SoftwareReset);
        }

        private static void CheckMaster(IMachine machine, IBusController bus)
        {
            var target0 = (YuntuSPITestTarget)machine["sysbus.spi0.target0"];
            var target1 = (YuntuSPITestTarget)machine["sysbus.spi0.target1"];
            var address = Instances[0].BaseAddress;
            var ipc = IPCBase + 4 * (ulong)Instances[0].ClockIndex;
            const uint divideByTwo = 1u << 27, frame8 = 7, frame16 = 15, frame40 = 39;
            const uint holdSelect = 1u << 21, pcs1 = 1u << 24, masterWithDMA = EnableWithDMA | 4;
            const uint frameComplete = 8, transferComplete = 16, busy = 1u << 18;
            const uint startOfFrame = 1u << 16;
            const uint rxDMAChannel = 1, txDMAChannel = 2;
            const ulong irqRegister = NvicSetPending;
            const uint irqBit = 1u << 26;

            bus.WriteDoubleWord(ipc, ClockRunning); // 12 MHz SIRC
            bus.WriteDoubleWord(address + Clock, 0x05020204); // 1 MHz SCK, 0.5 µs setup/gap, 1 µs hold
            bus.WriteDoubleWord(address + InterruptEnable, transferComplete);
            bus.WriteDoubleWord(address + Control, masterWithDMA);
            bus.WriteDoubleWord(address + TxConfig, divideByTwo | frame8);
            bus.WriteDoubleWord(address + Data, 0x3c);
            Equal(busy, bus.ReadDoubleWord(address + Status) & busy, "SPI master starts shifting");
            Equal(0, bus.ReadDoubleWord(address + Status) & startOfFrame, "master SOF waits for actual reception");
            Equal(txDMAChannel, bus.ReadDoubleWord(DmaRequests), "SPI master TX watermark");
            RunFor(2500);
            bus.WriteDoubleWord(ipc, ClockStopped);
            RunFor(20000);
            Equal(0, (uint)target0.Bytes.Count, "gate pauses in-flight SPI word");
            Equal(0, bus.ReadDoubleWord(DmaRequests), "gate deasserts master DMA lines");
            bus.WriteDoubleWord(ipc, ClockRunning);
            RunFor(5499);
            Equal(0, (uint)target0.Bytes.Count, "SPI frame stays pending just before its final tick");
            RunFor(1);
            Equal(0x3c, target0.Bytes[0], "SPI master sends original data");
            Equal(rxDMAChannel | txDMAChannel, bus.ReadDoubleWord(DmaRequests), "SPI master RX watermark");
            Equal(startOfFrame, bus.ReadDoubleWord(address + Status) & startOfFrame, "first master RX word carries SOF");
            Equal(0xc3, bus.ReadDoubleWord(address + Data), "SPI master reads response");
            Equal(0, bus.ReadDoubleWord(address + Status) & startOfFrame, "consuming the first master RX word clears SOF");
            Equal(frameComplete, bus.ReadDoubleWord(address + Status) & (frameComplete | transferComplete),
                "frame finishes before PCS release");
            RunFor(999);
            Equal(0, (uint)target0.Transmissions, "PCS holds through the last programmed cycle");
            RunFor(1);
            Equal(1, (uint)target0.Transmissions, "master releases PCS");
            Equal(irqBit, bus.ReadDoubleWord(irqRegister) & irqBit, "transfer complete reaches NVIC");
            bus.WriteDoubleWord(address + Status, frameComplete | transferComplete);
            bus.WriteDoubleWord(NvicClearPending, irqBit);

            bus.WriteDoubleWord(address + TxConfig, divideByTwo | pcs1 | holdSelect | frame16);
            bus.WriteDoubleWord(address + Data, 0x1234);
            bus.WriteDoubleWord(address + Data, 0x5678);
            bus.WriteDoubleWord(address + TxConfig, divideByTwo | pcs1 | frame16);
            RunFor(35000);
            Equal(4, (uint)target1.Bytes.Count, "both continuous frames use the selected child");
            Equal(0x12, target1.Bytes[0], "16-bit frame high byte first");
            Equal(0x34, target1.Bytes[1], "16-bit frame low byte second");
            Equal(0x56, target1.Bytes[2], "continuous frame order");
            Equal(0x78, target1.Bytes[3], "second frame low byte");
            Equal(1, (uint)target1.Transmissions, "command terminates continuous PCS without a data frame");
            Equal(0xedcb, bus.ReadDoubleWord(address + Data), "first 16-bit response");
            Equal(0xa987, bus.ReadDoubleWord(address + Data), "second 16-bit response");
            bus.WriteDoubleWord(address + Status, frameComplete | transferComplete);

            bus.WriteDoubleWord(address + TxConfig, divideByTwo | frame40);
            bus.WriteDoubleWord(address + Data, 0x10203040);
            bus.WriteDoubleWord(address + Data, 0x50);
            RunFor(32000);
            Equal(0, bus.ReadDoubleWord(address + Status) & frameComplete, "32 bits in a 40-bit frame do not complete it");
            Equal(0xefdfcfbf, bus.ReadDoubleWord(address + Data), "40-bit frame first FIFO word");
            RunFor(8000);
            Equal(frameComplete, bus.ReadDoubleWord(address + Status) & frameComplete, "40-bit frame completes after the last eight bits");
            Equal(0xaf, bus.ReadDoubleWord(address + Data), "40-bit frame final FIFO word");
            bus.WriteDoubleWord(ipc, ClockRunning | SoftwareReset);
            CheckResetRegisters(bus, address, "SPI master");
            Equal(2, (uint)target0.Transmissions, "IPC reset releases an in-progress select");
        }

        private static void RunFor(ulong ns)
            => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(ns));

        private static void CheckMasterClockWriteProtection(IMachine machine, IBusController bus)
        {
            const uint originalClock = 0x05020204, slowClock = 0x0502020a;
            const uint master = 4, enable = 1, divideByTwo = 1u << 27, frame8 = 7;
            var spi = ConfigureMasterForPinCheck(bus, 0, originalClock);
            var target = (YuntuSPITestTarget)machine["sysbus.spi0.target0"];
            var bytes = target.Bytes.Count;
            var releases = target.Transmissions;

            bus.WriteDoubleWord(spi + Clock, slowClock);
            Equal(originalClock, bus.ReadDoubleWord(spi + Clock), "CLK ignores writes with EN set even before PCS asserts");
            bus.WriteDoubleWord(spi + TxConfig, divideByTwo | frame8);
            bus.WriteDoubleWord(spi + Data, 0x56);
            RunFor(2000);
            bus.WriteDoubleWord(spi + Clock, 0xff02020a);
            Equal(originalClock, bus.ReadDoubleWord(spi + Clock), "CLK ignores writes with PCS asserted");
            RunFor(5999);
            Equal((uint)bytes, (uint)target.Bytes.Count, "the frame still has one nanosecond left at the original rate");
            RunFor(1);
            Equal(0x56, target.Bytes[bytes], "the frame completes on the original clock");
            RunFor(1000);
            Equal((uint)(releases + 1), (uint)target.Transmissions, "the active frame keeps its original SCKPCS delay");

            bus.WriteDoubleWord(spi + Control, master);
            bus.WriteDoubleWord(spi + Clock, slowClock);
            Equal(slowClock, bus.ReadDoubleWord(spi + Clock), "the disabled master accepts the new clock configuration");
            bus.WriteDoubleWord(spi + Control, master | enable);
            bus.WriteDoubleWord(spi + Data, 0x57);
            RunFor(15499);
            Equal((uint)(bytes + 1), (uint)target.Bytes.Count, "the next frame shifts at the reconfigured slower rate");
            RunFor(1);
            Equal(0x57, target.Bytes[bytes + 1], "the frame completes on the new clock");
            bus.WriteDoubleWord(IPCBase + 4 * (ulong)Instances[0].ClockIndex, ClockRunning | SoftwareReset);
        }

        private static void CheckMasterMinimumFrameSize(IMachine machine, IBusController bus)
        {
            var spi = ConfigureMasterForPinCheck(bus, 0, 0x05020204);
            var target = (YuntuSPITestTarget)machine["sysbus.spi0.target0"];
            var bytes = target.Bytes.Count;
            var releases = target.Transmissions;
            const uint divideByTwo = 1u << 27, frame7 = 6, frame8 = 7, resetFifo = 1u << 15;
            const uint frameComplete = 8, transferComplete = 16, busy = 1u << 18;
            const uint completion = frameComplete | transferComplete;

            bus.WriteDoubleWord(spi + InterruptEnable, completion);
            bus.WriteDoubleWord(spi + TxConfig, divideByTwo | frame7);
            bus.WriteDoubleWord(spi + Data, 0x25);
            Equal(0, bus.ReadDoubleWord(spi + Status) & busy, "seven bits cannot assert master PCS");
            RunFor(12000);
            Equal((uint)bytes, (uint)target.Bytes.Count, "unsupported length does not clock a partial octet");
            Equal((uint)releases, (uint)target.Transmissions, "unsupported length does not release a selection");
            Equal(FifoSize | (1u << 8), bus.ReadDoubleWord(spi + TxFifo), "unsupported length preserves the queued TX word");
            Equal(FifoSize, bus.ReadDoubleWord(spi + RxFifo), "unsupported length leaves RX FIFO empty");
            Equal(0, bus.ReadDoubleWord(spi + Status) & completion, "unsupported length does not signal completion");
            Equal(0, ((YuntuSPI)machine["sysbus.spi0"]).IRQ.IsSet ? 1u : 0u, "unsupported length does not assert completion IRQ");

            bus.WriteDoubleWord(spi + TxFifo, resetFifo);
            bus.WriteDoubleWord(spi + TxConfig, divideByTwo | frame8);
            Equal(0xc3, TransferMasterByte(bus, spi, 0x3c), "an eight-bit frame receives normally after replacing the command");
            Equal(0x3c, target.Bytes[bytes], "only the valid frame reaches the target");
            Equal((uint)(releases + 1), (uint)target.Transmissions, "the valid frame completes one selection");
            bus.WriteDoubleWord(IPCBase + 4 * (ulong)Instances[0].ClockIndex, ClockRunning | SoftwareReset);
            bus.WriteDoubleWord(NvicClearPending, 1u << 26);
        }

        private static void CheckRoleWriteProtection(IMachine machine, IBusController bus)
        {
            var spi = (YuntuSPI)machine["sysbus.spi0"];
            var target = (YuntuSPITestTarget)machine["sysbus.spi0.target0"];
            var address = ConfigureMasterForPinCheck(bus, 0, 0x05020204);
            var ipc = IPCBase + 4 * (ulong)Instances[0].ClockIndex;
            var bytes = target.Bytes.Count;
            var releases = target.Transmissions;
            const uint master = 4, enable = 1, highImpedance = 1u << 14;
            const uint divideByTwo = 1u << 27, frame8 = 7, frame16 = 15;

            bus.WriteDoubleWord(address + Control, enable);
            Equal(master | enable, bus.ReadDoubleWord(address + Control), "the enabled master keeps its role while idle");
            bus.WriteDoubleWord(address + TxConfig, divideByTwo | frame8);
            bus.WriteDoubleWord(address + Data, 0x96);
            RunFor(2500);
            bus.WriteDoubleWord(address + Control, enable | highImpedance);
            Equal(master | enable | highImpedance, bus.ReadDoubleWord(address + Control), "the rejected role update preserves independent CTRL writes");
            Equal((uint)releases, (uint)target.Transmissions, "a role write cannot release an active master selection");
            RunFor(5500);
            Equal(0x96, target.Bytes[bytes], "the master finishes the in-progress frame");
            Equal(0x69, bus.ReadDoubleWord(address + Data), "the in-progress master frame still receives its response");
            RunFor(1500);

            bus.WriteDoubleWord(address + Control, 0);
            Equal(master, bus.ReadDoubleWord(address + Control), "disabling SPI takes effect before it accepts a new role");
            bus.WriteDoubleWord(address + Control, 0);
            Equal(0, bus.ReadDoubleWord(address + Control), "the disabled SPI can change to slave mode");
            bus.WriteDoubleWord(address + Control, enable);
            bus.WriteDoubleWord(address + TxConfig, frame16);
            bus.WriteDoubleWord(address + Data, 0xabcd);
            Equal(0xab, spi.Transmit(0x56), "the enabled slave shifts the first half of its word");
            bus.WriteDoubleWord(address + Control, master | enable);
            Equal(enable, bus.ReadDoubleWord(address + Control), "the enabled slave keeps its role during reception");
            Equal(0xcd, spi.Transmit(0x78), "the slave continues shifting the same word");
            spi.FinishTransmission();
            Equal(0x5678, bus.ReadDoubleWord(address + Data), "the slave receives both halves of the word");
            Equal((uint)(bytes + 1), (uint)target.Bytes.Count, "no master clocks run during the slave frame");
            bus.WriteDoubleWord(ipc, ClockRunning | SoftwareReset);
        }

        private static void CheckMasterDividedClock(IMachine machine, IBusController bus)
        {
            var target = (YuntuSPITestTarget)machine["sysbus.spi0.target0"];
            var bytes = (uint)target.Bytes.Count;
            var releases = (uint)target.Transmissions;
            var address = Instances[0].BaseAddress;
            var ipc = IPCBase + 4 * (ulong)Instances[0].ClockIndex;
            const uint divideBySeven = 6u << 16, divideByFive = 4u << 16;
            const uint frameComplete = 8, transferComplete = 16;

            bus.WriteDoubleWord(ipc, ClockRunning | divideBySeven); // SIRC / 7.
            bus.WriteDoubleWord(address + Clock, 0x05020204); // 96 functional cycles to finish shifting, then 12 to release PCS.
            bus.WriteDoubleWord(address + Control, 5);
            bus.WriteDoubleWord(address + TxConfig, (1u << 27) | 7);
            bus.WriteDoubleWord(address + Data, 0x3c);
            RunFor(2501);
            bus.WriteDoubleWord(ipc, ClockStopped | divideBySeven);
            RunFor(20_000);
            Equal(bytes, (uint)target.Bytes.Count, "gating a non-integral IPC clock suspends the transfer");
            bus.WriteDoubleWord(ipc, ClockRunning | divideBySeven);
            RunFor(53_498);
            Equal(bytes, (uint)target.Bytes.Count, "the SPI word is pending one nanosecond before its divided-clock deadline");
            RunFor(1);
            Equal(bytes + 1, (uint)target.Bytes.Count, "the SPI word is delivered at 56 us of active time");
            Equal(0xc3, bus.ReadDoubleWord(address + Data), "the divided-clock transfer publishes the RX byte");
            Equal(frameComplete, bus.ReadDoubleWord(address + Status) & (frameComplete | transferComplete),
                "the frame completes while PCS remains asserted");
            RunFor(6999);
            Equal(releases, (uint)target.Transmissions, "PCS remains asserted one nanosecond before its deadline");
            RunFor(1);
            Equal(releases + 1, (uint)target.Transmissions, "PCS is released at 63 us of active time");
            Equal(transferComplete, bus.ReadDoubleWord(address + Status) & transferComplete, "PCS release signals TCIF");
            RunFor(3500); // Finish the inter-frame gap on the original clock.

            bus.WriteDoubleWord(address + Status, frameComplete | transferComplete);
            bus.WriteDoubleWord(address + Data, 0xa5);
            RunFor(2501); // Four completed functional cycles with the divisor of seven.
            bus.WriteDoubleWord(ipc, ClockRunning | divideByFive);
            RunFor(38_333);
            Equal(bytes + 1, (uint)target.Bytes.Count, "the SPI word is pending one nanosecond before the new deadline");
            RunFor(1);
            Equal(bytes + 2, (uint)target.Bytes.Count, "the new divider clocks the remaining 92 functional cycles");
            Equal(0x5a, bus.ReadDoubleWord(address + Data), "changing the divider preserves the in-flight data");
            bus.WriteDoubleWord(ipc, ClockRunning | SoftwareReset);
        }

        private static void CheckMasterByteSwap(IMachine machine, IBusController bus)
        {
            var target = (YuntuSPITestTarget)machine["sysbus.spi0.target0"];
            var firstByte = target.Bytes.Count;
            var address = Instances[0].BaseAddress;
            var ipc = IPCBase + 4 * (ulong)Instances[0].ClockIndex;
            const uint leastSignificantBitFirst = 1u << 23;

            bus.WriteDoubleWord(ipc, ClockRunning);
            bus.WriteDoubleWord(address + Clock, 10); // 1 MHz SCK
            bus.WriteDoubleWord(address + Control, 5);
            bus.WriteDoubleWord(address + TxConfig, ByteSwap | 39);
            bus.WriteDoubleWord(address + Data, 0x11223344);
            bus.WriteDoubleWord(address + Data, 0x55abcdef);
            bus.WriteDoubleWord(address + TxConfig, ByteSwap | leastSignificantBitFirst | 15);
            bus.WriteDoubleWord(address + Data, 0x12434324);
            RunFor(60000);
            var expectedBytes = new byte[] { 0x44, 0x33, 0x22, 0x11, 0x55, 0x48, 0xc2 };
            Equal((uint)expectedBytes.Length, (uint)(target.Bytes.Count - firstByte), "byte swap preserves the configured frame length");
            foreach(var value in expectedBytes)
            {
                Equal(value, target.Bytes[firstByte++], "master applies byte swap per word before bit ordering");
            }

            bus.WriteDoubleWord(address + TxConfig, 7);
            Equal(0xeeddccbb, bus.ReadDoubleWord(address + Data), "master stores the swapped full word in RX FIFO");
            Equal(0xaa000000, bus.ReadDoubleWord(address + Data), "master stores the swapped final octet in RX FIFO");
            Equal(0xedbc0000, bus.ReadDoubleWord(address + Data), "master reverses bit order before swapping RX bytes");
            bus.WriteDoubleWord(address + Data, 0x97);
            RunFor(10000);
            Equal(0x97, target.Bytes[firstByte], "clearing BSW restores the ordinary TX byte placement");
            Equal(0x68, bus.ReadDoubleWord(address + Data), "clearing BSW restores the ordinary RX byte placement");
            bus.WriteDoubleWord(ipc, ClockRunning | SoftwareReset);
        }

        private static void CheckSlaveByteSwap(IMachine machine, IBusController bus)
        {
            var spi = (YuntuSPI)machine["sysbus.spi4"];
            var address = Instances[4].BaseAddress;
            var ipc = IPCBase + 4 * (ulong)Instances[4].ClockIndex;
            const uint receiveMatchOnly = (3u << 16) | (1u << 7);
            const uint dataMatched = 1u << 7;

            bus.WriteDoubleWord(ipc, ClockRunning);
            bus.WriteDoubleWord(address + TxConfig, Mode3EightBits | ByteSwap);
            bus.WriteDoubleWord(address + Match0, 0x4b000000);
            bus.WriteDoubleWord(address + Control, receiveMatchOnly | 1);
            bus.WriteDoubleWord(address + Data, 0xc9123456);
            Equal(0xc9, spi.Transmit(0x4b), "slave selects the transmitted octet after swapping the FIFO word");
            spi.FinishTransmission();
            Equal(dataMatched, bus.ReadDoubleWord(address + Status) & dataMatched, "match compares the swapped RX word");
            Equal(0x4b000000, bus.ReadDoubleWord(address + Data), "slave stores the swapped RX word");
            bus.WriteDoubleWord(ipc, ClockRunning | SoftwareReset);
        }

        private static void CheckMasterDMA(IMachine machine, IBusController bus)
        {
            var target = (YuntuSPITestTarget)machine["sysbus.spi0.target0"];
            var transactions = (uint)target.Transmissions;
            var firstByte = target.Bytes.Count;
            var address = Instances[0].BaseAddress;
            var ipc = IPCBase + 4 * (ulong)Instances[0].ClockIndex;
            const uint frames = 6;
            const ulong source = 0x20001000, destination = 0x20001100;
            const ulong dma = 0x40008000;
            const ulong pllControl = 0x4007c020;
            const uint pllDividedByThree = 0x20501;
            var originalPll = bus.ReadDoubleWord(pllControl);
            for(uint i = 0; i < frames; i++)
            {
                bus.WriteByte(source + i, (byte)(0x70 + i));
                bus.WriteByte(destination + i, byte.MaxValue);
            }
            SetDMADescriptor(bus, dma + 0x400, address + Data, 0, destination, 1, frames);
            SetDMADescriptor(bus, dma + 0x420, source, 1, address + Data, 0, frames);
            bus.WriteDoubleWord(dma + 0x18, 3);

            bus.WriteDoubleWord(pllControl, 0xe0001); // 120 MHz PLL with this platform's reference.
            RunFor(820_000);
            bus.WriteDoubleWord(ipc, pllDividedByThree);
            bus.WriteDoubleWord(address + Clock, 0x01010102); // 10 MHz SCK, 50 ns setup/FMDLY/hold.
            bus.WriteDoubleWord(address + TxFifo, 2);
            const uint continuous = 1u << 21;
            // Opening the TX DMA request before loading the command would start with the reset frame size.
            bus.WriteDoubleWord(address + Control, 0x10000005);
            bus.WriteDoubleWord(address + TxConfig, continuous | 7);
            bus.WriteDoubleWord(address + Control, EnableWithDMA | 4);
            for(uint i = 0; i < frames; i++)
            {
                RunFor(799);
                Equal(i, (uint)(target.Bytes.Count - firstByte), "the next DMA octet stays pending until its final cycle");
                RunFor(1);
                Equal(i + 1, (uint)(target.Bytes.Count - firstByte), "DMA octets complete every 800 ns at 10 MHz");
            }
            Equal(transactions, (uint)target.Transmissions, "continuous DMA leaves PCS active");
            Equal(3, bus.ReadDoubleWord(dma + 0x24) & 3, "both master DMA descriptors completed");
            for(uint i = 0; i < frames; i++)
            {
                Equal(0x70 + i, target.Bytes[firstByte + (int)i], "TX DMA preserves buffer order");
                Equal(0x8f - i, bus.ReadByte(destination + i), "RX DMA preserves response order");
            }
            bus.WriteDoubleWord(address + TxConfig, 7);
            RunFor(49);
            Equal(transactions, (uint)target.Transmissions, "terminal command holds PCS through SCKPCS");
            RunFor(1);
            Equal(transactions + 1, (uint)target.Transmissions, "terminal command releases the DMA transfer");

            foreach(var (frameDelay, nextOctetTime) in new (uint, ulong)[] { (0, 775), (3, 850) })
            {
                bus.WriteDoubleWord(ipc, pllDividedByThree | SoftwareReset);
                bus.WriteDoubleWord(ipc, pllDividedByThree);
                bus.WriteDoubleWord(address + Clock, 0x01010002 | (frameDelay << 8));
                bus.WriteDoubleWord(address + Control, 5);
                bus.WriteDoubleWord(address + TxConfig, continuous | 7);
                firstByte = target.Bytes.Count;
                bus.WriteDoubleWord(address + Data, 0x42);
                bus.WriteDoubleWord(address + Data, 0x24);
                RunFor(800);
                Equal(0x42, target.Bytes[firstByte], "the first octet's cadence is independent of FMDLY");
                RunFor(nextOctetTime - 1);
                Equal((uint)(firstByte + 1), (uint)target.Bytes.Count, "FMDLY replaces the interframe half-cycle");
                RunFor(1);
                Equal(0x24, target.Bytes[firstByte + 1], "the following octet completes at the adjusted interval");
            }

            bus.WriteDoubleWord(ipc, pllDividedByThree | SoftwareReset);
            bus.WriteDoubleWord(ipc, pllDividedByThree);
            bus.WriteDoubleWord(address + Clock, 0x01010103); // 8 MHz SCK: 75 ns active, 50 ns idle.
            bus.WriteDoubleWord(address + Control, 5);
            bus.WriteDoubleWord(address + TxConfig, 7);
            firstByte = target.Bytes.Count;
            transactions = (uint)target.Transmissions;
            bus.WriteDoubleWord(address + Data, 0x58);
            RunFor(999); // PCSSCK (50 ns), seven complete periods (875 ns), then the active half (75 ns).
            Equal((uint)firstByte, (uint)target.Bytes.Count, "with an odd divider, the last edge waits through the longer active half-period");
            RunFor(1);
            Equal(0x58, target.Bytes[firstByte], "the last odd-divider SCK edge completes the transfer data");
            RunFor(49);
            Equal(transactions, (uint)target.Transmissions, "hold counts from the last edge with an odd divider");
            RunFor(1);
            Equal(transactions + 1, (uint)target.Transmissions, "PCS releases after the programmed hold");
            bus.WriteDoubleWord(ipc, pllDividedByThree | SoftwareReset);
            bus.WriteDoubleWord(pllControl, originalPll);
        }

        private static void SetDMADescriptor(IBusController bus, ulong descriptor,
            ulong source, uint sourceStep, ulong destination, uint destinationStep, uint frames,
            uint options = 8, uint nextDescriptor = 0, uint accessSizeShift = 0)
        {
            bus.WriteDoubleWord(descriptor, (uint)source);
            bus.WriteDoubleWord(descriptor + 4, sourceStep | (accessSizeShift << 24) | (accessSizeShift << 16));
            bus.WriteDoubleWord(descriptor + 8, 1u << (int)accessSizeShift);
            bus.WriteDoubleWord(descriptor + 0xc, 0);
            bus.WriteDoubleWord(descriptor + 0x10, (uint)destination);
            bus.WriteDoubleWord(descriptor + 0x14, (frames << 16) | destinationStep);
            bus.WriteDoubleWord(descriptor + 0x18, nextDescriptor);
            bus.WriteDoubleWord(descriptor + 0x1c, (frames << 16) | options);
        }

        private static void CheckMasterReceiveOnly(IMachine machine, IBusController bus)
        {
            var target = (YuntuSPITestTarget)machine["sysbus.spi0.target0"];
            var firstByte = target.Bytes.Count;
            var spi = ConfigureMasterForPinCheck(bus, 0, 0x05020204);
            const uint divideByTwo = 1u << 27, maskTransmit = 1u << 18;
            const uint frame8 = 7, frame15 = 14;

            bus.WriteDoubleWord(spi + TxConfig, divideByTwo | frame8);
            bus.WriteDoubleWord(spi + Data, 0xfe);
            bus.WriteDoubleWord(spi + TxConfig, divideByTwo | maskTransmit | frame8);
            bus.WriteDoubleWord(spi + TxConfig, divideByTwo | maskTransmit | frame15);
            bus.WriteDoubleWord(spi + TxConfig, divideByTwo | frame8);
            bus.WriteDoubleWord(spi + Data, 0x39);
            Equal(FifoSize | (4u << 8), bus.ReadDoubleWord(spi + TxFifo), "commands queue behind a frame already shifting");

            RunFor(10000);
            Equal(0x01, bus.ReadDoubleWord(spi + Data), "earlier TX frame retains its response");
            Equal(divideByTwo | maskTransmit | frame8, bus.ReadDoubleWord(spi + TxConfig), "first receive-only command starts its frame");
            Equal(FifoSize | (3u << 8), bus.ReadDoubleWord(spi + TxFifo), "first receive-only frame leaves later FIFO entries pending");
            RunFor(7499);
            Equal(FifoSize, bus.ReadDoubleWord(spi + RxFifo), "receive-only frame remains pending one nanosecond before completion");
            RunFor(1);
            Equal(divideByTwo | frame8, bus.ReadDoubleWord(spi + TxConfig), "MSKTX clears when the first frame completes");
            Equal(FifoSize | (1u << 8), bus.ReadDoubleWord(spi + RxFifo), "receive-only clocks enqueue a response");
            Equal(0, bus.ReadDoubleWord(spi + Data), "device replies to the idle line during receive-only clocks");

            RunFor(1500);
            Equal(divideByTwo | maskTransmit | frame15, bus.ReadDoubleWord(spi + TxConfig), "second receive-only command starts independently");
            Equal(FifoSize | (2u << 8), bus.ReadDoubleWord(spi + TxFifo), "receive-only does not consume the queued normal data");
            RunFor(15000);
            Equal(FifoSize | (1u << 8), bus.ReadDoubleWord(spi + RxFifo), "15-bit receive-only frame publishes one RX word");
            Equal(0, bus.ReadDoubleWord(spi + Data), "masked partial octet also leaves the virtual data line idle");
            RunFor(11000);
            Equal(0xc6, bus.ReadDoubleWord(spi + Data), "normal output resumes after the queued receive-only frames");

            var bytes = new byte[] { 0xfe, 0xff, 0xff, 0xff, 0x39 };
            Equal((uint)bytes.Length, (uint)(target.Bytes.Count - firstByte), "all command FIFO frames reach the target in order");
            foreach(var value in bytes)
            {
                Equal(value, target.Bytes[firstByte++], "master presents idle TX data only for receive-only clocks");
            }
        }

        private static void CheckMasterHalfDuplex(IMachine machine, IBusController bus)
        {
            var target = (YuntuSPITestTarget)machine["sysbus.spi0.target0"];
            var spi = ConfigureMasterForPinCheck(bus, 0, 0x05020204);
            var firstByte = target.Bytes.Count;
            var firstRelease = target.Transmissions;
            const uint divideByTwo = 1u << 27, dual = 1u << 16, quad = 2u << 16;
            const uint maskTransmit = 1u << 18, maskReceive = 1u << 19, chipSelectAsData = 1u << 15;
            const uint frame8 = 7, frame16 = 15, frameComplete = 8;

            bus.WriteDoubleWord(spi + TxConfig, divideByTwo | dual | maskReceive | frame16);
            bus.WriteDoubleWord(spi + Data, 0x31b6);
            RunFor(7999);
            Equal((uint)firstByte, (uint)target.Bytes.Count, "dual TX remains pending before the eighth SCK period");
            Equal(0, bus.ReadDoubleWord(spi + Status) & frameComplete, "dual TX FCIF remains clear before the last edge");
            RunFor(1);
            Equal((uint)(firstByte + 2), (uint)target.Bytes.Count, "dual TX presents two octets after eight clocks");
            Equal(0x31, target.Bytes[firstByte++], "dual TX preserves the first octet");
            Equal(0xb6, target.Bytes[firstByte++], "dual TX preserves the second octet");
            Equal(frameComplete, bus.ReadDoubleWord(spi + Status) & frameComplete, "dual TX asserts FCIF");
            Equal(FifoSize, bus.ReadDoubleWord(spi + RxFifo), "MSKRX keeps the dual TX reply out of RX FIFO");
            RunFor(999);
            Equal((uint)firstRelease, (uint)target.Transmissions, "dual TX retains PCS during SCKPCS");
            RunFor(1);
            Equal((uint)(firstRelease + 1), (uint)target.Transmissions, "dual TX releases PCS after SCKPCS");
            RunFor(500);

            bus.WriteDoubleWord(spi + TxConfig, divideByTwo | dual | maskTransmit | frame16);
            RunFor(7999);
            Equal(FifoSize, bus.ReadDoubleWord(spi + RxFifo), "dual RX stays queued until the eighth SCK period");
            RunFor(1);
            Equal(0xff, target.Bytes[firstByte++], "dual RX presents idle TX bits in the first octet");
            Equal(0xff, target.Bytes[firstByte], "dual RX presents idle TX bits in the second octet");
            Equal(FifoSize | (1u << 8), bus.ReadDoubleWord(spi + RxFifo), "dual RX publishes a single FIFO word");
            Equal(0, bus.ReadDoubleWord(spi + Data), "dual RX receives two zero octets from the inverting peer");
            Equal(divideByTwo | dual | frame16, bus.ReadDoubleWord(spi + TxConfig), "dual RX clears MSKTX at completion");
            RunFor(1500);

            SelectPad(bus, PinControlB, 3, 0);
            bus.WriteDoubleWord(spi + TxConfig, divideByTwo | dual | maskTransmit | frame8);
            RunFor(4000);
            Equal(0xff, bus.ReadDoubleWord(spi + Data), "an incomplete dual data route reads idle");
            RunFor(1500);
            SelectPad(bus, PinControlB, 3, 3);

            bus.WriteDoubleWord(spi + Control, 4);
            bus.WriteDoubleWord(spi + Control, 5 | chipSelectAsData);
            bus.WriteDoubleWord(spi + TxConfig, divideByTwo | quad | maskTransmit | frame8);
            RunFor(1999);
            Equal(FifoSize, bus.ReadDoubleWord(spi + RxFifo), "quad RX stays pending before the second SCK period");
            RunFor(1);
            Equal(FifoSize | (1u << 8), bus.ReadDoubleWord(spi + RxFifo), "quad RX enqueues one word after two clocks");
            Equal(0xff, bus.ReadDoubleWord(spi + Data), "quad RX samples idle when all four lanes cannot be routed on LQFP64");
            Equal(divideByTwo | quad | frame8, bus.ReadDoubleWord(spi + TxConfig), "quad RX clears MSKTX at completion");
            RunFor(1500);
        }

        private static void CheckMasterReceiveFifoStall(IMachine machine, IBusController bus)
        {
            var target = (YuntuSPITestTarget)machine["sysbus.spi0.target0"];
            var spi = ConfigureMasterForPinCheck(bus, 0, 0x05020204);
            var firstByte = target.Bytes.Count;
            var firstRelease = target.Transmissions;
            const uint divideByTwo = 1u << 27, maskReceive = 1u << 19;
            const uint frameComplete = 8, transferComplete = 16, receiveOverflow = 64, busy = 1u << 18;
            const uint statusMask = frameComplete | transferComplete | receiveOverflow | busy;
            const uint fifoFull = FifoSize | (4u << 8), fifoOneWord = FifoSize | (1u << 8);

            bus.WriteDoubleWord(spi + TxConfig, divideByTwo | 135); // Four 32-bit words and an 8-bit tail.
            bus.WriteDoubleWord(spi + Data, 0x01020304);
            bus.WriteDoubleWord(spi + Data, 0x11121314);
            bus.WriteDoubleWord(spi + Data, 0x21222324);
            bus.WriteDoubleWord(spi + Data, 0x31323334);
            bus.WriteDoubleWord(spi + Data, 0x5c);
            RunFor(128000);
            Equal(fifoFull, bus.ReadDoubleWord(spi + RxFifo), "four completed master words fill the RX FIFO");
            RunFor(10000);
            Equal(16, (uint)(target.Bytes.Count - firstByte), "full master RX FIFO defers the final octet");
            Equal(fifoOneWord, bus.ReadDoubleWord(spi + TxFifo), "deferred octet stays in the TX FIFO");
            Equal(busy, bus.ReadDoubleWord(spi + Status) & statusMask, "stalled frame remains busy without completion or overflow");
            Equal(0, (uint)(target.Transmissions - firstRelease), "PCS stays asserted while the master waits");

            Equal(0xfefdfcfb, bus.ReadDoubleWord(spi + Data), "reading the oldest RX word makes space");
            RunFor(7999);
            Equal(16, (uint)(target.Bytes.Count - firstByte), "resumed tail still waits for its last SCK cycle");
            RunFor(1);
            Equal(17, (uint)(target.Bytes.Count - firstByte), "resumed tail shifts exactly once");
            Equal(0x5c, target.Bytes[firstByte + 16], "resumed tail carries the pending TX data");
            Equal(fifoFull, bus.ReadDoubleWord(spi + RxFifo), "resumed tail fills the freed RX slot");
            Equal(frameComplete | busy, bus.ReadDoubleWord(spi + Status) & statusMask, "resumed tail completes the frame before PCS release");
            RunFor(1500);
            Equal(frameComplete | transferComplete, bus.ReadDoubleWord(spi + Status) & statusMask, "PCS release completes the resumed transaction");
            bus.WriteDoubleWord(spi + Status, frameComplete | transferComplete);

            bus.WriteDoubleWord(spi + TxConfig, divideByTwo | maskReceive | 7);
            bus.WriteDoubleWord(spi + Data, 0x6d);
            RunFor(8000);
            Equal(18, (uint)(target.Bytes.Count - firstByte), "MSKRX allows a new frame with the RX FIFO full");
            Equal(0x6d, target.Bytes[firstByte + 17], "masked frame sends the next TX octet");
            Equal(fifoFull, bus.ReadDoubleWord(spi + RxFifo), "MSKRX preserves the already full RX FIFO");
            Equal(frameComplete | busy, bus.ReadDoubleWord(spi + Status) & statusMask, "masked frame finishes without RX overflow");
            RunFor(1500);

            bus.WriteDoubleWord(spi + TxConfig, divideByTwo | 7);
            bus.WriteDoubleWord(spi + Data, 0x7e);
            RunFor(10000);
            Equal(fifoOneWord, bus.ReadDoubleWord(spi + TxFifo), "another receive-enabled word waits for space");
            bus.WriteDoubleWord(spi + RxFifo, 1u << 15);
            RunFor(8000);
            Equal(fifoOneWord, bus.ReadDoubleWord(spi + RxFifo), "RX FIFO reset unblocks reception of the waiting word");
            Equal(0x81, bus.ReadDoubleWord(spi + Data), "new RX data replaces discarded FIFO contents after reset");
            RunFor(1500);
        }

        private static void CheckMasterReceiveWhileTransmitFifoEmpty(IMachine machine, IBusController bus)
        {
            var master = (YuntuSPI)machine["sysbus.spi0"];
            var target = (YuntuSPITestTarget)machine["sysbus.spi0.target0"];
            var spi = ConfigureMasterForPinCheck(bus, 0, 0x05020204);
            var ipc = IPCBase + 4 * (ulong)Instances[0].ClockIndex;
            var bytes = target.Bytes.Count;
            var releases = target.Transmissions;
            const uint command40 = (1u << 27) | 39, command8 = (1u << 27) | 7;
            const uint frameComplete = 8, transferComplete = 16, busy = 1u << 18;
            const uint fifoOneWord = FifoSize | (1u << 8);

            bus.WriteDoubleWord(spi + InterruptEnable, ReceiveReady);
            bus.WriteDoubleWord(spi + TxConfig, command40);
            bus.WriteDoubleWord(spi + Data, 0x11223344);
            RunFor(32000);
            Equal((uint)(bytes + 4), (uint)target.Bytes.Count, "the first word shifted out before TX ran dry");
            Equal(busy, bus.ReadDoubleWord(spi + Status) & (busy | frameComplete), "PCS stays selected while the rest of the frame waits");
            Equal(1, master.ReceiveDataTrigger.IsSet ? 1u : 0u, "RX_DATA marks the last sampled bit before FIFO publication");
            Equal(FifoSize, bus.ReadDoubleWord(spi + RxFifo), "a stalled intermediate word is still in the shifter");
            Equal(0, master.IRQ.IsSet ? 1u : 0u, "the pending word has not crossed the RX watermark");
            RunFor(1000);
            Equal(0, master.ReceiveDataTrigger.IsSet ? 1u : 0u, "the word trigger still lasts one SCK period");

            bus.WriteDoubleWord(ipc, ClockStopped);
            bus.WriteDoubleWord(spi + Data, 0x56);
            Equal(FifoSize, bus.ReadDoubleWord(spi + RxFifo), "clock gating delays the TX reload and the pending RX word");
            bus.WriteDoubleWord(ipc, ClockRunning);
            Equal(fifoOneWord, bus.ReadDoubleWord(spi + RxFifo), "reloading TX makes the pending word available");
            Equal(1, master.IRQ.IsSet ? 1u : 0u, "publication asserts the RX watermark IRQ");
            Equal(0xeeddccbb, bus.ReadDoubleWord(spi + Data), "the first received word is preserved across the pause");
            RunFor(7999);
            Equal((uint)(bytes + 4), (uint)target.Bytes.Count, "the tail needs a full eight clocks after the pause");
            RunFor(1);
            Equal(0xa9, bus.ReadDoubleWord(spi + Data), "the last byte publishes at the frame boundary");
            RunFor(1500);
            Equal((uint)(releases + 1), (uint)target.Transmissions, "the resumed frame releases PCS once");

            bus.WriteDoubleWord(spi + Status, frameComplete | transferComplete);
            bus.WriteDoubleWord(spi + TxConfig, command40);
            bus.WriteDoubleWord(spi + Data, 0x10203040);
            RunFor(32000);
            Equal(FifoSize, bus.ReadDoubleWord(spi + RxFifo), "an incomplete frame can wait with RX still empty");
            bus.WriteDoubleWord(spi + TxConfig, command8);
            Equal(0xefdfcfbf, bus.ReadDoubleWord(spi + Data), "a command ending the frame publishes the previously shifted word");
            RunFor(1500);
            Equal((uint)(bytes + 9), (uint)target.Bytes.Count, "the terminal command produces no extra clocks");

            bus.WriteDoubleWord(spi + TxConfig, command40);
            bus.WriteDoubleWord(spi + Data, 0x11223344);
            RunFor(32000);
            Equal(FifoSize, bus.ReadDoubleWord(spi + RxFifo), "the last word is still pending when IPC resets SPI");
            spi = ConfigureMasterForPinCheck(bus, 0, 0x05020204);
            bus.WriteDoubleWord(spi + TxConfig, command8);
            Equal(0xc3, TransferMasterByte(bus, spi, 0x3c), "reset discards the pending shifter word before a fresh transfer");
            Equal(FifoSize, bus.ReadDoubleWord(spi + RxFifo), "no old data arrives after re-enabling the reset master");
            bus.WriteDoubleWord(NvicClearPending, 1u << 26);
        }

        private static void CheckMasterContinuingCommand(IMachine machine, IBusController bus)
        {
            var target = (YuntuSPITestTarget)machine["sysbus.spi0.target0"];
            var otherTarget = (YuntuSPITestTarget)machine["sysbus.spi0.target1"];
            var firstByte = target.Bytes.Count;
            var otherBytes = (uint)otherTarget.Bytes.Count;
            var releases = (uint)target.Transmissions;
            var spi = ConfigureMasterForPinCheck(bus, 0, 0x05020504); // 500 ns of FMDLY beyond the idle half-cycle.
            const uint divideByTwo = 1u << 27, continuous = 1u << 21, continuingCommand = 1u << 20;
            const uint frame8 = 7, frame16 = 15, lsbFirst = 1u << 23;
            const uint differentUpperByte = (3u << 30) | (2u << 27) | (1u << 24);
            const uint txWatermark = 1, transmitReady = 2, firstCommand = divideByTwo | continuous | frame8;

            bus.WriteDoubleWord(spi + TxFifo, txWatermark);
            bus.WriteDoubleWord(spi + TxConfig, firstCommand);
            bus.WriteDoubleWord(spi + Data, 0x12);
            var continuingFields = lsbFirst | continuous | continuingCommand | frame16;
            bus.WriteDoubleWord(spi + TxConfig, differentUpperByte | continuingFields);
            bus.WriteDoubleWord(spi + Data, 0x3469);
            RunFor(7999);
            Equal(firstCommand, bus.ReadDoubleWord(spi + TxConfig), "the current command remains active before its last SCK pulse");
            Equal(FifoSize | (2u << 8) | txWatermark, bus.ReadDoubleWord(spi + TxFifo), "the command and next word both occupy FIFO slots");
            Equal(0, bus.ReadDoubleWord(spi + Status) & transmitReady, "two pending entries are above the TX watermark");
            RunFor(1);
            Equal(divideByTwo | continuingFields, bus.ReadDoubleWord(spi + TxConfig), "the last SCK pulse updates only the low 24 command bits");
            Equal(FifoSize | (1u << 8) | txWatermark, bus.ReadDoubleWord(spi + TxFifo), "the next data word stays queued through FMDLY");
            Equal(transmitReady, bus.ReadDoubleWord(spi + Status) & transmitReady, "consuming the command crosses the TX watermark at frame end");
            RunFor(499);
            Equal(FifoSize | (1u << 8) | txWatermark, bus.ReadDoubleWord(spi + TxFifo), "the next word waits through the last cycle of FMDLY");
            RunFor(1);
            Equal(FifoSize | txWatermark, bus.ReadDoubleWord(spi + TxFifo), "the next word loads after FMDLY");
            RunFor(16500);
            Equal(releases, (uint)target.Transmissions, "continuing command retains the selected device");
            Equal(otherBytes, (uint)otherTarget.Bytes.Count, "continuing command cannot change PCS");
            Equal((uint)(firstByte + 3), (uint)target.Bytes.Count, "continuing command preserves the original SCK rate");
            Equal(0x12, target.Bytes[firstByte], "earlier frame keeps its original format");
            Equal(0x96, target.Bytes[firstByte + 1], "continuing command applies the new bit order");
            Equal(0x2c, target.Bytes[firstByte + 2], "continuing command applies the new frame width");

            bus.WriteDoubleWord(spi + TxConfig, divideByTwo | continuous | frame8);
            bus.WriteDoubleWord(spi + Data, 0x57);
            RunFor(999);
            Equal(releases, (uint)target.Transmissions, "new selection waits for release timing");
            RunFor(1);
            Equal(releases + 1, (uint)target.Transmissions, "CONTC clear ends the prior selection even if CONT is set");
            RunFor(9000);
            Equal(0x57, target.Bytes[firstByte + 3], "new continuous transmission uses its own command");
            bus.WriteDoubleWord(spi + TxConfig, divideByTwo | frame8);
            RunFor(1500);
            Equal(releases + 2, (uint)target.Transmissions, "terminal command closes the new selection");
        }

        private static void CheckMasterNewCommandAtWordBoundary(IMachine machine, IBusController bus)
        {
            var target = (YuntuSPITestTarget)machine["sysbus.spi0.target0"];
            var firstByte = target.Bytes.Count;
            var releases = (uint)target.Transmissions;
            var spi = ConfigureMasterForPinCheck(bus, 0, 0x05020204);
            const uint divideByTwo = 1u << 27, frame8 = 7, frame40 = 39, frameComplete = 8;

            bus.WriteDoubleWord(spi + TxConfig, divideByTwo | frame40);
            bus.WriteDoubleWord(spi + Data, 0x11223344);
            bus.WriteDoubleWord(spi + TxConfig, divideByTwo | frame8);
            bus.WriteDoubleWord(spi + Data, 0x55);
            RunFor(32000);
            Equal(frameComplete, bus.ReadDoubleWord(spi + Status) & frameComplete, "new command terminates the incomplete frame at its word boundary");
            Equal((uint)(firstByte + 4), (uint)target.Bytes.Count, "queued command never shifts out as the final data byte");
            RunFor(1000);
            Equal(releases + 1, (uint)target.Transmissions, "incomplete frame releases PCS after SCKPCS");
            RunFor(9000);
            Equal(0x55, target.Bytes[firstByte + 4], "new frame sends its own FIFO data");
            Equal(0xeeddccbb, bus.ReadDoubleWord(spi + Data), "old frame still publishes the word already shifted");
            Equal(0xaa, bus.ReadDoubleWord(spi + Data), "new frame publishes a separate RX word");
        }

        private static void CheckFrameTriggers(IMachine machine, IBusController bus)
        {
            var port = (YuntuGPIO)machine["sysbus.gpioa"];
            const ulong tmuClock = 0x4007d120, tmuOut0 = 0x40048004, pa1 = 0x40012004;
            const uint frameComplete = 8, transferComplete = 16;
            uint risingEdges = 0;
            bool previousLevel = false;
            uint OutputLevel() => port.IsDrivingHigh(1) ? 1u : 0u;
            void CountRisingEdge(uint level)
            {
                var high = (level & 2) != 0;
                if(high && !previousLevel) risingEdges++;
                previousLevel = high;
            }

            bus.WriteDoubleWord(tmuClock, 1);
            bus.WriteDoubleWord(pa1, 7u << 8); // TMU OUT0 drives PA1.
            previousLevel = OutputLevel() != 0;
            port.OutputsChanged += CountRisingEdge;
            try
            {
                for(var number = 0; number < Instances.Length; number++)
                {
                    var instance = Instances[number];
                    var address = instance.BaseAddress;
                    var ipc = IPCBase + 4 * (ulong)instance.ClockIndex;
                    var slave = (YuntuSPI)machine[$"sysbus.spi{number}"];
                    bus.WriteDoubleWord(ipc, ClockRunning | SoftwareReset);
                    bus.WriteDoubleWord(tmuOut0, instance.FrameTrigger);
                    bus.WriteDoubleWord(ipc, ClockRunning);
                    bus.WriteDoubleWord(address + TxConfig, Mode3EightBits);
                    bus.WriteDoubleWord(address + Control, 1);
                    slave.Transmit(0xa5);
                    Equal((uint)number, risingEdges, $"SPI{number} slave keeps FRAME low under active PCS");
                    bus.WriteDoubleWord(address + Status, frameComplete);
                    slave.FinishTransmission();
                    slave.FinishTransmission();
                    Equal((uint)number + 1, risingEdges, $"SPI{number} slave raises FRAME once on PCS release");
                    bus.WriteDoubleWord(address + Status, transferComplete);
                    Equal(1, OutputLevel(), $"SPI{number} FRAME stays high after clearing completion status");
                    slave.Transmit(0x56);
                    Equal(0, OutputLevel(), $"SPI{number} FRAME returns low on the next selection");
                }

                var master = Instances[0];
                var masterAddress = master.BaseAddress;
                var masterClock = IPCBase + 4 * (ulong)master.ClockIndex;
                const uint masterCommand = (1u << 27) | 7, holdSelect = 1u << 21;
                bus.WriteDoubleWord(tmuOut0, master.FrameTrigger);
                bus.WriteDoubleWord(masterClock, ClockRunning | SoftwareReset);
                risingEdges = 0;
                bus.WriteDoubleWord(masterClock, ClockRunning);
                bus.WriteDoubleWord(masterAddress + Clock, 0x05020204); // 1 MHz, 500 ns setup, 1 us hold.
                bus.WriteDoubleWord(masterAddress + Control, 5);
                bus.WriteDoubleWord(masterAddress + TxConfig, masterCommand);
                bus.WriteDoubleWord(masterAddress + Data, 0x45);
                RunFor(8999);
                Equal(frameComplete, bus.ReadDoubleWord(masterAddress + Status) & (frameComplete | transferComplete),
                    "master shift completes before PCS release");
                Equal(0, risingEdges, "SPI master FRAME stays inactive for SCKPCS");
                RunFor(1);
                Equal(1, risingEdges, "SPI master FRAME fires exactly at PCS release");

                bus.WriteDoubleWord(masterAddress + TxConfig, masterCommand | holdSelect);
                bus.WriteDoubleWord(masterAddress + Data, 0x12);
                bus.WriteDoubleWord(masterAddress + Data, 0x34);
                RunFor(499);
                Equal(1, OutputLevel(), "master FRAME stays high through the PCS-inactive part of FMDLY");
                RunFor(1);
                Equal(0, OutputLevel(), "master FRAME falls as the next PCS asserts");
                RunFor(19500);
                Equal(1, risingEdges, "continuous PCS keeps FRAME low between words");
                bus.WriteDoubleWord(masterAddress + TxConfig, masterCommand);
                RunFor(999);
                Equal(1, risingEdges, "terminal command observes the last SCKPCS delay");
                RunFor(1);
                Equal(2, risingEdges, "terminal command releases continuous PCS and raises FRAME");
                Equal(1, OutputLevel(), "FRAME stays asserted after the continuous transfer");

                bus.WriteDoubleWord(masterClock, ClockRunning | SoftwareReset);
                Equal(0, OutputLevel(), "SPI reset clears an asserted FRAME signal");

                bus.WriteDoubleWord(masterClock, ClockRunning);
                bus.WriteDoubleWord(masterAddress + Clock, 0x05020204);
                bus.WriteDoubleWord(masterAddress + Control, 5);
                bus.WriteDoubleWord(masterAddress + TxConfig, masterCommand);
                bus.WriteDoubleWord(masterAddress + Data, 0x67);
                RunFor(8000);
                bus.WriteDoubleWord(masterClock, ClockRunning | SoftwareReset);
                RunFor(1000);
                Equal(2, risingEdges, "software reset aborts the selection without a FRAME rising edge");

                var controller = (YuntuSPI)machine["sysbus.spi0"];
                risingEdges = 0;
                bus.WriteDoubleWord(masterClock, ClockRunning);
                bus.WriteDoubleWord(masterAddress + Clock, 0x05020204);
                bus.WriteDoubleWord(masterAddress + InterruptEnable, transferComplete);
                bus.WriteDoubleWord(masterAddress + Control, 5);
                bus.WriteDoubleWord(masterAddress + TxConfig, masterCommand);
                bus.WriteDoubleWord(masterAddress + Data, 0x0f);
                bus.WriteDoubleWord(masterAddress + Data, 0x1e);
                RunFor(9000);
                Equal(1, risingEdges, "PCS release raises FRAME with another word still in the TX FIFO");
                Equal(0, bus.ReadDoubleWord(masterAddress + Status) & transferComplete, "the first release does not complete the queue");
                Equal(0, controller.IRQ.IsSet ? 1u : 0u, "TCIE leaves IRQ low during the inter-frame interval");
                Equal(0xf0, bus.ReadDoubleWord(masterAddress + Data), "the first queued word already shifted correctly");
                RunFor(9499);
                Equal(1, risingEdges, "second transfer holds PCS until SCKPCS ends");
                Equal(0, bus.ReadDoubleWord(masterAddress + Status) & transferComplete, "empty TX FIFO alone does not set TCIF during hold");
                RunFor(1);
                Equal(2, risingEdges, "second PCS release also raises FRAME");
                Equal(transferComplete, bus.ReadDoubleWord(masterAddress + Status) & transferComplete, "TCIF marks the final release with an empty queue");
                Equal(1, controller.IRQ.IsSet ? 1u : 0u, "the final release asserts the TCIE interrupt");
                Equal(0xe1, bus.ReadDoubleWord(masterAddress + Data), "the second queued word shifted correctly");
                bus.WriteDoubleWord(masterAddress + Status, transferComplete);
                RunFor(500);
                Equal(0, bus.ReadDoubleWord(masterAddress + Status) & transferComplete, "acknowledged TCIF stays clear after the idle gap");

                bus.WriteDoubleWord(masterAddress + TxConfig, masterCommand | holdSelect);
                bus.WriteDoubleWord(masterAddress + Data, 0x2d);
                bus.WriteDoubleWord(masterAddress + TxConfig, masterCommand);
                RunFor(9000);
                Equal(3, risingEdges, "a terminal command releases PCS and raises FRAME");
                Equal(FifoSize | (1u << 8), bus.ReadDoubleWord(masterAddress + TxFifo), "the terminal command still occupies one FIFO entry");
                Equal(0, bus.ReadDoubleWord(masterAddress + Status) & transferComplete, "TCIF waits for the terminal command to drain");
                RunFor(500);
                Equal(transferComplete, bus.ReadDoubleWord(masterAddress + Status) & transferComplete, "draining the terminal command completes the transfer");
                Equal(3, risingEdges, "draining the terminal command does not create another PCS release");
                Equal(0xd2, bus.ReadDoubleWord(masterAddress + Data), "the continuous word shifted correctly");
            }
            finally
            {
                port.OutputsChanged -= CountRisingEdge;
                bus.WriteDoubleWord(tmuOut0, 0);
            }
        }

        private static void CheckMasterPinMux(IMachine machine, IBusController bus)
        {
            var target = (YuntuSPITestTarget)machine["sysbus.spi0.target0"];
            var spi = ConfigureMasterForPinCheck(bus, 0, 0x0202020a);
            const uint frameComplete = 8, transferComplete = 16, busy = 1u << 18;
            const uint timingStatus = frameComplete | transferComplete | busy;

            var bytes = target.Bytes.Count;
            SelectPad(bus, PinControlB, 0, 0);
            Equal(0xff, TransferMasterByte(bus, spi, 0x12), "master shifts idle input without selected PCS");
            Equal((uint)bytes, (uint)target.Bytes.Count, "unselected PCS suppresses the device transfer");
            Equal(transferComplete, bus.ReadDoubleWord(spi + Status) & transferComplete, "unselected PCS still completes master internally");
            SelectPad(bus, PinControlB, 0, 3);
            bus.WriteDoubleWord(spi + Status, frameComplete | transferComplete);
            SelectPad(bus, PinControlB, 2, 0);
            bus.WriteDoubleWord(spi + Data, 0x12);
            RunFor(10000);
            Equal(busy, bus.ReadDoubleWord(spi + Status) & timingStatus, "a missing SCK feedback pad keeps the master busy");
            Equal(FifoSize, bus.ReadDoubleWord(spi + RxFifo), "missing SCK feedback leaves the RX FIFO empty");
            Equal((uint)bytes, (uint)target.Bytes.Count, "the target receives no data without SCK feedback");
            SelectPad(bus, PinControlB, 2, 3);
            RunFor(3000);
            SelectPad(bus, PinControlD, 15, 4);
            RunFor(10000);
            Equal(busy, bus.ReadDoubleWord(spi + Status) & timingStatus, "two SCK feedback routes pause the active transfer");
            Equal((uint)bytes, (uint)target.Bytes.Count, "ambiguous SCK feedback leaves the target waiting");
            SelectPad(bus, PinControlB, 2, 0);
            RunFor(4749);
            Equal((uint)bytes, (uint)target.Bytes.Count, "the transfer preserves its remaining cycles after remuxing SCK");
            RunFor(1);
            Equal(0x12, target.Bytes[bytes++], "one valid SCK feedback pad resumes the pending frame");
            Equal(0xed, bus.ReadDoubleWord(spi + Data), "the resumed frame stores the original response");
            RunFor(500);
            SelectPad(bus, PinControlD, 15, 0);
            SelectPad(bus, PinControlB, 2, 3);

            SelectPad(bus, PinControlB, 3, 0);
            Equal(0xff, TransferMasterByte(bus, spi, 0x12), "unselected SIN isolates the RX shifter");
            Equal(0x12, target.Bytes[bytes++], "unselected SIN preserves device TX data");
            SelectPad(bus, PinControlB, 3, 3);
            SelectPad(bus, PinControlB, 1, 0);
            Equal(0, TransferMasterByte(bus, spi, 0x34), "selected SIN still receives the device response");
            Equal(0xff, target.Bytes[bytes++], "unselected SOUT presents the virtual line's idle bits");
            bus.WriteDoubleWord(spi + Control, 5 | (3u << 8)); // PINCFG turns SIN into the output.
            Equal(0xff, TransferMasterByte(bus, spi, 0x56), "swapped PINCFG reads from the disconnected SOUT");
            Equal(0x56, target.Bytes[bytes++], "swapped PINCFG sends through the connected SIN");
            bus.WriteDoubleWord(spi + Control, 5);
            SelectPad(bus, PinControlB, 1, 3);

            SelectPad(bus, PinControlB, 2, 0);
            SelectPad(bus, PinControlB, 3, 0);
            SelectPad(bus, PinControlD, 15, 4);
            SelectPad(bus, PinControlD, 16, 4);
            Equal(0xa6, TransferMasterByte(bus, spi, 0x59), "SPI0 alternate SCK and SIN use PD15 and PD16 ALT4");
            Equal(0x59, target.Bytes[bytes++], "SPI0 continues exchanging bytes over alternate SCK and SIN");

            var releases = (uint)target.Transmissions;
            bus.WriteDoubleWord(spi + TxConfig, (1u << 21) | 7);
            Equal(0x87, TransferMasterByte(bus, spi, 0x78), "master selects the native child for continuous PCS");
            Equal(releases, (uint)target.Transmissions, "continuous PCS leaves the device selected");
            SelectPad(bus, PinControlB, 0, 0);
            Equal(releases + 1, (uint)target.Transmissions, "remuxing the last PCS pad immediately closes device select");
            Equal(0xff, TransferMasterByte(bus, spi, 0x9a), "master continues shifting while PCS is remuxed");
            Equal((uint)bytes + 1, (uint)target.Bytes.Count, "subsequent words reach only selected devices");
        }

        private static void CheckMasterClockFeedbackTie(IMachine machine, IBusController bus)
        {
            var pads = (YuntuSPIPads)machine["sysbus.spiPads"];
            var target = (YuntuSPITestTarget)machine["sysbus.spi0.target0"];
            var spi = ConfigureMasterForPinCheck(bus, 0, 0x0202020a);
            var bytes = target.Bytes.Count;
            const int portB = 1, clockPin = 2;
            const uint frameComplete = 8, transferComplete = 16, busy = 1u << 18;
            const uint timingStatus = frameComplete | transferComplete | busy, clockPolarity = 1u << 31;

            SelectPad(bus, PinControlB, 0, 3);
            SelectPad(bus, PinControlB, 2, 3);
            SelectPad(bus, PinControlB, 3, 3);
            SelectPad(bus, PinControlD, 15, 0);
            SelectPad(bus, PinControlD, 16, 0);
            SelectPad(bus, PinControlE, 0, 0);
            try
            {
                bus.WriteDoubleWord(spi + Data, 0x5c);
                RunFor(3000);
                pads.SetClockPadTied(portB, clockPin, true);
                RunFor(10000);
                Equal(busy, bus.ReadDoubleWord(spi + Status) & timingStatus, "tied SCK stops feedback while transfer stays busy");
                Equal(FifoSize, bus.ReadDoubleWord(spi + RxFifo), "tied SCK delays publication to RX FIFO");
                Equal((uint)bytes, (uint)target.Bytes.Count, "tied SCK leaves the virtual word in flight");

                SelectPad(bus, PinControlD, 15, 4);
                RunFor(10000);
                Equal(busy, bus.ReadDoubleWord(spi + Status) & timingStatus, "the tied SCK route still counts as a selected pad");
                SelectPad(bus, PinControlB, clockPin, 0);
                RunFor(4749);
                Equal((uint)bytes, (uint)target.Bytes.Count, "alternate pad resumes with the unspent shift time");
                RunFor(1);
                Equal((uint)(bytes + 1), (uint)target.Bytes.Count, "alternate untied pad lets the first word complete");
                Equal(0x5c, target.Bytes[bytes++], "resumed transfer delivers the original word");
                Equal(0xa3, bus.ReadDoubleWord(spi + Data), "resumed transfer retains the device reply");
                RunFor(500);

                SelectPad(bus, PinControlD, 15, 0);
                SelectPad(bus, PinControlB, clockPin, 3);
                bus.WriteDoubleWord(spi + Status, frameComplete | transferComplete);
                bus.WriteDoubleWord(spi + TxConfig, clockPolarity | 7);
                bus.WriteDoubleWord(spi + Data, 0x32);
                RunFor(10000);
                Equal(busy, bus.ReadDoubleWord(spi + Status) & timingStatus, "remuxing tied PB2 back stops even with CPOL high");
                Equal((uint)bytes, (uint)target.Bytes.Count, "stuck feedback prevents completion from frame start");
                pads.SetClockPadTied(portB, clockPin, false);
                RunFor(7749);
                Equal((uint)bytes, (uint)target.Bytes.Count, "release restarts the full pending interval");
                RunFor(1);
                Equal((uint)(bytes + 1), (uint)target.Bytes.Count, "removing the SCK tie restores normal transfer");
                Equal(0x32, target.Bytes[bytes], "restored SCK delivers the second word");
                Equal(0xcd, bus.ReadDoubleWord(spi + Data), "restored SCK publishes its reply");
                RunFor(500);
            }
            finally
            {
                pads.SetClockPadTied(portB, clockPin, false);
            }
        }

        private static void CheckAlternateMasterPins(IMachine machine, IBusController bus)
        {
            var spi2 = ConfigureMasterForPinCheck(bus, 2);
            var target2 = (YuntuSPITestTarget)machine["sysbus.spi2.target2"];
            SelectPad(bus, PinControlC, 15, 3); // SCK
            SelectPad(bus, PinControlE, 11, 2); // PCS0
            SelectPad(bus, PinControlE, 16, 3); // SDK SIN for a larger package
            SelectPad(bus, PinControlB, 27, 5); // SDK SOUT for a larger package
            Equal(0xff, TransferMasterByte(bus, spi2, 0x37), "unbonded SPI2 SIN cannot reach the LQFP64 shifter");
            Equal(0xff, target2.Bytes[0], "unbonded SPI2 SOUT cannot reach the LQFP64 device");
            SelectPad(bus, PinControlC, 0, 3);
            SelectPad(bus, PinControlC, 1, 3);
            Equal(0xc8, TransferMasterByte(bus, spi2, 0x37), "bonded SPI2 pins support full-duplex transfer");
            Equal(0x37, target2.Bytes[1], "SPI2 device receives the correct byte via PCS0 on PE11");

            var spi4 = ConfigureMasterForPinCheck(bus, 4);
            var target4 = (YuntuSPITestTarget)machine["sysbus.spi4.target4"];
            foreach(var pin in new[] { 14, 15, 16, 17 })
            {
                SelectPad(bus, PinControlC, pin, 4);
            }
            Equal(0xc2, TransferMasterByte(bus, spi4, 0x3d), "SPI4 master uses the PC14–PC17 ALT4 route");
            Equal(0x3d, target4.Bytes[0], "SPI4 native device receives data through its alternate pads");
        }

        private static void CheckMasterChipSelectLevels(IMachine machine, IBusController bus)
        {
            var portB = (YuntuGPIO)machine["sysbus.gpiob"];
            var spi = ConfigureMasterForPinCheck(bus, 0, 0x05020204);
            var ipc = IPCBase + 4 * (ulong)Instances[0].ClockIndex;
            const ulong portBInput = 0x40011110, portEInput = 0x40011410;
            const uint pcs0Pad = 1, pcs1Pad = 1u << 5, pcs2Pad = 1u << 6;
            const uint master = 4, enable = 1, pcs0ActiveHigh = 1u << 10, pcs1ActiveHigh = 1u << 11, pcsAsData = 1u << 15;
            const uint frame8 = (1u << 27) | 7, holdSelect = 1u << 21, pcs1 = 1u << 24;

            SelectPad(bus, PinControlB, 0, 3);
            SelectPad(bus, PinControlB, 5, 3);
            SelectPad(bus, PinControlE, 6, 2);
            portB.OnGPIO(5, true);
            bus.WriteDoubleWord(spi + Control, master | pcs1ActiveHigh);
            Equal(master, bus.ReadDoubleWord(spi + Control), "disabling SPI leaves its original polarity until the next write");
            Equal(pcs1Pad, bus.ReadDoubleWord(portBInput) & (pcs0Pad | pcs1Pad), "disabled SPI leaves PCS pads released");
            bus.WriteDoubleWord(spi + Control, master | pcs1ActiveHigh | enable);
            Equal(pcs0Pad, bus.ReadDoubleWord(portBInput) & (pcs0Pad | pcs1Pad), "CSPOL sets idle levels independently");
            Equal(pcs2Pad, bus.ReadDoubleWord(portEInput) & pcs2Pad, "bonded PCS2 drives idle high");

            bus.WriteDoubleWord(spi + TxConfig, frame8);
            bus.WriteDoubleWord(spi + Data, 0x56);
            Equal(0, bus.ReadDoubleWord(portBInput) & (pcs0Pad | pcs1Pad), "active-low PCS0 drives low during setup");
            bus.WriteDoubleWord(spi + Control, master | enable | pcs0ActiveHigh);
            Equal(master | enable | pcs1ActiveHigh, bus.ReadDoubleWord(spi + Control), "enabled master preserves all CSPOL bits");
            Equal(0, bus.ReadDoubleWord(portBInput) & (pcs0Pad | pcs1Pad), "rejected CSPOL updates cannot flip an active or inactive pad");
            RunFor(8999);
            Equal(0, bus.ReadDoubleWord(portBInput) & pcs0Pad, "PCS0 stays asserted throughout SCKPCS");
            RunFor(1);
            Equal(pcs0Pad, bus.ReadDoubleWord(portBInput) & pcs0Pad, "PCS0 releases at the programmed boundary");
            RunFor(500);

            bus.WriteDoubleWord(spi + TxConfig, frame8 | pcs1 | holdSelect);
            bus.WriteDoubleWord(spi + Data, 0x78);
            Equal(pcs0Pad | pcs1Pad, bus.ReadDoubleWord(portBInput) & (pcs0Pad | pcs1Pad), "active-high PCS1 asserts without changing PCS0");
            bus.WriteDoubleWord(ipc, ClockStopped);
            RunFor(10000);
            Equal(pcs1Pad, bus.ReadDoubleWord(portBInput) & pcs1Pad, "paused clock preserves asserted PCS");
            bus.WriteDoubleWord(ipc, ClockRunning);
            RunFor(10000);
            Equal(pcs1Pad, bus.ReadDoubleWord(portBInput) & pcs1Pad, "continuous mode holds the active-high pad");
            bus.WriteDoubleWord(spi + TxConfig, frame8 | pcs1);
            RunFor(999);
            Equal(pcs1Pad, bus.ReadDoubleWord(portBInput) & pcs1Pad, "terminal command holds PCS1 through SCKPCS");
            RunFor(1);
            Equal(0, bus.ReadDoubleWord(portBInput) & pcs1Pad, "PCS1 returns to its driven inactive level");

            bus.WriteDoubleWord(spi + Control, master | pcs1ActiveHigh);
            bus.WriteDoubleWord(spi + Control, master | pcs1ActiveHigh | pcsAsData | enable);
            Equal(0, bus.ReadDoubleWord(portEInput) & pcs2Pad, "CSDEN removes the PCS2 output function");
            bus.WriteDoubleWord(ipc, ClockRunning | SoftwareReset);
            Equal(pcs1Pad, bus.ReadDoubleWord(portBInput) & (pcs0Pad | pcs1Pad), "SPI reset releases driven PCS levels");
        }

        private static void CheckMasterPads(IMachine machine, IBusController bus)
        {
            const ulong portBInput = 0x40011110;
            const int pcs = 0, sout = 1, sck = 2, sin = 3;
            const uint pcsLevel = 1u << pcs, dataLevel = 1u << sout, clockLevel = 1u << sck;
            const uint divideByTwo = 1u << 27, mode0 = 7, frameComplete = 8, transferComplete = 16;
            const uint tx = 0x96, rx = 0x5b;
            var portB = (YuntuGPIO)machine["sysbus.gpiob"];
            var controller = (YuntuSPI)machine["sysbus.spi0"];
            foreach(var pin in new[] { pcs, sout, sck, sin })
            {
                SelectPad(bus, PinControlB, pin, 3);
            }
            // With 12 MHz SIRC and a /2 prescale, the programmed SCK period is 1 µs.
            var spi = ConfigureMasterForPinCheck(bus, 0, 0x05020204);
            bus.WriteDoubleWord(spi + TxConfig, divideByTwo | mode0);
            bus.WriteDoubleWord(spi + InterruptEnable, transferComplete);
            uint Pads() => bus.ReadDoubleWord(portBInput);
            uint StatusFlags() => bus.ReadDoubleWord(spi + Status) & (frameComplete | transferComplete);

            Equal(pcsLevel, Pads() & (pcsLevel | clockLevel), "mode 0 idles with PCS0 high and SCK low");
            bus.WriteDoubleWord(spi + Data, tx);
            Equal(0, Pads() & pcsLevel, "queuing a frame asserts PCS0 for setup");
            for(var bit = 7; bit >= 0; bit--)
            {
                var input = (rx & (1u << bit)) != 0;
                var output = (tx & (1u << bit)) != 0 ? dataLevel : 0;
                portB.OnGPIO(sin, input);
                RunFor(499);
                Equal(output, Pads() & (dataLevel | clockLevel), "SOUT is ready while SCK is still low before the leading edge");
                Equal(FifoSize, bus.ReadDoubleWord(spi + RxFifo), "RX remains empty before the final leading edge");
                RunFor(1);
                Equal(output | clockLevel, Pads() & (dataLevel | clockLevel), "SCK rises at the programmed sample edge");
                portB.OnGPIO(sin, !input);
                RunFor(499);
                Equal(clockLevel, Pads() & clockLevel, "SCK stays high for the programmed half period");
                if(bit == 0)
                {
                    Equal(FifoSize, bus.ReadDoubleWord(spi + RxFifo), "RX remains empty until the final trailing edge");
                    Equal(0, StatusFlags(), "frame and transfer flags remain clear until the final trailing edge");
                }
                RunFor(1);
                Equal(0, Pads() & clockLevel, "SCK falls on the trailing edge");
            }

            Equal(FifoSize | (1u << 8), bus.ReadDoubleWord(spi + RxFifo), "capturing eight bits publishes a single RX word");
            Equal(rx, bus.ReadDoubleWord(spi + Data), "the master captures SIN at each rising edge");
            Equal(frameComplete, StatusFlags(), "the frame is complete before PCS0 hold expires");
            RunFor(999);
            Equal(0, Pads() & pcsLevel, "PCS0 stays active through the programmed hold interval");
            Equal(0, controller.IRQ.IsSet ? 1u : 0u, "the transfer IRQ waits for PCS0 release");
            RunFor(1);
            Equal(pcsLevel, Pads() & (pcsLevel | clockLevel), "PCS0 releases and SCK stays idle at the hold deadline");
            Equal(frameComplete | transferComplete, StatusFlags(), "PCS0 release completes the transfer");
            Equal(1, controller.IRQ.IsSet ? 1u : 0u, "the completed transfer asserts its IRQ");
        }

        private static void CheckMode3MasterPads(IMachine machine, IBusController bus)
        {
            const ulong portBInput = 0x40011110;
            const int pcs = 0, sout = 1, sck = 2, sin = 3;
            const uint pcsLevel = 1u << pcs, clockLevel = 1u << sck, outputLevel = 1u << sin;
            const uint masterEnabled = 5, swapDataPins = 3u << 8, releaseOutput = 1u << 14;
            const uint lsbFirst = 1u << 23, divideByFour = 2u << 27, divideIPCByThree = 2u << 16;
            const uint frameComplete = 8, transferComplete = 16, tx = 0x93, rx = 0x6c;
            var portB = (YuntuGPIO)machine["sysbus.gpiob"];
            foreach(var pin in new[] { pcs, sout, sck, sin })
            {
                SelectPad(bus, PinControlB, pin, 3);
            }
            portB.OnGPIO(sin, false);
            // The 12 MHz SIRC is divided by three at IPC and by four in TXCFG; SCK takes five cycles.
            var spi = ConfigureMasterForPinCheck(bus, 0, 0x05020203);
            bus.WriteDoubleWord(IPCBase + 4 * (ulong)Instances[0].ClockIndex, ClockRunning | divideIPCByThree);
            bus.WriteDoubleWord(spi + Control, masterEnabled | swapDataPins | releaseOutput);
            bus.WriteDoubleWord(spi + TxConfig, Mode3EightBits | lsbFirst | divideByFour);
            uint Pads() => bus.ReadDoubleWord(portBInput);
            uint StatusFlags() => bus.ReadDoubleWord(spi + Status) & (frameComplete | transferComplete);

            Equal(pcsLevel | clockLevel, Pads() & (pcsLevel | clockLevel | outputLevel),
                "mode 3 idles with both PCS0 and SCK high and the swapped output released");
            bus.WriteDoubleWord(spi + Data, tx);
            Equal(clockLevel, Pads() & (pcsLevel | clockLevel | outputLevel),
                "PCS0 asserts before the first falling edge launches transmit data");

            for(var bit = 0; bit < 8; bit++)
            {
                var input = (rx & (1u << bit)) != 0;
                var output = (tx & (1u << bit)) != 0 ? outputLevel : 0;
                portB.OnGPIO(sout, !input);
                RunFor(bit == 0 ? 2999u : 1999u);
                Equal(clockLevel, Pads() & clockLevel, "SCK is high until the leading edge");
                RunFor(1);
                Equal(output, Pads() & (clockLevel | outputLevel), "falling SCK launches the next LSB-first bit on PB3");
                Equal(FifoSize, bus.ReadDoubleWord(spi + RxFifo), "a mode 3 leading edge does not capture the incoming bit");

                portB.OnGPIO(sout, input);
                RunFor(2999);
                Equal(output, Pads() & (clockLevel | outputLevel), "the active half of the odd SCK period lasts three cycles");
                RunFor(1);
                Equal(clockLevel | output, Pads() & (clockLevel | outputLevel),
                    "rising SCK samples the incoming bit without changing the swapped output");
            }

            Equal(rx, bus.ReadDoubleWord(spi + Data), "SPI0 captures the LSB-first byte from the swapped input on PB1");
            Equal(frameComplete, StatusFlags(), "the eighth trailing edge completes the frame before SCKPCS");
            RunFor(5999);
            Equal(clockLevel | outputLevel, Pads() & (pcsLevel | clockLevel | outputLevel),
                "the last high output bit remains driven while PCS0 is still asserted");
            RunFor(1);
            Equal(pcsLevel | clockLevel, Pads() & (pcsLevel | clockLevel | outputLevel),
                "PCS0 rises and DHZEN releases PB3 to the external low level");
            Equal(frameComplete | transferComplete, StatusFlags(), "the mode 3 transfer completes when PCS0 releases");
            portB.OnGPIO(sin, true);
            Equal(outputLevel, Pads() & outputLevel, "the released PB3 output follows an external high level as well");
        }

        private static void CheckDualMasterPads(IMachine machine, IBusController bus)
        {
            const ulong portBInput = 0x40011110;
            const int pcs = 0, data0 = 1, sck = 2, data1 = 3;
            const uint pcsLevel = 1u << pcs, clockLevel = 1u << sck;
            const uint data0Level = 1u << data0, data1Level = 1u << data1, dataLevels = data0Level | data1Level;
            const uint mode0 = 7, dual = 1u << 16, maskTransmit = 1u << 18, maskReceive = 1u << 19;
            const uint divideByTwo = 1u << 27, lsbFirst = 1u << 23, releaseOutput = 1u << 14, pullUp = 3;
            const uint frameComplete = 8, transferComplete = 16, completionFlags = frameComplete | transferComplete;
            const uint config = mode0 | dual | divideByTwo;
            const uint transmit = 0xe4, receive = 0x1b, receiveOnWire = 0xd8;
            var portB = (YuntuGPIO)machine["sysbus.gpiob"];
            SelectPad(bus, PinControlB, pcs, 3);
            SelectPad(bus, PinControlB, sck, 3);
            bus.WriteDoubleWord(PinControlB + 4 * data0, (3u << 8) | pullUp);
            bus.WriteDoubleWord(PinControlB + 4 * data1, (3u << 8) | pullUp);
            // With 12 MHz SIRC and a /2 prescale, each of the four SCK periods is 1 µs.
            var spi = ConfigureMasterForPinCheck(bus, 0, 0x05020204);
            bus.WriteDoubleWord(spi + Control, 5 | releaseOutput);
            uint Pads() => bus.ReadDoubleWord(portBInput) & (pcsLevel | clockLevel | dataLevels);
            uint StatusFlags() => bus.ReadDoubleWord(spi + Status) & completionFlags;
            uint DataPads(uint pair) => ((pair & 1) != 0 ? data0Level : 0) | ((pair & 2) != 0 ? data1Level : 0);

            Equal(pcsLevel | dataLevels, Pads(), "both dual pads are pulled high while PCS0 is inactive");
            bus.WriteDoubleWord(spi + TxConfig, config | maskReceive);
            bus.WriteDoubleWord(spi + Data, transmit);
            for(var shift = 6; shift >= 0; shift -= 2)
            {
                var output = DataPads(transmit >> shift);
                RunFor(499);
                Equal(output, Pads(), "the dual TX pair is ready on PB1/PB3 with SCK low and PCS0 asserted");
                RunFor(1);
                Equal(output | clockLevel, Pads(), "rising SCK presents both transmitted bits");
                RunFor(499);
                Equal(output | clockLevel, Pads(), "both transmitted bits remain stable over the active half-period");
                Equal(0, StatusFlags(), "the dual TX frame remains pending before its final falling edge");
                RunFor(1);
            }
            Equal(FifoSize, bus.ReadDoubleWord(spi + RxFifo), "MSKRX keeps the dual TX frame out of the RX FIFO");
            Equal(frameComplete, StatusFlags(), "four dual clocks complete the TX frame");
            RunFor(999);
            Equal(0, Pads(), "both last low bits stay driven against the pull-ups throughout SCKPCS");
            RunFor(1);
            Equal(pcsLevel | dataLevels, Pads(), "PCS0 rises and DHZEN releases both dual TX pads to their pull-ups");
            Equal(completionFlags, StatusFlags(), "releasing PCS0 completes the dual TX transfer");
            bus.WriteDoubleWord(spi + Status, completionFlags);
            RunFor(500);

            bus.WriteDoubleWord(spi + TxConfig, config | lsbFirst | maskTransmit);
            for(var shift = 6; shift >= 0; shift -= 2)
            {
                var pair = receiveOnWire >> shift;
                portB.OnGPIO(data0, (pair & 1) != 0);
                portB.OnGPIO(data1, (pair & 2) != 0);
                RunFor(499);
                Equal(DataPads(pair), Pads(), "MSKTX leaves both pads available as inputs while PCS0 is asserted");
                RunFor(1);
                Equal(DataPads(pair) | clockLevel, Pads(), "rising SCK samples the dual RX pair");
                portB.OnGPIO(data0, (pair & 1) == 0);
                portB.OnGPIO(data1, (pair & 2) == 0);
                RunFor(499);
                Equal(DataPads(~pair) | clockLevel, Pads(), "the external levels can change after the sample edge");
                Equal(FifoSize, bus.ReadDoubleWord(spi + RxFifo), "dual RX does not publish a partial frame");
                Equal(0, StatusFlags(), "the dual RX frame remains pending before its final falling edge");
                RunFor(1);
            }
            Equal(FifoSize | (1u << 8), bus.ReadDoubleWord(spi + RxFifo), "four dual clocks publish one RX FIFO word");
            Equal(receive, bus.ReadDoubleWord(spi + Data), "dual RX assembles the pairs sampled on rising SCK in LSB-first order");
            Equal(config | lsbFirst, bus.ReadDoubleWord(spi + TxConfig), "dual RX clears the one-shot MSKTX bit");
            Equal(frameComplete, StatusFlags(), "PCS0 stays asserted after the RX frame completes");
            RunFor(999);
            Equal(0, Pads() & (pcsLevel | clockLevel), "the dual RX frame also observes SCKPCS with SCK idle");
            RunFor(1);
            Equal(pcsLevel, Pads() & (pcsLevel | clockLevel), "PCS0 releases at the end of the dual RX hold time");
            Equal(completionFlags, StatusFlags(), "releasing PCS0 completes the dual RX transfer");

            RunFor(500);
            portB.OnGPIO(data0, false);
            portB.OnGPIO(data1, false);
            bus.WriteDoubleWord(spi + TxConfig, config | maskReceive);
            var aborted = false;
            portB.OutputsChanged += AbortOnFirstDataLine;
            try
            {
                bus.WriteDoubleWord(spi + Data, 0xc0);
                Equal(1, aborted ? 1u : 0u, "the first dual data line triggers a synchronous abort");
                Equal(0, Pads() & (dataLevels | clockLevel), "the stopped transfer cannot drive the second lane");
            }
            finally
            {
                portB.OutputsChanged -= AbortOnFirstDataLine;
            }

            void AbortOnFirstDataLine(uint levels)
            {
                if(aborted || (levels & data1Level) == 0) return;
                aborted = true;
                bus.WriteDoubleWord(spi + Control, 4 | releaseOutput);
            }
        }

        private static void CheckQuadMasterPads(IMachine machine, IBusController bus)
        {
            const ulong portBInput = 0x40011110, portEInput = 0x40011410;
            const int pcs = 0, data0 = 1, sck = 2, data1 = 3, data2 = 6;
            const uint pcsLevel = 1u << pcs, clockLevel = 1u << sck, data2Level = 1u << data2;
            const uint masterDisabled = 4, masterEnabled = 5, chipSelectAsData = 1u << 15, releaseOutput = 1u << 14, pullUp = 3;
            const uint quad = 2u << 16, mode0 = 7, divideByTwo = 1u << 27;
            const uint maskTransmit = 1u << 18, maskReceive = 1u << 19, bondedBits = 7;
            const uint frameComplete = 8, transferComplete = 16, completionFlags = frameComplete | transferComplete;
            const uint config = quad | mode0 | divideByTwo, transmit = 0x61, receiveOnWire = 0x52, receive = 0xda;
            var portB = (YuntuGPIO)machine["sysbus.gpiob"];
            var portE = (YuntuGPIO)machine["sysbus.gpioe"];
            SelectPad(bus, PinControlB, pcs, 3);
            SelectPad(bus, PinControlB, sck, 3);
            bus.WriteDoubleWord(PinControlB + 4 * data0, (3u << 8) | pullUp);
            bus.WriteDoubleWord(PinControlB + 4 * data1, (3u << 8) | pullUp);
            bus.WriteDoubleWord(PinControlE + 4 * data2, (2u << 8) | pullUp);
            var spi = ConfigureMasterForPinCheck(bus, 0, 0x05020204);
            bus.WriteDoubleWord(spi + Control, masterDisabled);
            bus.WriteDoubleWord(spi + Control, masterDisabled | chipSelectAsData | releaseOutput);
            bus.WriteDoubleWord(spi + Control, masterEnabled | chipSelectAsData | releaseOutput);
            uint ControlPads() => bus.ReadDoubleWord(portBInput) & (pcsLevel | clockLevel);
            uint StatusFlags() => bus.ReadDoubleWord(spi + Status) & completionFlags;
            uint DataPads()
            {
                var pb = bus.ReadDoubleWord(portBInput);
                var pe = bus.ReadDoubleWord(portEInput);
                return ((pb >> data0) & 1) | (((pb >> data1) & 1) << 1) | (((pe >> data2) & 1) << 2);
            }
            void SetDataPads(uint nibble)
            {
                portB.OnGPIO(data0, (nibble & 1) != 0);
                portB.OnGPIO(data1, (nibble & 2) != 0);
                portE.OnGPIO(data2, (nibble & 4) != 0);
            }

            Equal(pcsLevel, ControlPads(), "quad mode idles with PCS0 high and SCK low");
            bus.WriteDoubleWord(spi + TxConfig, config | maskReceive);
            bus.WriteDoubleWord(spi + Data, transmit);
            for(var shift = 4; shift >= 0; shift -= 4)
            {
                var output = (transmit >> shift) & bondedBits;
                RunFor(499);
                Equal(0, ControlPads(), "PCS0 stays active and SCK stays low until the quad TX sample edge");
                Equal(output, DataPads(), "quad TX presents the next nibble on the three bonded data pads");
                RunFor(1);
                Equal(clockLevel, ControlPads(), "quad TX raises SCK with PCS0 still asserted");
                Equal(output, DataPads(), "all bonded data outputs remain stable at the sample edge");
                RunFor(499);
                Equal(0, StatusFlags(), "the quad TX frame is pending before its final falling edge");
                RunFor(1);
                Equal(0, ControlPads(), "quad TX returns SCK low after each nibble");
            }
            Equal(FifoSize, bus.ReadDoubleWord(spi + RxFifo), "MSKRX suppresses the quad TX reply");
            Equal(frameComplete, StatusFlags(), "the second SCK period completes the quad TX frame");
            RunFor(999);
            Equal(0, ControlPads(), "PCS0 remains asserted through SCKPCS");
            Equal(1, DataPads(), "DATA2 and DATA1 drive their last low bits during SCKPCS");
            RunFor(1);
            Equal(pcsLevel, ControlPads(), "PCS0 deasserts at the end of the quad TX hold interval");
            Equal(bondedBits, DataPads(), "DHZEN releases all bonded data outputs, including DATA2 on PE6");
            Equal(completionFlags, StatusFlags(), "PCS0 release completes the quad TX transfer");
            bus.WriteDoubleWord(spi + Status, completionFlags);
            RunFor(500);

            bus.WriteDoubleWord(spi + TxConfig, config | maskTransmit);
            for(var shift = 4; shift >= 0; shift -= 4)
            {
                var input = receiveOnWire >> shift;
                SetDataPads(input);
                RunFor(499);
                Equal(0, ControlPads(), "PCS0 stays active and SCK stays low until the quad RX sample edge");
                Equal(input & bondedBits, DataPads(), "MSKTX releases all bonded data pads for external input");
                RunFor(1);
                Equal(clockLevel, ControlPads(), "rising SCK samples the quad RX nibble");
                SetDataPads(~input);
                RunFor(499);
                Equal(~input & bondedBits, DataPads(), "external data changes during SCK high leave the sampled nibble intact");
                Equal(FifoSize, bus.ReadDoubleWord(spi + RxFifo), "quad RX keeps its FIFO empty before the final falling edge");
                Equal(0, StatusFlags(), "the quad RX frame is pending before its final falling edge");
                RunFor(1);
                Equal(0, ControlPads(), "quad RX returns SCK low after each nibble");
            }
            Equal(FifoSize | (1u << 8), bus.ReadDoubleWord(spi + RxFifo), "the second SCK period publishes one quad RX word");
            Equal(receive, bus.ReadDoubleWord(spi + Data), "each sampled nibble includes all bonded bits and idle-high unbonded DATA3");
            Equal(frameComplete, StatusFlags(), "the quad RX frame completes before PCS0 releases");
            RunFor(999);
            Equal(0, ControlPads(), "quad RX holds PCS0 with SCK idle through SCKPCS");
            RunFor(1);
            Equal(pcsLevel, ControlPads(), "quad RX deasserts PCS0 at the end of the hold interval");
            Equal(completionFlags, StatusFlags(), "PCS0 release completes the quad RX transfer");

            bus.WriteDoubleWord(spi + Control, masterDisabled | chipSelectAsData | releaseOutput);
            bus.WriteDoubleWord(spi + Control, masterDisabled | chipSelectAsData);
            bus.WriteDoubleWord(spi + Control, masterEnabled | chipSelectAsData);
            SetDataPads(bondedBits);
            bus.WriteDoubleWord(spi + TxConfig, config | maskReceive);
            bus.WriteDoubleWord(spi + Data, transmit);
            RunFor(3000);
            Equal(pcsLevel, ControlPads(), "quad TX deasserts PCS0 with output retention enabled");
            Equal(1, DataPads(), "DHZEN clear retains the final nibble across all bonded lanes, including DATA2 low");

            bus.WriteDoubleWord(spi + Control, masterDisabled | chipSelectAsData);
            Equal(bondedBits, DataPads(), "disabling SPI releases all retained outputs");
            bus.WriteDoubleWord(spi + Control, masterDisabled);
            portE.OnGPIO(data2, false);
            Equal(0, bus.ReadDoubleWord(portEInput) & data2Level, "PE6 follows external low while SPI is disabled");
            bus.WriteDoubleWord(spi + Control, masterEnabled);
            Equal(data2Level, bus.ReadDoubleWord(portEInput) & data2Level, "clearing CSDEN restores the driven inactive PCS2 level on PE6");
        }

        private static void CheckMasterPadRestart(IMachine machine, IBusController bus)
        {
            const ulong portBInput = 0x40011110;
            const int pcs = 0, sout = 1, sck = 2, sin = 3;
            const uint dataLevel = 1u << sout, clockLevel = 1u << sck, pullDown = 2;
            const uint divideByTwo = 1u << 27, mode0 = 7, master = 4, enable = 1;
            const ulong setupNanoseconds = 1_000;
            var portB = (YuntuGPIO)machine["sysbus.gpiob"];
            foreach(var pin in new[] { pcs, sout, sck })
            {
                SelectPad(bus, PinControlB, pin, 3);
            }
            bus.WriteDoubleWord(PinControlB + 4 * sin, (3u << 8) | pullDown);
            // A 1 µs PCS setup and a 500 ns active half-period distinguish the two words' deadlines.
            var spi = ConfigureMasterForPinCheck(bus, 0, 0x05050204);
            bus.WriteDoubleWord(spi + TxConfig, divideByTwo | mode0);
            portB.OnGPIO(sin, true);
            var clockWasHigh = false;
            uint risingEdges = 0;
            portB.OutputsChanged += RestartOnFirstEdge;
            try
            {
                bus.WriteDoubleWord(spi + Data, 0x00);
                bus.WriteDoubleWord(spi + Data, 0x80);
                RunFor(setupNanoseconds);
                Equal(1, risingEdges, "the first word starts and is replaced during its first SCK callback");
                Equal(dataLevel, bus.ReadDoubleWord(portBInput) & (dataLevel | clockLevel),
                    "the replacement word preloads its own SOUT bit with SCK idle");
                Equal(FifoSize, bus.ReadDoubleWord(spi + RxFifo), "aborting after one sample leaves the RX FIFO empty");

                portB.ReleaseExternalInput(sin);
                RunFor(setupNanoseconds - 1);
                Equal(1, risingEdges, "the abandoned edge cannot shorten the replacement word's PCS setup");
                RunFor(1);
                Equal(2, risingEdges, "the replacement word begins at its own setup deadline");
                RunFor(7_499);
                Equal(FifoSize, bus.ReadDoubleWord(spi + RxFifo), "the replacement word waits for its own final trailing edge");
                RunFor(1);
                Equal(9, risingEdges, "the replacement word receives eight sample edges");
                Equal(FifoSize | (1u << 8), bus.ReadDoubleWord(spi + RxFifo), "only the replacement word reaches RX");
                Equal(0, bus.ReadDoubleWord(spi + Data), "the replacement word samples the SIN pull-down after the external source releases");
            }
            finally
            {
                portB.OutputsChanged -= RestartOnFirstEdge;
            }

            void RestartOnFirstEdge(uint levels)
            {
                var clockHigh = (levels & clockLevel) != 0;
                var rising = clockHigh && !clockWasHigh;
                clockWasHigh = clockHigh;
                if(rising && ++risingEdges == 1)
                {
                    bus.WriteDoubleWord(spi + Control, master);
                    bus.WriteDoubleWord(spi + Control, master | enable);
                }
            }
        }

        private static void CheckMasterPadClockSourceSwitch(IMachine machine, IBusController bus)
        {
            const ulong portBInput = 0x40011110;
            const int sck = 2;
            const uint clockLevel = 1u << sck, divideByThree = 2u << 16;
            const uint fastClockStopped = 0x100 | divideByThree, fastClockRunning = fastClockStopped | 1;
            const uint slowClockStopped = ClockStopped | divideByThree, slowClockRunning = ClockRunning | divideByThree;
            const uint prescaleByTwo = 1u << 27, mode0 = 7;
            var ipc = IPCBase + 4 * (ulong)Instances[0].ClockIndex;

            SelectPad(bus, PinControlB, sck, 3);
            CheckSwitch(gated: false);
            CheckSwitch(gated: true);

            var controller = (YuntuSPI)machine["sysbus.spi0"];
            StartWord();
            RunFor(23_999);
            Equal(0, ReceiveTrigger(), "RX_DATA is low immediately before the falling edge that completes the word");
            RunFor(1);
            Equal(1, ReceiveTrigger(), "RX_DATA starts a one-period pulse at word completion");
            RunFor(101);
            bus.WriteDoubleWord(ipc, fastClockRunning);
            // The pulse has 34.788 of its 36 source cycles left, or 362.375 ns at 96 MHz.
            RunFor(362);
            Equal(1, ReceiveTrigger(), "RX_DATA remains high immediately before the retimed pulse deadline");
            RunFor(1);
            Equal(0, ReceiveTrigger(), "RX_DATA falls at the deadline retaining the original fractional phase");

            uint ClockPin() => bus.ReadDoubleWord(portBInput) & clockLevel;
            uint ReceiveTrigger() => controller.ReceiveDataTrigger.IsSet ? 1u : 0u;

            void StartWord()
            {
                var spi = ConfigureMasterForPinCheck(bus, 0, 0x05020204);
                bus.WriteDoubleWord(ipc, slowClockRunning); // 12 MHz SIRC / 3.
                bus.WriteDoubleWord(spi + TxConfig, prescaleByTwo | mode0);
                bus.WriteDoubleWord(spi + Data, 0x96);
            }

            void CheckSwitch(bool gated)
            {
                StartWord();
                RunFor(1_499);
                Equal(0, ClockPin(), "SCK is low before the original PCS setup deadline");
                RunFor(1);
                Equal(clockLevel, ClockPin(), "SCK rises at the original PCS setup deadline");
                RunFor(101);
                if(gated)
                {
                    bus.WriteDoubleWord(ipc, slowClockStopped);
                    RunFor(10_000);
                    bus.WriteDoubleWord(ipc, fastClockStopped);
                    RunFor(10_000);
                    Equal(clockLevel, ClockPin(), "SCK holds its level while gated across the source change");
                }

                // Of the 18 source cycles in the active half-period, 1.212 have elapsed.
                // The remaining 16.788 cycles at 96 MHz FIRC take 174.875 ns.
                bus.WriteDoubleWord(ipc, fastClockRunning);
                RunFor(174);
                Equal(clockLevel, ClockPin(), "SCK remains high immediately before the retimed edge");
                RunFor(1);
                Equal(0, ClockPin(), "SCK falls at the deadline retaining the original fractional phase");
            }
        }

        private static void CheckMasterPadDMAClockSourceSwitch(IMachine machine, IBusController bus)
        {
            const ulong dma = 0x40008000, dmaClock = IPCBase + 0x20;
            const ulong requestEnable = dma + 0x18, done = dma + 0x24, descriptor = dma + 0x400;
            const ulong clockValueAddress = 0x20001300;
            const uint channel0 = 1, disableRequest = 8, divideByThree = 2u << 16;
            const uint slowClock = ClockRunning | divideByThree, fastClock = 0x101 | divideByThree;
            const uint receiveDMA = 1u << 28, prescaleByTwo = 1u << 27, frame8 = 7;
            var instance = Instances[0];
            var ipc = IPCBase + 4 * (ulong)instance.ClockIndex;
            var controller = (YuntuSPI)machine["sysbus.spi0"];

            SelectPad(bus, PinControlB, 2, 3);
            var spi = ConfigureMasterForPinCheck(bus, 0, 0x05020204);
            bus.WriteDoubleWord(ipc, slowClock);
            bus.WriteDoubleWord(dmaClock, 1);
            bus.WriteDoubleWord(clockValueAddress, fastClock);
            bus.WriteByte(DmaMux, instance.RxRequest);
            // The RX request launches a 32-bit copy from SRAM to IPC. DREQ stops further copies even while RX stays ready.
            SetDMADescriptor(bus, descriptor, clockValueAddress, 0, ipc, 0, 1,
                options: disableRequest, accessSizeShift: 2);
            bus.WriteDoubleWord(requestEnable, channel0);
            bus.WriteDoubleWord(spi + RxFifo, 0);
            bus.WriteDoubleWord(spi + Control, 5 | receiveDMA);
            bus.WriteDoubleWord(spi + TxConfig, prescaleByTwo | frame8);
            bus.WriteDoubleWord(spi + Data, 0x96);

            RunFor(23_999);
            Equal(slowClock, bus.ReadDoubleWord(ipc), "the DMA clock write waits for SPI0 word completion");
            Equal(0, bus.ReadDoubleWord(done) & channel0, "the descriptor is still pending before the final falling edge");
            Equal(0, ReceiveTrigger(), "RX_DATA is still low before the final falling edge");
            RunFor(1);
            Equal(fastClock, bus.ReadDoubleWord(ipc), "the SPI0 RX request switches IPC to FIRC at word completion");
            Equal(channel0, bus.ReadDoubleWord(done) & channel0, "the DMA descriptor completes synchronously");
            Equal(0, bus.ReadDoubleWord(requestEnable) & channel0, "DREQ disables DMA after the one clock write");
            Equal(1, ReceiveTrigger(), "the completed word raises RX_DATA");
            RunFor(374);
            Equal(1, ReceiveTrigger(), "RX_DATA stays high before the end of one SCK period at 32 MHz functional clock");
            RunFor(1);
            Equal(0, ReceiveTrigger(), "RX_DATA pulse uses the source installed by the RX DMA request");

            uint ReceiveTrigger() => controller.ReceiveDataTrigger.IsSet ? 1u : 0u;
        }

        private static void CheckMasterClockPolarity(IMachine machine, IBusController bus)
        {
            var portD = (YuntuGPIO)machine["sysbus.gpiod"];
            var spi = ConfigureMasterForPinCheck(bus, 0, 0x05020204);
            var ipc = IPCBase + 4 * (ulong)Instances[0].ClockIndex;
            const uint cpol = 1u << 31, continuous = 1u << 21, continuingCommand = 1u << 20;
            const uint divideByTwo = 1u << 27, frame8 = 7;
            const uint pb2 = 1u << 2, pd15 = 1u << 15;
            const ulong portBInput = 0x40011110, portDInput = 0x40011310;

            SelectPad(bus, PinControlB, 2, 3);
            SelectPad(bus, PinControlD, 15, 0);
            SelectPad(bus, PinControlE, 0, 0);
            Equal(0, bus.ReadDoubleWord(portBInput) & pb2, "reset CPOL drives SCK idle low in master mode");
            bus.WriteDoubleWord(spi + TxConfig, cpol | continuous | divideByTwo | frame8);
            Equal(pb2, bus.ReadDoubleWord(portBInput) & pb2, "CPOL drives idle SCK high before the first frame");

            bus.WriteDoubleWord(spi + Data, 0x56);
            bus.WriteDoubleWord(spi + TxConfig, continuous | continuingCommand | divideByTwo | frame8);
            RunFor(8000);
            Equal(pb2, bus.ReadDoubleWord(portBInput) & pb2, "CONTC keeps the original CPOL with PCS held");
            bus.WriteDoubleWord(spi + TxConfig, divideByTwo | frame8);
            RunFor(1499);
            Equal(pb2, bus.ReadDoubleWord(portBInput) & pb2, "queued CPOL waits for the preceding PCS release and gap");
            RunFor(1);
            Equal(0, bus.ReadDoubleWord(portBInput) & pb2, "next selection command applies its own idle SCK polarity");

            portD.OnGPIO(15, true);
            SelectPad(bus, PinControlB, 2, 0);
            SelectPad(bus, PinControlD, 15, 4);
            Equal(0, bus.ReadDoubleWord(portDInput) & pd15, "alternative SCK pad drives the active command's idle low");
            bus.WriteDoubleWord(spi + TxConfig, cpol | divideByTwo | frame8);
            Equal(pd15, bus.ReadDoubleWord(portDInput) & pd15, "alternative SCK pad follows the next CPOL");
            portD.OnGPIO(15, false);
            Equal(pd15, bus.ReadDoubleWord(portDInput) & pd15, "master SCK high overrides the input level");
            bus.WriteDoubleWord(ipc, ClockRunning | SoftwareReset);
            Equal(0, bus.ReadDoubleWord(portDInput) & pd15, "SPI reset releases the previous SCK drive");
            SelectPad(bus, PinControlD, 15, 0);
            SelectPad(bus, PinControlB, 2, 3);
        }

        private static ulong ConfigureMasterForPinCheck(IBusController bus, int number, uint timing = 10)
        {
            var instance = Instances[number];
            var spi = instance.BaseAddress;
            var ipc = IPCBase + 4 * (ulong)instance.ClockIndex;
            bus.WriteDoubleWord(ipc, ClockRunning | SoftwareReset);
            bus.WriteDoubleWord(ipc, ClockRunning);
            bus.WriteDoubleWord(spi + Clock, timing);
            bus.WriteDoubleWord(spi + Control, 5);
            bus.WriteDoubleWord(spi + TxConfig, 7);
            return spi;
        }

        private static void CheckReceiveDataTriggers(IMachine machine, IBusController bus)
        {
            var port = (YuntuGPIO)machine["sysbus.gpioa"];
            const ulong tmuClock = 0x4007d120, tmuOut0 = 0x40048004, pa1 = 0x40012004;
            const uint mode3SixteenBits = 0xc000000f, masterCommand = (1u << 27) | 7, maskReceive = 1u << 19;
            uint pulses = 0;
            uint OutputHigh() => port.IsDrivingHigh(1) ? 1u : 0u;
            void CountPulse(uint level)
            {
                if((level & 2) != 0) pulses++;
            }

            bus.WriteDoubleWord(tmuClock, 1);
            bus.WriteDoubleWord(pa1, 7u << 8); // TMU OUT0 drives PA1.
            port.OutputsChanged += CountPulse;
            try
            {
                for(var number = 0; number < Instances.Length; number++)
                {
                    var instance = Instances[number];
                    var spi = (YuntuSPI)machine[$"sysbus.spi{number}"];
                    var ipc = IPCBase + 4 * (ulong)instance.ClockIndex;
                    bus.WriteDoubleWord(tmuOut0, instance.FrameTrigger + 1); // RX_DATA follows FRAME in the SDK table.
                    bus.WriteDoubleWord(ipc, ClockRunning | SoftwareReset);
                    bus.WriteDoubleWord(ipc, ClockRunning);
                    bus.WriteDoubleWord(instance.BaseAddress + TxConfig, mode3SixteenBits);
                    bus.WriteDoubleWord(instance.BaseAddress + Control, 1);
                    spi.Transmit(0xa5);
                    Equal((uint)number, pulses, $"SPI{number} RX_DATA waits for the rest of the word");
                    spi.Transmit(0x5a);
                    Equal((uint)number + 1, pulses, $"SPI{number} routes the completed word to the TMU");
                    Equal(0, OutputHigh(), $"SPI{number} octet input releases the event without an SCK duration");
                    spi.FinishTransmission();
                    Equal((uint)number + 1, pulses, $"SPI{number} PCS release is independent of RX_DATA");
                }

                var master = Instances[0];
                var masterClock = IPCBase + 4 * (ulong)master.ClockIndex;
                var address = master.BaseAddress;
                bus.WriteDoubleWord(tmuOut0, master.FrameTrigger + 1);
                bus.WriteDoubleWord(masterClock, ClockRunning | SoftwareReset);
                bus.WriteDoubleWord(masterClock, ClockRunning);
                bus.WriteDoubleWord(address + Clock, 0x05020204); // 1 MHz, 500 ns setup, 1 us hold.
                bus.WriteDoubleWord(address + RxFifo, 3);
                bus.WriteDoubleWord(address + Control, 5);
                bus.WriteDoubleWord(address + TxConfig, masterCommand);
                bus.WriteDoubleWord(address + Data, 0x45);
                RunFor(7999);
                Equal(0, OutputHigh(), "master RX_DATA stays low until the last SCK edge");
                RunFor(1);
                Equal(1, OutputHigh(), "master RX_DATA rises when the word is ready");
                Equal(0, bus.ReadDoubleWord(address + Status) & ReceiveReady, "RX_DATA is independent of the FIFO watermark");
                RunFor(250);
                bus.WriteDoubleWord(masterClock, ClockStopped);
                RunFor(5000);
                Equal(1, OutputHigh(), "closing the master clock gate preserves the pulse");
                bus.WriteDoubleWord(masterClock, ClockRunning);
                RunFor(749);
                Equal(1, OutputHigh(), "the pulse stays high one nanosecond before one active SCK period");
                RunFor(1);
                Equal(0, OutputHigh(), "the pulse ends after one active SCK period");

                RunFor(500);
                var prior = pulses;
                bus.WriteDoubleWord(address + TxConfig, masterCommand | maskReceive);
                bus.WriteDoubleWord(address + Data, 0x67);
                RunFor(10000);
                Equal(prior, pulses, "MSKRX suppresses the receive-word event");

                bus.WriteDoubleWord(address + TxConfig, masterCommand);
                bus.WriteDoubleWord(address + Data, 0x89);
                RunFor(8000);
                Equal(1, OutputHigh(), "the next unmasked receive starts a new pulse");
                bus.WriteDoubleWord(masterClock, ClockRunning | SoftwareReset);
                Equal(0, OutputHigh(), "SPI reset clears a pending pulse");
            }
            finally
            {
                port.OutputsChanged -= CountPulse;
                bus.WriteDoubleWord(tmuOut0, 0);
            }
        }

        private static void CheckMasterResetFromReceiveTrigger(IMachine machine, IBusController bus)
        {
            var instance = Instances[0];
            var controller = (YuntuSPI)machine["sysbus.spi0"];
            var ipc = IPCBase + 4 * (ulong)instance.ClockIndex;
            var address = ConfigureMasterForPinCheck(bus, 0, 0x05020204);
            const uint command = (1u << 27) | 7;
            const uint resetStatus = 0x00020002, frameComplete = 8, transferComplete = 16;
            var resetObserved = false;
            void ResetOnReceive(bool active)
            {
                if(!active) return;
                resetObserved = true;
                bus.WriteDoubleWord(ipc, ClockRunning | SoftwareReset);
            }

            controller.ReceiveDataTrigger.AddStateChangedHook(ResetOnReceive);
            try
            {
                bus.WriteDoubleWord(address + TxConfig, command);
                bus.WriteDoubleWord(address + Data, 0xa9);
                RunFor(8000);
                Equal(1, resetObserved ? 1u : 0u, "the completed word reaches RX_DATA and requests reset");
                Equal(resetStatus, bus.ReadDoubleWord(address + Status), "RX_DATA consumer reset discards the old frame completion");
                Equal(FifoSize, bus.ReadDoubleWord(address + RxFifo), "RX_DATA consumer reset empties the RX FIFO");
                Equal(0, controller.ReceiveDataTrigger.IsSet || controller.FrameTrigger.IsSet ? 1u : 0u,
                    "RX_DATA consumer reset clears both events");
            }
            finally
            {
                controller.ReceiveDataTrigger.RemoveStateChangedHook(ResetOnReceive);
            }

            address = ConfigureMasterForPinCheck(bus, 0, 0x05020204);
            bus.WriteDoubleWord(address + TxConfig, command);
            bus.WriteDoubleWord(address + Data, 0x36);
            RunFor(9500);
            Equal(frameComplete | transferComplete,
                bus.ReadDoubleWord(address + Status) & (frameComplete | transferComplete), "the next master frame retires normally");
            Equal(0xc9, bus.ReadDoubleWord(address + Data), "the new receive word is returned after reset");
        }

        private static void CheckNativePartialFrames(IMachine machine, IBusController bus)
        {
            var master = (YuntuSPI)machine["sysbus.spi0"];
            var slave = (YuntuSPI)machine["sysbus.spi4"];
            var spiMaster = ConfigureMasterForPinCheck(bus, 0, 0x05020204);
            var spiSlave = Instances[4].BaseAddress;
            var slaveClock = IPCBase + 4 * (ulong)Instances[4].ClockIndex;
            const uint mode3 = 0xc0000000, divideByTwo = 1u << 27, pcs2 = 2u << 24;
            const uint frame9 = 8, frame17 = 16, lsbFirst = 1u << 23, frameComplete = 8, transferComplete = 16;
            SelectNativeSlavePads(bus);

            master.Register(slave, 2);
            try
            {
                bus.WriteDoubleWord(slaveClock, ClockRunning | SoftwareReset);
                bus.WriteDoubleWord(slaveClock, ClockRunning);
                bus.WriteDoubleWord(spiSlave + TxConfig, mode3 | frame9);
                bus.WriteDoubleWord(spiSlave + Control, 1);
                bus.WriteDoubleWord(spiSlave + Data, 0x12d);
                bus.WriteDoubleWord(spiSlave + Data, 0x1ff);
                bus.WriteDoubleWord(spiMaster + TxConfig, mode3 | divideByTwo | pcs2 | frame9);
                bus.WriteDoubleWord(spiMaster + Data, 0x1a7);
                RunFor(8999);
                Equal(FifoSize, bus.ReadDoubleWord(spiSlave + RxFifo), "no slave FIFO word before the ninth clock");
                Equal(0, slave.ReceiveDataTrigger.IsSet ? 1u : 0u, "the connected slave has no trigger before the ninth clock");
                RunFor(1);
                Equal(1, slave.ReceiveDataTrigger.IsSet ? 1u : 0u, "the connected slave triggers on the completed word");
                Equal(0x1a7, bus.ReadDoubleWord(spiSlave + Data), "slave receives all nine master bits");
                Equal(0x12d, bus.ReadDoubleWord(spiMaster + Data), "master receives all nine slave bits");
                Equal(frameComplete, bus.ReadDoubleWord(spiSlave + Status) & (frameComplete | transferComplete), "final bit completes the frame under active PCS");
                Equal(FifoSize | (1u << 8), bus.ReadDoubleWord(spiSlave + TxFifo), "unclocked tail does not consume the next slave word");
                RunFor(999);
                Equal(1, slave.ReceiveDataTrigger.IsSet ? 1u : 0u, "the connected slave uses the master's SCK period");
                RunFor(1);
                Equal(0, slave.ReceiveDataTrigger.IsSet ? 1u : 0u, "the slave pulse ends after one SCK period");
                Equal(transferComplete, bus.ReadDoubleWord(spiSlave + Status) & transferComplete, "master release completes the slave selection");

                bus.WriteDoubleWord(spiSlave + TxFifo, 1u << 15);
                bus.WriteDoubleWord(spiSlave + TxConfig, mode3 | lsbFirst | frame17);
                bus.WriteDoubleWord(spiSlave + Data, 0x15679);
                bus.WriteDoubleWord(spiMaster + TxConfig, mode3 | divideByTwo | pcs2 | lsbFirst | frame17);
                bus.WriteDoubleWord(spiMaster + Data, 0x17856);
                RunFor(17500);
                Equal(0x17856, bus.ReadDoubleWord(spiSlave + Data), "LSBF slave assembles the seventeenth bit in the correct position");
                Equal(0x15679, bus.ReadDoubleWord(spiMaster + Data), "LSBF master receives the native slave's final partial octet");
                RunFor(1000);
            }
            finally
            {
                master.Unregister(slave);
            }
        }

        private static uint TransferMasterByte(IBusController bus, ulong spi, uint value)
        {
            bus.WriteDoubleWord(spi + Data, value);
            RunFor(10000);
            return bus.ReadDoubleWord(spi + Data);
        }

        private static void CheckNativeSlavePinMux(IMachine machine, IBusController bus)
        {
            const uint pcs2 = 2u << 24, complete = 8u | 16u, automaticSelect = 1u << 25;
            const uint swappedData = 3u << 8, pcs0ActiveHigh = 1u << 10;
            const uint rxRequest = 1u << 8, txRequest = 1u << 9;
            var master = (YuntuSPI)machine["sysbus.spi0"];
            var slave = (YuntuSPI)machine["sysbus.spi4"];
            var spiMaster = ConfigureMasterForPinCheck(bus, 0);
            var spiSlave = Instances[4].BaseAddress;
            var slaveClock = IPCBase + 4 * (ulong)Instances[4].ClockIndex;
            SelectNativeSlavePads(bus);
            bus.WriteDoubleWord(slaveClock, ClockRunning | SoftwareReset);
            bus.WriteDoubleWord(slaveClock, ClockRunning);
            bus.WriteDoubleWord(spiSlave + TxConfig, 7);
            bus.WriteDoubleWord(spiSlave + Control, EnableWithDMA);
            bus.WriteDoubleWord(spiSlave + Data, 0x5a);
            bus.WriteDoubleWord(spiMaster + TxConfig, pcs2 | 7);
            master.Register(slave, 2);
            try
            {
                SelectPad(bus, PinControlC, 2, 0);
                CheckDisconnected("SCK disconnected");
                SelectPad(bus, PinControlC, 2, 5);
                SelectPad(bus, PinControlC, 3, 0);
                CheckDisconnected("PCS0 disconnected");
                SelectPad(bus, PinControlC, 3, 5);
                Equal(0x5a, TransferMasterByte(bus, spiMaster, 0x91), "reconnecting control pads restores the preserved TX word");
                Equal(rxRequest | txRequest, bus.ReadDoubleWord(DmaRequests) & (rxRequest | txRequest), "the restored transfer raises RX and TX DMA");
                Equal(0x91, bus.ReadDoubleWord(spiSlave + Data), "the slave receives the first byte after reconnecting");

                bus.WriteDoubleWord(spiSlave + Data, 0xae);
                SelectPad(bus, PinControlD, 7, 0);
                Equal(0xae, TransferMasterByte(bus, spiMaster, 0x21), "a missing SIN pad leaves SOUT operational");
                Equal(0xff, bus.ReadDoubleWord(spiSlave + Data), "the disconnected input receives the virtual idle level");
                SelectPad(bus, PinControlD, 7, 5);
                SelectPad(bus, PinControlD, 6, 0);
                bus.WriteDoubleWord(spiSlave + Data, 0xbe);
                Equal(0xff, TransferMasterByte(bus, spiMaster, 0x43), "the disconnected output is idle at the master");
                Equal(0x43, bus.ReadDoubleWord(spiSlave + Data), "a missing SOUT pad leaves SIN operational");
                bus.WriteDoubleWord(spiSlave + Control, EnableWithDMA | swappedData);
                bus.WriteDoubleWord(spiSlave + Data, 0xb5);
                Equal(0xb5, TransferMasterByte(bus, spiMaster, 0x54), "PINCFG moves TX to the connected SIN pad");
                Equal(0xff, bus.ReadDoubleWord(spiSlave + Data), "PINCFG moves RX to the disconnected SOUT pad");

                SelectPad(bus, PinControlD, 6, 5);
                SelectPad(bus, PinControlC, 3, 0);
                bus.WriteDoubleWord(spiSlave + TxConfig, Mode3EightBits);
                bus.WriteDoubleWord(spiSlave + Control, EnableWithDMA & ~1u);
                bus.WriteDoubleWord(spiSlave + Control, EnableWithDMA | automaticSelect | pcs0ActiveHigh);
                bus.WriteDoubleWord(spiSlave + Data, 0xca);
                bus.WriteDoubleWord(spiMaster + TxConfig, pcs2 | Mode3EightBits);
                Equal(0xca, TransferMasterByte(bus, spiMaster, 0x75), "AUTOPCS with CPHA=1 uses internal selection without the external PCS pad");
                Equal(0x75, bus.ReadDoubleWord(spiSlave + Data), "the automatically selected frame reaches the slave FIFO");
            }
            finally
            {
                master.Unregister(slave);
            }

            void CheckDisconnected(string description)
            {
                Equal(0xff, TransferMasterByte(bus, spiMaster, 0x70), description);
                Equal(FifoSize, bus.ReadDoubleWord(spiSlave + RxFifo), "no word reaches RX without the control route");
                Equal(FifoSize | (1u << 8), bus.ReadDoubleWord(spiSlave + TxFifo), "the slave preserves its pending TX word");
                Equal(0, bus.ReadDoubleWord(spiSlave + Status) & complete, "no frame or transfer completion without a control route");
                Equal(0, bus.ReadDoubleWord(DmaRequests) & (rxRequest | txRequest), "an unclocked transfer leaves both DMA requests low");
            }
        }

        private static void CheckSlaveDMAReload(IMachine machine, IBusController bus)
        {
            const int slaveNumber = 4, rxChannel = 2 * slaveNumber, txChannel = rxChannel + 1;
            const uint channels = (1u << rxChannel) | (1u << txChannel);
            const uint reload = 1u << 6, interrupt = 1u << 15, disableRequest = 1u << 3, bytesPerSelection = 4;
            const uint frame8 = 7, holdSelect = 1u << 21, pcs2 = 2u << 24;
            const uint transferComplete = 16, fifoErrors = (1u << 5) | (1u << 6);
            const ulong dma = 0x40008000, complete = dma + 4, requestEnable = dma + 0x18, done = dma + 0x24;
            const ulong rxDescriptor = dma + 0x400 + 0x20 * rxChannel, txDescriptor = dma + 0x400 + 0x20 * txChannel;
            const uint source = 0x20001300, destination = 0x20001400, rxNext = 0x20001500, txNext = rxNext + 0x20;
            const uint bufferSpacing = 0x20;
            const byte canary = 0xcd;
            const ulong pllControl = 0x4007c020;
            const uint pllDividedByThree = 0x20501;

            var master = (YuntuSPI)machine["sysbus.spi0"];
            var slave = (YuntuSPI)machine["sysbus.spi4"];
            var spiMaster = ConfigureMasterForPinCheck(bus, 0, 0x01010103);
            var spiSlave = Instances[slaveNumber].BaseAddress;
            var slaveClock = IPCBase + 4 * (ulong)Instances[slaveNumber].ClockIndex;
            var originalPll = bus.ReadDoubleWord(pllControl);
            SelectNativeSlavePads(bus);
            master.Register(slave, 2);
            try
            {
                bus.WriteDoubleWord(pllControl, 0xe0001);
                RunFor(820_000);
                bus.WriteDoubleWord(IPCBase + 4 * (ulong)Instances[0].ClockIndex, pllDividedByThree);
                bus.WriteDoubleWord(slaveClock, ClockRunning | SoftwareReset);
                bus.WriteDoubleWord(slaveClock, pllDividedByThree);

                // Use disjoint buffers so continuing at the old CTS's next address cannot pass the check.
                for(uint offset = 0; offset < bufferSpacing + bytesPerSelection; offset++)
                {
                    bus.WriteByte(source + offset, canary);
                    bus.WriteByte(destination + offset, canary);
                }
                for(uint index = 0; index < bytesPerSelection; index++)
                {
                    bus.WriteByte(source + index, (byte)(0x60 + index));
                    bus.WriteByte(source + bufferSpacing + index, (byte)(0x60 + bytesPerSelection + index));
                }
                SetDMADescriptor(bus, rxNext, spiSlave + Data, 0, destination + bufferSpacing, 1,
                    bytesPerSelection, interrupt | disableRequest);
                SetDMADescriptor(bus, txNext, source + bufferSpacing, 1, spiSlave + Data, 0,
                    bytesPerSelection, interrupt | disableRequest);
                SetDMADescriptor(bus, rxDescriptor, spiSlave + Data, 0, destination, 1, bytesPerSelection, interrupt | reload, rxNext);
                SetDMADescriptor(bus, txDescriptor, source, 1, spiSlave + Data, 0, bytesPerSelection, interrupt | reload, txNext);
                bus.WriteDoubleWord(requestEnable, channels);
                bus.WriteDoubleWord(spiSlave + TxConfig, frame8);
                bus.WriteDoubleWord(spiSlave + TxFifo, 2);
                bus.WriteDoubleWord(spiSlave + Control, EnableWithDMA);

                for(uint selection = 0; selection < 2; selection++)
                {
                    bus.WriteDoubleWord(spiMaster + TxConfig, pcs2 | holdSelect | frame8);
                    for(uint index = 0; index < bytesPerSelection; index++)
                    {
                        bus.WriteDoubleWord(spiMaster + Data, 0x30 + selection * bytesPerSelection + index);
                    }
                    bus.WriteDoubleWord(spiMaster + TxConfig, pcs2 | frame8);
                    RunFor(3999);
                    Equal(FifoSize | (3u << 8), bus.ReadDoubleWord(spiMaster + RxFifo), "the fourth byte waits for its last SCK edge");
                    RunFor(1);
                    for(uint index = 0; index < bytesPerSelection; index++)
                    {
                        var offset = selection * bytesPerSelection + index;
                        Equal(0x60 + offset, bus.ReadDoubleWord(spiMaster + Data), "slave TX descriptor supplies ordered data");
                        Equal(0x30 + offset, bus.ReadByte(destination + selection * bufferSpacing + index), "slave RX descriptor stores ordered data");
                    }
                    Equal(channels, bus.ReadDoubleWord(complete) & channels, "both DMA descriptors signal completion in each selection");
                    Equal(0, bus.ReadDoubleWord(spiSlave + Status) & fifoErrors, "DMA keeps the slave FIFOs serviced across the boundary");
                    RunFor(49);
                    Equal(0, bus.ReadDoubleWord(spiSlave + Status) & transferComplete, "slave stays selected through SCKPCS");
                    RunFor(1);
                    Equal(transferComplete, bus.ReadDoubleWord(spiSlave + Status) & transferComplete, "each PCS release completes a separate slave transaction");
                    if(selection == 0)
                    {
                        Equal(0, bus.ReadDoubleWord(done) & channels, "reloading the RAM descriptors keeps the channels running");
                        Equal(channels, bus.ReadDoubleWord(requestEnable) & channels, "DMA requests stay enabled across PCS release");
                        Equal(canary, bus.ReadByte(destination + bufferSpacing), "the second RX buffer waits for its own clocks");
                    }
                    bus.WriteDoubleWord(spiSlave + Status, transferComplete);
                    bus.WriteDoubleWord(complete, channels);
                    RunFor(50);
                }
                for(uint offset = bytesPerSelection; offset < bufferSpacing; offset++)
                {
                    Equal(canary, bus.ReadByte(source + offset), $"the TX buffer gap is intact at offset {offset}");
                    Equal(canary, bus.ReadByte(destination + offset), $"the RX buffer gap is intact at offset {offset}");
                }
                Equal(channels, bus.ReadDoubleWord(done) & channels, "the last RAM descriptors mark both channels done");
                Equal(0, bus.ReadDoubleWord(requestEnable) & channels, "the last descriptors stop their DMA requests");
                Equal(0, bus.ReadDoubleWord(dma + 0xc) & channels, "neither slave DMA channel raised an error");
                CheckOverlappingReloads();
            }
            finally
            {
                master.Unregister(slave);
                bus.WriteDoubleWord(pllControl, originalPll);
            }

            void CheckOverlappingReloads()
            {
                const ulong systemClock = 0x4007c000, clockDividers = systemClock + 4;
                const uint rxChannelBit = 1u << rxChannel, fifoReset = 1u << 15;
                const uint txWatermark = 2, txOneWord = FifoSize | (1u << 8) | txWatermark;
                const uint txTwoWords = FifoSize | (2u << 8) | txWatermark;
                var originalClock = bus.ReadDoubleWord(systemClock);
                var originalDividers = bus.ReadDoubleWord(clockDividers);

                // Load two RX words over SPI while both DMA channels are disabled.
                bus.WriteDoubleWord(spiSlave + Data, 0x70);
                bus.WriteDoubleWord(spiSlave + Data, 0x81);
                Equal(0x70, TransferMasterByte(bus, spiMaster, 0xa1), "first byte primes the slave RX FIFO");
                Equal(0x81, TransferMasterByte(bus, spiMaster, 0xb2), "second byte primes RX and leaves slave TX empty");
                Equal(channels, bus.ReadDoubleWord(DmaRequests) & channels, "both SPI4 requests are held before arming DMA");

                bus.WriteDoubleWord(done, channels);
                bus.WriteByte(destination + bufferSpacing, canary);
                SetDMADescriptor(bus, rxNext, spiSlave + Data, 0, destination + bufferSpacing, 1, 1, disableRequest);
                SetDMADescriptor(bus, txNext, source + bufferSpacing, 1, spiSlave + Data, 0, 1, disableRequest);
                SetDMADescriptor(bus, rxDescriptor, spiSlave + Data, 0, destination, 1, 1, reload, rxNext);
                SetDMADescriptor(bus, txDescriptor, source, 1, spiSlave + Data, 0, 1, reload, txNext);

                try
                {
                    bus.WriteDoubleWord(systemClock, 3); // 12 MHz SIRC.
                    bus.WriteDoubleWord(clockDividers, 0x000b0300); // 1 MHz DMA core bus clock.
                    bus.WriteDoubleWord(requestEnable, rxChannelBit);
                    Equal(0xa1, bus.ReadByte(destination), "the first RX CTS consumes the older SPI byte immediately");
                    RunFor(2000);
                    bus.WriteDoubleWord(requestEnable, channels);
                    Equal(txOneWord, bus.ReadDoubleWord(spiSlave + TxFifo), "the later TX CTS supplies exactly one word");
                    Equal(channels, bus.ReadDoubleWord(DmaRequests) & channels, "the first CTS on each channel leaves its request held");

                    RunFor(5999);
                    Equal(canary, bus.ReadByte(destination + bufferSpacing), "the next RX CTS waits for its eighth core cycle");
                    RunFor(1);
                    Equal(0xb2, bus.ReadByte(destination + bufferSpacing), "RX resumes on its eighth core cycle");
                    Equal(txOneWord, bus.ReadDoubleWord(spiSlave + TxFifo), "TX does not resume at the earlier RX deadline");
                    RunFor(1999);
                    Equal(txOneWord, bus.ReadDoubleWord(spiSlave + TxFifo), "TX still waits one nanosecond before its own deadline");
                    RunFor(1);
                    Equal(txTwoWords, bus.ReadDoubleWord(spiSlave + TxFifo), "TX resumes eight core cycles after its own reload");
                    Equal(channels, bus.ReadDoubleWord(done) & channels, "both successor CTSs complete independently");
                    Equal(0, bus.ReadDoubleWord(requestEnable) & channels, "the successor CTSs disable their requests");
                    Equal(0x60, TransferMasterByte(bus, spiMaster, 0x00), "SPI shifts out the first DMA TX word");
                    Equal(0x64, TransferMasterByte(bus, spiMaster, 0x00), "SPI shifts out the independently reloaded TX word");
                }
                finally
                {
                    bus.WriteDoubleWord(requestEnable, 0);
                    bus.WriteDoubleWord(spiSlave + RxFifo, fifoReset);
                    bus.WriteDoubleWord(spiSlave + Status, uint.MaxValue);
                    bus.WriteDoubleWord(clockDividers, originalDividers);
                    bus.WriteDoubleWord(systemClock, originalClock);
                }
            }
        }

        private static void SelectNativeSlavePads(IBusController bus)
        {
            SelectPad(bus, PinControlE, 6, 2); // SPI0 PCS2.
            SelectPad(bus, PinControlD, 15, 0);
            foreach(var pin in new[] { 1, 2, 3 })
            {
                SelectPad(bus, PinControlB, pin, 3);
            }
            SelectPad(bus, PinControlC, 2, 5); // SPI4 SCK.
            SelectPad(bus, PinControlC, 3, 5); // SPI4 PCS0.
            for(var pin = 14; pin <= 17; pin++)
            {
                SelectPad(bus, PinControlC, pin, 0); // Disable alternate SPI4 routes.
            }
            SelectPad(bus, PinControlD, 6, 5); // SPI4 SOUT.
            SelectPad(bus, PinControlD, 7, 5); // SPI4 SIN.
        }

        private static void CheckIdleDataOutput(IMachine machine, IBusController bus)
        {
            const uint highImpedance = 1u << 14, outputOnSin = 1u << 8, lsbFirst = 1u << 23;
            const uint pcs2 = 2u << 24, maskTransmit = 1u << 18, frame8 = 7;
            const uint pb1 = 1u << 1, pd6 = 1u << 6, pd7 = 1u << 7;
            const ulong portBInput = 0x40011110, portDInput = 0x40011310;
            var portB = (YuntuGPIO)machine["sysbus.gpiob"];
            var portD = (YuntuGPIO)machine["sysbus.gpiod"];
            var master = (YuntuSPI)machine["sysbus.spi0"];
            var slave = (YuntuSPI)machine["sysbus.spi4"];
            var spiMaster = ConfigureMasterForPinCheck(bus, 0);
            var spiSlave = Instances[4].BaseAddress;
            var slaveClock = IPCBase + 4 * (ulong)Instances[4].ClockIndex;
            SelectNativeSlavePads(bus);
            portB.OnGPIO(1, true);
            portD.OnGPIO(6, true);

            master.Register(slave, 2);
            try
            {
                bus.WriteDoubleWord(slaveClock, ClockRunning | SoftwareReset);
                bus.WriteDoubleWord(slaveClock, ClockRunning);
                bus.WriteDoubleWord(spiSlave + TxConfig, frame8);
                bus.WriteDoubleWord(spiSlave + Control, 1);
                bus.WriteDoubleWord(spiMaster + TxConfig, pcs2 | frame8);
                bus.WriteDoubleWord(spiSlave + Data, 0xa6);
                Equal(0xa6, TransferMasterByte(bus, spiMaster, 0x4a), "slave transmits a word whose last bit is low");
                Equal(0x4a, bus.ReadDoubleWord(spiSlave + Data), "master transmits a word whose last bit is low");
                Equal(0, bus.ReadDoubleWord(portBInput) & pb1, "master retains its last low bit with PCS inactive");
                Equal(0, bus.ReadDoubleWord(portDInput) & pd6, "slave retains its last low bit with PCS inactive");

                bus.WriteDoubleWord(spiMaster + Control, 5 | highImpedance);
                bus.WriteDoubleWord(spiSlave + Control, 1 | highImpedance);
                Equal(pb1, bus.ReadDoubleWord(portBInput) & pb1, "DHZEN releases the master's data pin");
                Equal(pd6, bus.ReadDoubleWord(portDInput) & pd6, "DHZEN releases the slave's data pin");

                portB.OnGPIO(1, false);
                portD.OnGPIO(6, false);
                bus.WriteDoubleWord(spiMaster + Control, 5);
                bus.WriteDoubleWord(spiSlave + Control, 1);
                bus.WriteDoubleWord(spiSlave + TxConfig, lsbFirst | frame8);
                bus.WriteDoubleWord(spiMaster + TxConfig, pcs2 | lsbFirst | frame8);
                bus.WriteDoubleWord(spiSlave + Data, 0x84);
                Equal(0x84, TransferMasterByte(bus, spiMaster, 0xc2), "LSBF preserves the slave word");
                Equal(0xc2, bus.ReadDoubleWord(spiSlave + Data), "LSBF preserves the master word");
                Equal(pb1, bus.ReadDoubleWord(portBInput) & pb1, "LSBF retains the master word's most significant bit");
                Equal(pd6, bus.ReadDoubleWord(portDInput) & pd6, "LSBF retains the slave word's most significant bit");

                bus.WriteDoubleWord(spiSlave + Data, 0x9c);
                bus.WriteDoubleWord(spiMaster + TxConfig, pcs2 | lsbFirst | maskTransmit | frame8);
                RunFor(10000);
                Equal(0x9c, bus.ReadDoubleWord(spiMaster + Data), "the master still receives under MSKTX");
                Equal(pb1, bus.ReadDoubleWord(portBInput) & pb1, "receive-only clocks preserve the last driven master bit");

                bus.WriteDoubleWord(spiSlave + Control, 1 | outputOnSin);
                Equal(pd7, bus.ReadDoubleWord(portDInput) & (pd6 | pd7), "PINCFG moves the retained output from SOUT to SIN");
                bus.WriteDoubleWord(slaveClock, ClockRunning | SoftwareReset);
                Equal(0, bus.ReadDoubleWord(portDInput) & (pd6 | pd7), "SPI reset releases the slave data pins");
            }
            finally
            {
                master.Unregister(slave);
            }
        }

        private static void CheckNativeDualSlave(IMachine machine, IBusController bus)
        {
            var master = (YuntuSPI)machine["sysbus.spi0"];
            var slave = (YuntuSPI)machine["sysbus.spi4"];
            var portB = (YuntuGPIO)machine["sysbus.gpiob"];
            var portD = (YuntuGPIO)machine["sysbus.gpiod"];
            var spiMaster = ConfigureMasterForPinCheck(bus, 0, 0x05020204);
            var spiSlave = Instances[4].BaseAddress;
            var slaveClock = IPCBase + 4 * (ulong)Instances[4].ClockIndex;
            const uint pcs2 = 2u << 24, divideByTwo = 1u << 27, dual = 1u << 16, frame16 = 15;
            const uint maskTransmit = 1u << 18, maskReceive = 1u << 19, resetFifo = 1u << 15;
            const uint highImpedance = 1u << 14;
            const uint frameComplete = 8, transferComplete = 16, transmitUnderflow = 32;
            const uint completion = frameComplete | transferComplete;
            const int masterData0 = 1, masterData1 = 3, slaveData0 = 6, slaveData1 = 7;
            const uint masterDataPins = (1u << masterData0) | (1u << masterData1);
            const uint slaveDataPins = (1u << slaveData0) | (1u << slaveData1);
            const ulong portBInput = 0x40011110, portDInput = 0x40011310;

            SelectNativeSlavePads(bus);
            bus.WriteDoubleWord(slaveClock, ClockRunning | SoftwareReset);
            bus.WriteDoubleWord(slaveClock, ClockRunning);
            portB.OnGPIO(masterData0, false);
            portB.OnGPIO(masterData1, false);
            portD.OnGPIO(slaveData0, false);
            portD.OnGPIO(slaveData1, true);
            master.Register(slave, 2);
            try
            {
                bus.WriteDoubleWord(spiSlave + TxConfig, dual | maskTransmit | frame16);
                bus.WriteDoubleWord(spiSlave + Control, 1);
                bus.WriteDoubleWord(spiSlave + InterruptEnable, completion);
                bus.WriteDoubleWord(spiSlave + Data, 0x7654);
                bus.WriteDoubleWord(spiMaster + TxConfig, pcs2 | divideByTwo | dual | maskReceive | frame16);
                bus.WriteDoubleWord(spiMaster + Data, 0xb693);
                RunFor(7999);
                Equal(FifoSize, bus.ReadDoubleWord(spiSlave + RxFifo), "dual slave waits for eight SCK periods");
                Equal(0, slave.IRQ.IsSet ? 1u : 0u, "dual slave IRQ is clear before frame completion");
                RunFor(1);
                Equal(0xb693, bus.ReadDoubleWord(spiSlave + Data), "dual slave receives the master's 16-bit word");
                Equal(FifoSize, bus.ReadDoubleWord(spiMaster + RxFifo), "master MSKRX discards data during its write");
                Equal(FifoSize | (1u << 8), bus.ReadDoubleWord(spiSlave + TxFifo), "slave MSKTX retains queued data");
                Equal(dual | maskTransmit | frame16, bus.ReadDoubleWord(spiSlave + TxConfig), "slave MSKTX persists for future frames");
                Equal(frameComplete, bus.ReadDoubleWord(spiSlave + Status) & (completion | transmitUnderflow),
                    "dual slave asserts FCIF without underflow or early TCIF");
                Equal(1, slave.IRQ.IsSet ? 1u : 0u, "dual slave FCIF asserts IRQ");
                bus.WriteDoubleWord(spiSlave + Status, frameComplete);
                RunFor(999);
                Equal(0, slave.IRQ.IsSet ? 1u : 0u, "acknowledged FCIF stays clear during hold");
                RunFor(1);
                Equal(transferComplete, bus.ReadDoubleWord(spiSlave + Status) & completion, "dual slave latches TCIF on PCS release");
                Equal(1, slave.IRQ.IsSet ? 1u : 0u, "dual slave TCIF asserts IRQ");
                var retainedMasterSymbol = bus.ReadDoubleWord(portBInput) & masterDataPins;
                bus.WriteDoubleWord(spiSlave + Status, transferComplete);
                RunFor(500);

                bus.WriteDoubleWord(spiSlave + TxFifo, resetFifo);
                bus.WriteDoubleWord(spiSlave + TxConfig, dual | maskReceive | frame16);
                bus.WriteDoubleWord(spiSlave + Data, 0x426d);
                bus.WriteDoubleWord(spiMaster + TxConfig, pcs2 | divideByTwo | frame16);
                bus.WriteDoubleWord(spiMaster + Data, 0x1234);
                RunFor(16_000);
                Equal(0xffff, bus.ReadDoubleWord(spiMaster + Data), "a single-lane peer reads idle from the dual slave");
                Equal(FifoSize | (1u << 8), bus.ReadDoubleWord(spiSlave + TxFifo), "a width mismatch preserves the slave TX word");
                RunFor(1500);
                Equal(0, bus.ReadDoubleWord(spiSlave + Status) & completion, "a width mismatch leaves the slave completion flags clear");

                bus.WriteDoubleWord(spiMaster + TxConfig, pcs2 | divideByTwo | dual | maskTransmit | frame16);
                RunFor(7999);
                Equal(FifoSize, bus.ReadDoubleWord(spiMaster + RxFifo), "dual master read waits for eight SCK periods");
                RunFor(1);
                Equal(0x426d, bus.ReadDoubleWord(spiMaster + Data), "dual master reads the slave's queued 16-bit word");
                Equal(FifoSize, bus.ReadDoubleWord(spiSlave + RxFifo), "slave MSKRX leaves RX FIFO empty");
                Equal(FifoSize, bus.ReadDoubleWord(spiSlave + TxFifo), "dual slave TX consumes its queued word once");
                RunFor(1500);
                Equal(completion, bus.ReadDoubleWord(spiSlave + Status) & completion, "PCS release completes the dual slave transmission");
                Equal(1u << slaveData0, bus.ReadDoubleWord(portDInput) & slaveDataPins,
                    "DHZEN=0 retains the dual slave's final DATA1:DATA0 symbol after PCS release");

                bus.WriteDoubleWord(spiSlave + Status, completion);
                bus.WriteDoubleWord(spiSlave + Control, 1 | highImpedance);
                bus.WriteDoubleWord(spiSlave + Data, 0x426d);
                bus.WriteDoubleWord(spiMaster + TxConfig, pcs2 | divideByTwo | dual | maskTransmit | frame16);
                RunFor(9500);
                Equal(0x426d, bus.ReadDoubleWord(spiMaster + Data), "DHZEN leaves the next selected dual word intact");
                Equal(completion, bus.ReadDoubleWord(spiSlave + Status) & completion, "the second dual slave transmission also releases PCS");
                Equal(1u << slaveData1, bus.ReadDoubleWord(portDInput) & slaveDataPins,
                    "DHZEN=1 releases both dual slave lanes to their input levels");
                Equal(masterDataPins, retainedMasterSymbol,
                    "DHZEN=0 retains the dual master's final DATA1:DATA0 symbol after PCS release");
            }
            finally
            {
                master.Unregister(slave);
                portB.ReleaseExternalInput(masterData0);
                portB.ReleaseExternalInput(masterData1);
                portD.ReleaseExternalInput(slaveData0);
                portD.ReleaseExternalInput(slaveData1);
            }
        }

        private static void CheckNativeSlaveChipSelectPolarity(IMachine machine, IBusController bus)
        {
            const uint slavePcs1 = 1u << 24, masterPcs2 = 2u << 24, frame8 = 7;
            const uint slavePcs1ActiveHigh = 1u << 11, masterPcs2ActiveHigh = 1u << 12;
            const uint frameComplete = 8, transferComplete = 16;
            var master = (YuntuSPI)machine["sysbus.spi0"];
            var slave = (YuntuSPI)machine["sysbus.spi4"];
            var spiMaster = ConfigureMasterForPinCheck(bus, 0);
            var spiSlave = Instances[4].BaseAddress;
            var slaveClock = IPCBase + 4 * (ulong)Instances[4].ClockIndex;
            SelectNativeSlavePads(bus);
            SelectPad(bus, PinControlD, 5, 5); // SPI4 PCS1.

            master.Register(slave, 2);
            try
            {
                bus.WriteDoubleWord(slaveClock, ClockRunning | SoftwareReset);
                bus.WriteDoubleWord(slaveClock, ClockRunning);
                bus.WriteDoubleWord(spiSlave + TxConfig, slavePcs1 | frame8);
                bus.WriteDoubleWord(spiSlave + InterruptEnable, transferComplete);
                bus.WriteDoubleWord(spiSlave + Control, slavePcs1ActiveHigh | 1);
                bus.WriteDoubleWord(spiSlave + Data, 0xc1);

                bus.WriteDoubleWord(spiMaster + TxConfig, masterPcs2 | frame8);
                Equal(0xff, TransferMasterByte(bus, spiMaster, 0x81), "opposite PCS polarities leave the link idle");
                Equal(FifoSize, bus.ReadDoubleWord(spiSlave + RxFifo), "an inactive PCS leaves the slave RX FIFO empty");
                Equal(FifoSize | (1u << 8), bus.ReadDoubleWord(spiSlave + TxFifo), "an inactive PCS preserves queued slave TX data");
                Equal(0, bus.ReadDoubleWord(spiSlave + Status) & (frameComplete | transferComplete), "the slave sees no frame or transfer completion");
                Equal(0, slave.IRQ.IsSet ? 1u : 0u, "inactive PCS keeps the transfer IRQ low");

                bus.WriteDoubleWord(spiMaster + Control, 4);
                bus.WriteDoubleWord(spiMaster + Control, masterPcs2ActiveHigh | 5);
                Equal(0xc1, TransferMasterByte(bus, spiMaster, 0x92), "matching active-high PCS transfers the preserved slave word");
                Equal(0x92, bus.ReadDoubleWord(spiSlave + Data), "slave PCS1 accepts the byte carried by master PCS2");
                Equal(frameComplete | transferComplete, bus.ReadDoubleWord(spiSlave + Status) & (frameComplete | transferComplete),
                    "matching PCS polarity completes the slave frame and transfer");
                Equal(1, slave.IRQ.IsSet ? 1u : 0u, "the real PCS release asserts the slave transfer IRQ");
            }
            finally
            {
                master.Unregister(slave);
            }
        }

        private static void CheckNativeSlaveChipSelectAsData(IMachine machine, IBusController bus)
        {
            var master = (YuntuSPI)machine["sysbus.spi4"];
            var slave = (YuntuSPI)machine["sysbus.spi0"];
            var spiMaster = ConfigureMasterForPinCheck(bus, 4);
            var spiSlave = Instances[0].BaseAddress;
            var slaveClock = IPCBase + 4 * (ulong)Instances[0].ClockIndex;
            const uint slavePcs2 = 2u << 24, masterPcs1 = 1u << 24, phaseOne = 1u << 30, frame8 = 7;
            const uint slavePcs2ActiveHigh = 1u << 12, masterPcs1ActiveHigh = 1u << 11;
            const uint chipSelectAsData = 1u << 15, automaticPcs = 1u << 25;
            const uint completion = 8 | 16;
            SelectNativeSlavePads(bus);
            SelectPad(bus, PinControlD, 5, 5); // SPI4 PCS1 is the master's output.

            master.Register(slave, 1);
            try
            {
                bus.WriteDoubleWord(spiMaster + Control, 4);
                bus.WriteDoubleWord(spiMaster + Control, masterPcs1ActiveHigh | 5);
                bus.WriteDoubleWord(spiMaster + TxConfig, masterPcs1 | phaseOne | frame8);
                bus.WriteDoubleWord(slaveClock, ClockRunning | SoftwareReset);
                bus.WriteDoubleWord(slaveClock, ClockRunning);
                bus.WriteDoubleWord(spiSlave + TxConfig, slavePcs2 | phaseOne | frame8);
                bus.WriteDoubleWord(spiSlave + InterruptEnable, completion);
                bus.WriteDoubleWord(spiSlave + Control, chipSelectAsData | automaticPcs | slavePcs2ActiveHigh | 1);
                bus.WriteDoubleWord(spiSlave + Data, 0xa6);

                Equal(0xff, TransferMasterByte(bus, spiMaster, 0x39), "SPI0 ignores external selection on PCS2 configured as data");
                SelectPad(bus, PinControlE, 6, 0);
                Equal(0xff, TransferMasterByte(bus, spiMaster, 0x4a), "AUTOPCS cannot select the repurposed PCS2 internally");
                Equal(FifoSize, bus.ReadDoubleWord(spiSlave + RxFifo), "neither selection deposits received bytes");
                Equal(FifoSize | (1u << 8), bus.ReadDoubleWord(spiSlave + TxFifo), "neither selection consumes the preloaded slave word");
                Equal(0, bus.ReadDoubleWord(spiSlave + Status) & completion, "repurposed PCS2 produces no completion flags");
                Equal(0, slave.IRQ.IsSet ? 1u : 0u, "repurposed PCS2 produces no completion IRQ");

                SelectPad(bus, PinControlE, 6, 2);
                bus.WriteDoubleWord(spiSlave + Control, slavePcs2ActiveHigh);
                bus.WriteDoubleWord(spiSlave + Control, slavePcs2ActiveHigh | 1);
                Equal(0xa6, TransferMasterByte(bus, spiMaster, 0x5b), "restoring PCS2 restores selection and the first queued reply");
                Equal(0x5b, bus.ReadDoubleWord(spiSlave + Data), "restored PCS2 accepts the master's byte");
                Equal(completion, bus.ReadDoubleWord(spiSlave + Status) & completion, "restored PCS2 completes the transfer");
            }
            finally
            {
                master.Unregister(slave);
            }
        }

        private static void SelectPad(IBusController bus, ulong port, int pin, uint alternateFunction)
            => bus.WriteDoubleWord(port + 4 * (ulong)pin, alternateFunction << 8);

        private sealed class DMAByteSource : IBytePeripheral
        {
            public DMAByteSource(Func<byte> read) => this.read = read;

            public byte ReadByte(long offset) => read();
            public void WriteByte(long offset, byte value) { }
            public void Reset() { }

            private readonly Func<byte> read;
        }

        private static void Equal(uint expected, uint actual, string description)
        {
            if(expected != actual)
            {
                throw new RecoverableException($"{description}: expected 0x{expected:x}, got 0x{actual:x}");
            }
        }

        private const ulong IPCBase = 0x4007d000, DmaMux = 0x40008040, DmaRequests = 0x4000801c;
        private const ulong PinControlB = 0x40013000, PinControlC = 0x40014000, PinControlD = 0x40015000, PinControlE = 0x40016000;
        private const ulong NvicSetPending = 0xe000e200, NvicClearPending = 0xe000e280;
        private const ulong Control = 0, TxConfig = 4, Clock = 8, Status = 0x0c, InterruptEnable = 0x10, Match0 = 0x14;
        private const ulong TxFifo = 0x1c, RxFifo = 0x20, Data = 0x24;
        private const uint ClockStopped = 0x200, ClockRunning = 0x201, SoftwareReset = 2;
        private const uint Mode3EightBits = 0xc0000007, EnableWithDMA = 0x30000001, ReceiveReady = 1;
        private const uint FifoSize = 2u << 24;
        private const uint ByteSwap = 1u << 22;
        private static readonly (ulong BaseAddress, int IRQ, int ClockIndex, byte RxRequest, byte TxRequest, uint FrameTrigger)[] Instances =
        {
            (0x4002a000, 26, 42, 14, 15, 59),
            (0x4002b000, 27, 43, 16, 17, 61),
            (0x4002c000, 28, 44, 18, 19, 77),
            (0x4002d000, 168, 45, 64, 65, 79),
            (0x4002e000, 169, 46, 66, 67, 81),
            (0x4002f000, 170, 47, 68, 69, 83),
        };
    }
}

namespace Antmicro.Renode.Peripherals.SPI
{
    public sealed class YuntuSPITestTarget : ISPIPeripheral
    {
        public List<byte> Bytes { get; } = new List<byte>();
        public int Transmissions { get; private set; }

        public byte Transmit(byte value)
        {
            Bytes.Add(value);
            return (byte)~value;
        }

        public void FinishTransmission() => Transmissions++;

        public void Reset()
        {
            Bytes.Clear();
            Transmissions = 0;
        }
    }
}
