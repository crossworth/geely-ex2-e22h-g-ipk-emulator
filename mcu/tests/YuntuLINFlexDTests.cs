using System;
using System.Collections.Generic;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Peripherals.UART;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuLINFlexDTests
    {
        public static void CheckYuntuLINFlexDUARTPowerDown(this IMachine machine)
        {
            CheckUARTRxDMALowPower(machine, "PowerDown", pcuConfiguration: 1);
            CheckUCOMReceiveAfterPowerDownWake(machine);
        }

        public static void CheckYuntuLINFlexDUARTDeepSleep(this IMachine machine)
            => CheckUARTRxDMALowPower(machine, "DeepSleep", pcuConfiguration: 0);

        public static void CheckYuntuLINFlexDUARTStandby(this IMachine machine)
            => CheckUARTRxDMALowPower(machine, "Standby", pcuConfiguration: 3);

        public static void CheckYuntuLINFlexDUARTTxDMADrain(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const ulong address = SoCUartAddress, dmaBase = 0x40008000, dmaClock = IPCBase + 4 * 8;
            const ulong requestEnable = dmaBase + 0x18, done = dmaBase + 0x24, complete = dmaBase + 4;
            const ulong descriptor = dmaBase + 0x400, frameNanoseconds = 86_834;
            const int transmitCountShift = 13;
            const uint source = 0x20000500, channel = 1, transmitEnable = 1u << 4, transmitCountMask = 7u << transmitCountShift;
            const uint disableRequestOnDone = 1u << 3, interruptOnDone = 1u << 15;
            const byte lateByte = 0xa5;
            var bus = machine.SystemBus;
            var uart = SetUpSoCUart(machine);
            var payload = new byte[] { 30, 31, 32, 33, 34, 35, 36, 37 };
            var sent = new List<byte>();
            uart.CharReceived += sent.Add;
            ConfigureFormat(bus, FifoUart & ~transmitEnable, integerBaud: 65, fractionalBaud: 2);
            bus.WriteDoubleWord(dmaClock, ClockEnable);
            bus.WriteByte(DmaMux, Instances[SoCUartIndex].TxRequest);
            for(var index = 0; index < payload.Length; index++)
            {
                bus.WriteByte(source + (uint)index, payload[index]);
            }
            var iterations = (uint)payload.Length << 16;
            bus.WriteDoubleWord(descriptor, source);
            bus.WriteDoubleWord(descriptor + 4, 1);
            bus.WriteDoubleWord(descriptor + 8, 1);
            bus.WriteDoubleWord(descriptor + 0x10, (uint)(address + TxData));
            bus.WriteDoubleWord(descriptor + 0x14, iterations);
            bus.WriteDoubleWord(descriptor + 0x1c, iterations | disableRequestOnDone | interruptOnDone);
            bus.WriteDoubleWord(requestEnable, channel);
            bus.WriteDoubleWord(address + Control, FifoUart);
            bus.WriteByte(address + TxDmaEnable, 1);

            RunFor(4 * frameNanoseconds);
            Equal(channel, bus.ReadDoubleWord(done) & channel, "TX DMA delivers the entire payload to the UART");
            Equal(channel, bus.ReadDoubleWord(complete) & channel, "the DMA major loop signals completion");
            Equal(0, bus.ReadDoubleWord(requestEnable) & channel, "DREQ disables the completed channel");
            Equal(1, (bus.ReadDoubleWord(address + Control) & transmitCountMask) != 0 ? 1u : 0u,
                "the DMA completion interrupt arrives with bytes still queued for transmission");
            bus.WriteDoubleWord(complete, channel);
            // The SDK completes DMA TX without waiting for the FIFO to drain.
            bus.WriteByte(address + TxDmaEnable, 0);
            bus.WriteDoubleWord(address + Control, FifoUart & ~transmitEnable);

            RunFor(frameNanoseconds);
            var pending = (bus.ReadDoubleWord(address + Control) & transmitCountMask) >> transmitCountShift;
            Equal(1, pending is > 0 and < 4 ? 1u : 0u, "part of the DMA tail remains queued with space for a CPU write");
            bus.WriteByte(address + TxData, lateByte);
            Equal(pending + 1, (bus.ReadDoubleWord(address + Control) & transmitCountMask) >> transmitCountShift,
                "the FIFO accepts a CPU byte while the DMA tail drains");

            RunFor(5 * frameNanoseconds);
            Equal((uint)payload.Length, (uint)sent.Count, "clearing TXEN at DMA completion preserves all accepted bytes");
            for(var index = 0; index < payload.Length; index++)
            {
                Equal(payload[index], sent[index], $"the UART shifts DMA byte {index} in order");
            }
            Equal(1u << transmitCountShift, bus.ReadDoubleWord(address + Control) & (transmitEnable | transmitCountMask),
                "only the late CPU byte remains queued with TXEN clear");
            Equal(0, bus.ReadDoubleWord(DmaRequests) & channel, "draining TX does not reassert a disabled DMA request");

            bus.WriteDoubleWord(address + Control, FifoUart);
            RunFor(frameNanoseconds);
            Equal((uint)payload.Length + 1, (uint)sent.Count, "setting TXEN sends the late CPU byte");
            Equal(lateByte, sent[payload.Length], "the next transfer preserves the CPU byte");
            Equal(0, bus.ReadDoubleWord(address + Control) & transmitCountMask, "the FIFO empties after re-enabling TX");
            uart.CharReceived -= sent.Add;
            Console.WriteLine("LINFlexD drains the UART FIFO after TX DMA completion");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuLINFlexDUARTSimultaneousDMA(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const ulong uartClock = IPCBase + 4 * (27 + SoCUartIndex), dmaClock = IPCBase + 4 * 8;
            const ulong dmaBase = 0x40008000, requestEnable = dmaBase + 0x18, done = dmaBase + 0x24;
            const ulong txDescriptor = dmaBase + 0x400, rxDescriptor = txDescriptor + 0x20;
            const uint txSource = 0x20000500, rxDestination = txSource + 4, active = 1u << 31, activeChannel = 0xfu << 24;
            const uint rxCount = 7u << 10, oneRxByte = 1u << 10, channels = 3;
            const byte outgoing = 0xa5, incoming = 0x6b;
            var bus = machine.SystemBus;
            var uart = SetUpSoCUart(machine);
            var sent = new List<byte>();
            uart.CharReceived += sent.Add;

            bus.WriteDoubleWord(dmaClock, ClockEnable);
            bus.WriteByte(DmaMux, Instances[SoCUartIndex].TxRequest);
            bus.WriteByte(DmaMux + 1, Instances[SoCUartIndex].RxRequest);
            Configure(bus, SoCUartAddress, FifoUart);
            uart.WriteChar(incoming);
            RunFrame();
            Equal(channels, bus.ReadDoubleWord(DmaRequests) & channels, "RX data and TX space request DMA while both channels are disabled");

            bus.WriteDoubleWord(uartClock, 0);
            bus.WriteByte(txSource, outgoing);
            bus.WriteByte(rxDestination, 0xcc);
            PrepareDescriptor(txDescriptor, txSource, (uint)(SoCUartAddress + TxData));
            PrepareDescriptor(rxDescriptor, (uint)(SoCUartAddress + RxData), rxDestination);
            bus.WriteDoubleWord(requestEnable, channels);
            Equal(0, bus.ReadDoubleWord(DmaRequests) & channels, "the closed UART gate suppresses both requests");
            Equal(0, bus.ReadDoubleWord(dmaBase) & active, "both DMA channels stay idle until the IPC gate opens");

            bus.WriteDoubleWord(uartClock, ClockEnable);
            Equal(active, bus.ReadDoubleWord(dmaBase) & (active | activeChannel),
                "simultaneous UART requests grant channel zero before channel one");
            Equal(channels, bus.ReadDoubleWord(DmaRequests) & channels, "DMA sees both UART requests after the IPC gate opens");
            Equal(oneRxByte, bus.ReadDoubleWord(SoCUartAddress + Control) & rxCount,
                "the first TX grant leaves the RX byte in the UART FIFO");

            RunFor(11_000);
            Equal(channels, bus.ReadDoubleWord(done) & channels, "both DMA descriptors complete");
            Equal(incoming, bus.ReadByte(rxDestination), "the RX channel copies the original byte");
            Equal(1, (uint)sent.Count, "the TX channel feeds the UART transmitter once");
            Equal(outgoing, sent[0], "the TX channel delivers the original byte");
            uart.CharReceived -= sent.Add;
            Console.WriteLine("LINFlexD arbitrates simultaneous UART DMA requests together");
            Environment.ExitCode = 0;

            void PrepareDescriptor(ulong descriptor, uint source, uint destination)
            {
                const uint iterations = 1u << 16, fourCycleWait = 2u << 4, disableRequestOnDone = 1u << 3;
                bus.WriteDoubleWord(descriptor, source);
                bus.WriteDoubleWord(descriptor + 8, 1);
                bus.WriteDoubleWord(descriptor + 0x10, destination);
                bus.WriteDoubleWord(descriptor + 0x14, iterations);
                bus.WriteDoubleWord(descriptor + 0x1c, iterations | fourCycleWait | disableRequestOnDone);
            }
        }

        public static void CheckYuntuLINFlexDGuestTransmitTiming(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint entry = 0x20001000, receiveEnable = 1u << 5;
            const byte ucomFiller = 0x7d;
            const int transmitPin = 15;
            var bus = machine.SystemBus;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            var gpio = (YuntuGPIO)machine["sysbus.gpioc"];
            cpu.IsHalted = true;
            var uart = SetUpSoCUart(machine);
            ConfigureFormat(bus, BufferUart & ~receiveEnable);
            bus.WriteDoubleWord(SoCUartAddress + InterruptEnable, TxFlag);
            Equal(Baud, uart.BaudRate, "LINFlexD4 uses 120 Fast Bus cycles per bit");
            Equal(1, gpio.IsDrivingHigh(transmitPin) ? 1u : 0u, "PC15 starts idle");

            // At 10 MIPS, the loads straddle the end of the ten-bit frame by one instruction.
            cpu.AssembleBlock(entry, $@"
movw r0, #{SoCUartAddress & 0xffff}
movt r0, #{SoCUartAddress >> 16}
movs r1, #{ucomFiller}
movs r2, #{TxFlag}
.rept 20
nop
.endr
strb.w r1, [r0, #{TxData}]
.rept 98
nop
.endr
ldr.n r3, [r0, #{Status}]
nop
ldr.n r4, [r0, #{Status}]
nop
str.n r2, [r0, #{Status}]
nop
ldr.n r5, [r0, #{Status}]
wfi
b .");
            cpu.PerformanceInMips = 10;
            cpu.SP = 0x20003000;
            cpu.PC = entry | 1;
            var start = machine.ClockSource.CurrentValue.Ticks;
            ulong? startBit = null;
            var sent = new List<(ulong Time, byte Value)>();
            var reads = new List<(ulong Time, uint Flag)>();
            var edges = new List<(ulong Time, bool High)>();
            ulong Elapsed() => machine.ClockSource.CurrentValue.Ticks - start;
            void RecordPin(uint outputs)
            {
                if((outputs & (1u << transmitPin)) == 0) startBit ??= Elapsed();
            }
            void RecordByte(byte value) => sent.Add((Elapsed(), value));
            void RecordIRQ(bool high) => edges.Add((Elapsed(), high));
            uint RecordRead(uint value, long offset)
            {
                if(offset == (long)Status) reads.Add((Elapsed(), value & TxFlag));
                return value;
            }

            gpio.OutputsChanged += RecordPin;
            uart.CharReceived += RecordByte;
            uart.IRQ.AddStateChangedHook(RecordIRQ);
            bus.SetHookAfterPeripheralRead<uint>(uart, RecordRead);
            try
            {
                cpu.IsHalted = false;
                RunFor(15_000);
            }
            finally
            {
                cpu.IsHalted = true;
                bus.SetHookAfterPeripheralRead<uint>(uart, null);
                uart.IRQ.RemoveStateChangedHook(RecordIRQ);
                uart.CharReceived -= RecordByte;
                gpio.OutputsChanged -= RecordPin;
            }

            if(startBit != 2_400 || sent.Count != 1 || sent[0] != (12_400UL, ucomFiller))
            {
                throw new RecoverableException($"Expected PC15 start at 2400 ns and one UCOM byte at 12400 ns, got start={startBit}, TX={string.Join(", ", sent)}");
            }
            if(reads.Count != 3 || reads[0] != (12_300UL, 0u) || reads[1] != (12_500UL, TxFlag) || reads[2] != (12_900UL, 0u))
            {
                throw new RecoverableException($"Expected UARTSR.DTF clear, set and clear at 12300, 12500 and 12900 ns, got {string.Join(", ", reads)}");
            }
            if(edges.Count != 2 || edges[0] != (12_400UL, true) || edges[1] != (12_700UL, false))
            {
                throw new RecoverableException($"Expected TX IRQ at the end of the stop bit and release at UARTSR W1C, got {string.Join(", ", edges)}");
            }
            Console.WriteLine("LINFlexD4 guest BDRL, PC15, UARTSR and TX IRQ follow the 8N1 frame timing");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuLINFlexDGuestTimeoutReload(this IMachine machine)
            => CheckGuestTimeoutTiming(machine, reload: true);

        public static void CheckYuntuLINFlexDGuestTimeoutStart(this IMachine machine)
            => CheckGuestTimeoutTiming(machine, reload: false);

        private static void CheckGuestTimeoutTiming(IMachine machine, bool reload)
        {
            Environment.ExitCode = 1;
            const uint entry = 0x20001000, normal = 0x80, init = 0x81;
            var bus = machine.SystemBus;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            cpu.IsHalted = true;
            var uart = SetUpSoCUart(machine);
            ConfigureFormat(bus, BufferUart, lineControl: reload ? normal : init);
            bus.WriteWord(SoCUartAddress + TimeoutPreset, (ushort)(reload ? 32 : 1));
            bus.WriteDoubleWord(SoCUartAddress + InterruptEnable, TimeoutFlag);
            Equal(Baud, uart.BaudRate, "one UART timeout period lasts 1000 ns");
            Equal(0, bus.ReadDoubleWord(SoCUartAddress + Status) & TimeoutFlag, "TO starts clear");

            // At 2400 ns shorten the running timeout or leave INIT. No MMIO until after expiry.
            var store = reload ? $"strh.w r1, [r0, #{TimeoutPreset}]" : "strb.n r1, [r0]";
            cpu.AssembleBlock(entry, $@"
movw r0, #{SoCUartAddress & 0xffff}
movt r0, #{SoCUartAddress >> 16}
movs r1, #{(reload ? 1u : normal)}
movs r2, #{TimeoutFlag}
.rept 20
nop
.endr
{store}
.rept 12
nop
.endr
ldr.n r3, [r0, #{Status}]
nop
str.n r2, [r0, #{Status}]
nop
ldr.n r4, [r0, #{Status}]
wfi
b .");
            cpu.PerformanceInMips = 10;
            cpu.SP = 0x20003000;
            cpu.PC = entry | 1;
            var start = machine.ClockSource.CurrentValue.Ticks;
            var edges = new List<(ulong Time, bool High)>();
            void RecordIRQ(bool high) => edges.Add((machine.ClockSource.CurrentValue.Ticks - start, high));
            uart.IRQ.AddStateChangedHook(RecordIRQ);
            try
            {
                cpu.IsHalted = false;
                RunFor(4_900);
            }
            finally
            {
                cpu.IsHalted = true;
                uart.IRQ.RemoveStateChangedHook(RecordIRQ);
            }

            var operation = reload ? "UARTPTO reload" : "LINCR1 INIT exit";
            if(edges.Count != 3 || edges[0] != (3_400UL, true) || edges[1] != (3_900UL, false) || edges[2] != (4_400UL, true))
            {
                throw new RecoverableException($"{operation} must produce timeout, W1C and timeout at 3400, 3900 and 4400 ns, got {string.Join(", ", edges)}");
            }
            Equal(TimeoutFlag, (uint)cpu.GetRegister(3).RawValue & TimeoutFlag, "the guest sees TO at 3700 ns");
            Equal(0, (uint)cpu.GetRegister(4).RawValue & TimeoutFlag, "W1C clears TO before the second timeout");
            Equal(TimeoutFlag, bus.ReadDoubleWord(SoCUartAddress + Status) & TimeoutFlag, "TO returns while the guest waits");
            Console.WriteLine($"LINFlexD4 guest {operation} starts the one-bit receive timeout at the store");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuLINFlexDUARTDMAEnableTiming(this IMachine machine)
        {
            const ulong dmaClock = IPCBase + 4 * 8, uartClock = IPCBase + 4 * (27 + SoCUartIndex);
            const ulong dmaBase = 0x40008000, requestEnable = dmaBase + 0x18, done = dmaBase + 0x24, descriptor = dmaBase + 0x400;
            const uint vectors = 0x20000000, entry = 0x20000100, stack = 0x20003000, memory = 0x20000500;
            const uint iteration = 1u << 16, fourCycleWait = 2u << 4, disableRequestOnDone = 1u << 3;
            const uint cpuMips = 10, instructionsBeforeWrite = 41;
            const uint fifoEmpty = 1u << 2, fifoNotEmpty = 1u << 4, receiveEnable = 1u << 5;
            const byte data = 0x6b;
            var bus = machine.SystemBus;
            var uart = SetUpSoCUart(machine);
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            var sram = (IBusPeripheral)machine["sysbus.sram"];
            var gpio = (YuntuGPIO)machine["sysbus.gpioc"];
            CheckDirection(receive: true);
            CheckDirection(receive: true, stopReceiver: true);
            CheckDirection(receive: false);
            Console.WriteLine("LINFlexD UART DMA requests follow the guest enable store");

            void CheckDirection(bool receive, bool stopReceiver = false)
            {
                cpu.Reset();
                cpu.IsHalted = true;
                bus.WriteDoubleWord(uartClock, ClockEnable | SoftwareReset);
                bus.WriteDoubleWord(uartClock, ClockEnable);
                bus.WriteDoubleWord(dmaClock, ClockEnable | SoftwareReset);
                bus.WriteDoubleWord(dmaClock, ClockEnable);
                bus.WriteByte(DmaMux, receive ? Instances[SoCUartIndex].RxRequest : Instances[SoCUartIndex].TxRequest);
                ConfigureFormat(bus, FifoUart, integerBaud: 65, fractionalBaud: 2);
                if(receive)
                {
                    gpio.OnGPIO(14, true);
                    Drive(false);
                    for(var bit = 0; bit < 8; bit++)
                    {
                        Drive((data & (1 << bit)) != 0);
                    }
                    if(stopReceiver)
                    {
                        bus.WriteDoubleWord(SoCUartAddress + Control, FifoUart & ~receiveEnable);
                    }
                    Drive(true);
                    Equal(fifoNotEmpty, bus.ReadDoubleWord(SoCUartAddress + Status) & (fifoEmpty | fifoNotEmpty),
                        "the PC14 frame queues one byte before RX DMA is enabled");
                }

                bus.WriteByte(memory, receive ? (byte)0xcc : data);
                bus.WriteDoubleWord(descriptor, receive ? (uint)(SoCUartAddress + RxData) : memory);
                bus.WriteDoubleWord(descriptor + 8, 1);
                bus.WriteDoubleWord(descriptor + 0x10, receive ? memory : (uint)(SoCUartAddress + TxData));
                bus.WriteDoubleWord(descriptor + 0x14, iteration);
                bus.WriteDoubleWord(descriptor + 0x1c, iteration | fourCycleWait | disableRequestOnDone);
                bus.WriteDoubleWord(requestEnable, 1);
                Equal(0, bus.ReadDoubleWord(DmaRequests) & 1, "the armed DMA channel still awaits the UART enable bit");

                var address = SoCUartAddress + (receive ? RxDmaEnable : TxDmaEnable);
                bus.WriteDoubleWord(vectors, stack);
                bus.WriteDoubleWord(vectors + 4, entry | 1);
                cpu.VectorTableOffset = vectors;
                cpu.PerformanceInMips = cpuMips;
                cpu.AssembleBlock(entry, $@"
movw r0, #{address & 0xffff}
movt r0, #{address >> 16}
movs r1, #1
.rept {instructionsBeforeWrite - 3}
nop
.endr
strb r1, [r0]
wfi
b .");

                var source = receive ? (IBusPeripheral)uart : sram;
                var sourceOffset = receive ? (long)RxData : memory - 0x1fff0000L;
                var reads = new List<(ulong Time, byte Value)>();
                var transmitted = new List<byte>();
                ulong? enteredAt = null;
                void RecordEntry(ICpuSupportingGdb _, ulong __)
                {
                    cpu.SyncTime();
                    enteredAt ??= machine.ClockSource.CurrentValue.Ticks;
                }

                byte RecordRead(byte value, long offset)
                {
                    if(offset == sourceOffset)
                    {
                        reads.Add((machine.ClockSource.CurrentValue.Ticks, value));
                    }
                    return value;
                }

                cpu.AddHook(entry, RecordEntry);
                bus.SetHookAfterPeripheralRead<byte>(source, RecordRead);
                uart.CharReceived += transmitted.Add;
                try
                {
                    cpu.IsHalted = false;
                    RunFor(100_000);
                }
                finally
                {
                    cpu.IsHalted = true;
                    uart.CharReceived -= transmitted.Add;
                    bus.SetHookAfterPeripheralRead<byte>(source, null);
                    cpu.RemoveHook(entry, RecordEntry);
                }

                Equal(1, (uint)reads.Count, "the UART DMA request performs one source read");
                Equal(data, reads[0].Value, "the DMA source read carries the expected byte");
                const ulong expectedDelay = 1_000 * instructionsBeforeWrite / cpuMips;
                var delay = reads[0].Time - enteredAt;
                if(delay != expectedDelay)
                {
                    var register = receive ? "DMARXE" : "DMATXE";
                    throw new RecoverableException($"{register} enables the DMA request at the guest store: expected {expectedDelay} ns after entry, got {delay?.ToString() ?? "no entry timestamp"}");
                }
                Equal(1, bus.ReadDoubleWord(done) & 1, "one UART DMA request completes the descriptor");
                if(receive)
                {
                    Equal(data, bus.ReadByte(memory), "the RX DMA destination receives the PC14 byte");
                    Equal(fifoEmpty, bus.ReadDoubleWord(SoCUartAddress + Status) & (fifoEmpty | fifoNotEmpty),
                        "reading the last byte by DMA leaves the RX FIFO empty");
                    Equal(stopReceiver ? 0u : receiveEnable, bus.ReadDoubleWord(SoCUartAddress + Control) & receiveEnable,
                        "DMA drains the FIFO independently of RXEN");
                }
                else
                {
                    Equal(1, (uint)transmitted.Count, "the TX DMA word transmits once");
                    Equal(data, transmitted[0], "TX DMA sends the source byte");
                }
            }

            void Drive(bool high)
            {
                gpio.OnGPIO(14, high);
                RunFor(8_684);
            }
        }

        private static void CheckUARTRxDMALowPower(IMachine machine, string mode, uint pcuConfiguration)
        {
            var bus = machine.SystemBus;
            var power = (YuntuPowerController)machine["sysbus.pcu"];
            var clock = (YuntuSystemClock)machine["sysbus.scu"];
            var uart = (YuntuLINFlexD)machine["sysbus.socUart"];
            var route = Instances[SoCUartIndex].Routes[0];
            const ulong pcuControl = 0x4007e00c, uartClock = IPCBase + 4 * (27 + SoCUartIndex);
            const ulong sircControl = ScuBase + 0x14;
            const ulong dmaBase = 0x40008000, dmaClock = IPCBase + 4 * 8;
            const ulong requestEnable = dmaBase + 0x18, descriptor = dmaBase + 0x400;
            const uint destination = 0x20000500, enterInit = 0x81;

            SetFastBusClock(bus);
            // The SIRC stays on in DeepSleep only, which makes all three modes observable.
            bus.WriteDoubleWord(sircControl, bus.ReadDoubleWord(sircControl) & ~0xcu);
            bus.WriteDoubleWord(route.RxMux, route.Function);
            bus.WriteDoubleWord(uartClock, ClockEnable);
            Configure(bus, SoCUartAddress, FifoUart);
            PrepareReceiveDma();

            bus.WriteDoubleWord(pcuControl, pcuConfiguration);
            bus.WriteDoubleWord(requestEnable, 1);
            power.OnGPIO(0, true);
            CheckLowPowerEntry($"an idle DMA-capable UART allows {mode}");
            power.OnGPIO(0, false);
            RunFor(820_000);
            Equal(Baud, uart.BaudRate, "the UART clock is restored before the next frame");

            bus.WriteDoubleWord(requestEnable, 0);
            uart.WriteChar(0xa5);
            RunFrame();
            Equal(0xa5, bus.ReadByte(SoCUartAddress + RxData), "a CPU read drains a UART byte while DMA is disabled");
            power.OnGPIO(0, true);
            CheckLowPowerEntry($"the CPU receive does not hold {mode}");
            power.OnGPIO(0, false);
            RunFor(820_000);

            ReceiveOneDmaByte();
            power.OnGPIO(0, true);
            Equal(1, clock.SlowBusFrequency != 0 ? 1u : 0u, $"UART initialization holds {mode} pending after RX DMA");
            Equal(Baud, uart.BaudRate, "the UART clock stays active while the acknowledgement is pending");
            bus.WriteDoubleWord(SoCUartAddress + LineControl, enterInit);
            CheckLowPowerEntry($"LINCR1.INIT releases the pending {mode} request");
            Equal(0, uart.BaudRate, "the UART clock suspends after low-power entry");
            power.OnGPIO(0, false);

            if(pcuConfiguration == 0)
            {
                const ulong resetStatus = 0x4007f000;
                const uint lpack = 1u << 19, timeoutMicroseconds = 32;
                RunFor(820_000);
                Configure(bus, SoCUartAddress, FifoUart);
                PrepareReceiveDma();
                ReceiveOneDmaByte();
                power.LowPowerAcknowledgeTimeoutMicroseconds = timeoutMicroseconds;
                power.OnGPIO(0, true);
                RunFor(timeoutMicroseconds * 1_000 - 1);
                Equal(0, bus.ReadDoubleWord(resetStatus) & lpack, "the deferred DeepSleep request has one nanosecond until LPACK");
                Equal(1, clock.SlowBusFrequency != 0 ? 1u : 0u, "the slow bus remains active before LPACK");
                RunFor(1);
                RunFor(1_000);
                Equal(lpack, bus.ReadDoubleWord(resetStatus) & lpack, "the outstanding UART acknowledgement raises an LPACK reset");
            }
            Console.WriteLine($"LINFlexD RX DMA releases {mode} on INIT");

            void CheckLowPowerEntry(string description)
            {
                Equal(0, clock.SlowBusFrequency != 0 ? 1u : 0u, description);
                Equal(pcuConfiguration == 1 ? 1u : 0u, power.IsPowerDown ? 1u : 0u, $"{mode} power-down state");
                Equal(pcuConfiguration == 0 ? 12_000_000u : 0u, (uint)clock.SourceFrequency(2), $"{mode} SIRC retention");
            }

            void PrepareReceiveDma()
            {
                bus.WriteDoubleWord(dmaClock, ClockEnable);
                bus.WriteByte(DmaMux, Instances[SoCUartIndex].RxRequest);
                bus.WriteDoubleWord(descriptor, (uint)(SoCUartAddress + RxData));
                bus.WriteDoubleWord(descriptor + 4, 0);
                bus.WriteDoubleWord(descriptor + 8, 1);
                bus.WriteDoubleWord(descriptor + 0x10, destination);
                bus.WriteDoubleWord(descriptor + 0x14, 0x00020001);
                bus.WriteDoubleWord(descriptor + 0x1c, 0x00020000);
                bus.WriteByte(destination, 0xcc);
                bus.WriteByte(destination + 1, 0xcc);
            }

            void ReceiveOneDmaByte()
            {
                bus.WriteDoubleWord(requestEnable, 1);
                uart.WriteChar(0x5a);
                RunFrame();
                Equal(0x5a, bus.ReadByte(destination), "the hardware DMA request delivers the first byte");
                Equal(0xcc, bus.ReadByte(destination + 1), "the DMA major loop still expects a second byte");
                Equal(1, bus.ReadDoubleWord(descriptor + 0x14) >> 16, "the DMA retires one minor loop");
                bus.WriteDoubleWord(requestEnable, 0);
                bus.WriteByte(SoCUartAddress + RxDmaEnable, 0);
                bus.WriteDoubleWord(SoCUartAddress + Control, FifoUart & ~(1u << 5));
            }
        }

        private static void CheckUCOMReceiveAfterPowerDownWake(IMachine machine)
        {
            const ulong address = SoCUartAddress, uartClock = IPCBase + 4 * (27 + SoCUartIndex);
            const ulong wkuClock = IPCBase + 4 * 98, wkuPhysicalPin7 = 0x40062007, pcuControl = 0x4007e00c;
            const ulong bitTime = 8_684, frameTime = 86_834;
            const byte receivedByte = 0x9f;
            const uint receiveReady = 0x204, receiveErrors = 0x181;
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var power = (YuntuPowerController)machine["sysbus.pcu"];
            var reset = (YuntuResetController)machine["sysbus.rcu"];
            var wku = (YuntuWakeupUnit)machine["sysbus.wku"];
            var gpio = (YuntuGPIO)machine["sysbus.gpioc"];
            var route = Instances[SoCUartIndex].Routes[0];
            var uart = SetUpSoCUart(machine);
            ConfigureFormat(bus, BufferUart, integerBaud: 65, fractionalBaud: 2);
            gpio.OnGPIO(14, true);
            uart.WriteChar(0xa5);
            RunFor(frameTime);
            Equal(receiveReady, bus.ReadDoubleWord(address + Status) & receiveReady, "the old UART buffer holds an unread byte");
            gpio.OnGPIO(14, false);
            RunFor(3 * bitTime);
            CheckUartLineState(bus, address, 0x8080, "a second byte is still shifting at UCOM shutdown");

            bus.WriteByte(address + InterruptEnable, 0);
            bus.WriteDoubleWord(route.RxMux, 0);
            bus.WriteDoubleWord(route.TxMux, 0);
            bus.WriteDoubleWord(uartClock, 0);
            bus.WriteDoubleWord(wkuClock, ClockEnable);
            wku.OnGPIO(7, true);
            bus.WriteByte(wkuPhysicalPin7, 0x12); // WKU7 falling edge, interrupt enabled, as armed by both firmware banks.
            bus.WriteDoubleWord(pcuControl, 1);
            power.OnGPIO(0, true);
            Equal(1, power.IsPowerDown ? 1u : 0u, "the deinitialised UCOM allows PowerDown");
            Equal(0, uart.BaudRate, "the UCOM clock is stopped in PowerDown");
            gpio.OnGPIO(14, true);

            var resets = 0u;
            void OnReset(IMachine _)
            {
                resets++;
                cpu.IsHalted = true;
            }

            machine.MachineReset += OnReset;
            try
            {
                wku.OnGPIO(7, false);
                RunFor(20_000);
            }
            finally
            {
                machine.MachineReset -= OnReset;
            }
            Equal(1, resets, "WKU7 triggers one wake reset");
            Equal(1, reset.WasPowerDownWake && !power.IsPowerDown ? 1u : 0u, "WKU7 brings the MCU back to Active");
            Equal(0, bus.ReadDoubleWord(address + Control), "the wake reset clears the previous UART configuration");

            SetUpSoCUart(machine);
            ConfigureFormat(bus, BufferUart, integerBaud: 65, fractionalBaud: 2);
            bus.WriteByte(address + InterruptEnable, (byte)RxFlag);
            gpio.OnGPIO(14, true);
            RunFor(frameTime);
            CheckUartLineState(bus, address, 0x2000, "reopening IPC31 and restoring the UART mux leaves an idle receiver");
            Equal(0, bus.ReadDoubleWord(address + Status) & (receiveReady | receiveErrors), "wake does not replay the old buffer or the partial frame");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "restoring DRIE after wake does not raise a stale IRQ");

            DriveUCOMUntilLastNanosecond(gpio, receivedByte, bitTime, frameTime);
            Equal(0, bus.ReadDoubleWord(address + Status) & receiveReady, "the first frame after wake awaits its stop bit");
            RunFor(1);
            Equal(receiveReady, bus.ReadDoubleWord(address + Status) & (receiveReady | receiveErrors), "the first frame after wake sets DRF and RMB without errors");
            Equal(1, uart.IRQ.IsSet ? 1u : 0u, "the first frame after wake raises the UCOM IRQ");
            Equal(receivedByte, bus.ReadByte(address + RxData), "the first frame after wake comes from the restored PC14 mux");
        }

        private static void DriveUCOMUntilLastNanosecond(YuntuGPIO gpio, byte value, ulong bitTime, ulong frameTime)
        {
            gpio.OnGPIO(14, false);
            RunFor(bitTime);
            for(var bit = 0; bit < 8; bit++)
            {
                gpio.OnGPIO(14, (value & (1 << bit)) != 0);
                RunFor(bitTime);
            }
            gpio.OnGPIO(14, true);
            RunFor(frameTime - 9 * bitTime - 1);
        }

        public static void CheckYuntuLINFlexDInstances(this IMachine machine)
        {
            Environment.ExitCode = 1;
            var bus = machine.SystemBus;
            SetFastBusClock(bus);

            for(var index = 0; index < Instances.Length; index++)
            {
                bus.WriteByte(DmaMux + (ulong)(2 * index), Instances[index].RxRequest);
                bus.WriteByte(DmaMux + (ulong)(2 * index + 1), Instances[index].TxRequest);
            }
            for(var index = 0; index < Instances.Length; index++)
            {
                CheckInstance(machine, bus, index);
            }
            CheckUARTControlWrites(machine, bus);
            CheckUartWakeup(machine, bus);
            CheckUartPinReceive(machine, bus);
            CheckUartPinTransmit(machine, bus);
            CheckLinWakeup(machine, bus);
            CheckLinSoftwareReset(machine, bus);
            var linGpio = (YuntuGPIO)machine["sysbus.gpioa"];
            var echoedTx = linGpio.IsDrivingHigh(3);
            linGpio.OutputsChanged += EchoLinTransmit;
            try
            {
                CheckLinHeader(machine, bus);
                CheckLinTransmitStopBits(machine, bus);
                CheckLinResponse(machine, bus);
                CheckLinReceiveNoise(machine, bus);
                CheckLinReceive(machine, bus);
                CheckLinPayloadFormatting(machine, bus);
                CheckLinMasterDMA(machine, bus);
                CheckLinSlaveHeader(machine, bus);
                CheckLinSlaveResponse(machine, bus);
                CheckLinSlaveFilters(machine, bus);
                CheckLinSlaveReceiveDMA(machine, bus);
                CheckLinSlaveTransmitDMA(machine, bus);
                CheckLinAutoSync(machine, bus);
                CheckLinTimeout(machine, bus);
                CheckLinSlaveResponseTimeout(machine, bus);
                CheckLinSlaveTransmitTimeout(machine, bus);
                CheckLinOutputCompare(machine, bus);
                CheckLinStateInterrupt(machine, bus);
                CheckLinDataDiscard(machine, bus);
                CheckLinTransmitBitError(machine, bus);
            }
            finally
            {
                linGpio.OutputsChanged -= EchoLinTransmit;
            }
            CheckInternalLoopback(machine, bus);
            CheckLinWakeupTransmit(machine, bus);
            CheckLinStuckAtZero(machine, bus);
            CheckUartStuckAtZero(machine, bus);

            Console.WriteLine("IPK LINFlexD instance checks passed");
            Environment.ExitCode = 0;

            void EchoLinTransmit(uint outputs)
            {
                var high = (outputs & (1u << 3)) != 0;
                if(high != echoedTx)
                {
                    echoedTx = high;
                    linGpio.OnGPIO(2, high);
                }
            }
        }

        public static void CheckYuntuLINFlexDGuestGateFault(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint vectors = 0x20000000, entry = 0x20001000, handler = 0x20001100, results = 0x20002000;
            const uint faultStatus = 0xe000ed28, unread = 0xa5, initialDivisor = 65, replacementDivisor = 7;
            const uint uartControl = (uint)(SoCUartAddress + Control), baudDivisor = (uint)(SoCUartAddress + IntegerBaud);
            const ulong ipc = IPCBase + 4 * (27 + SoCUartIndex);
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            bus.WriteDoubleWord(ipc, ClockEnable);
            bus.WriteByte(SoCUartAddress + LineControl, 0x81);
            bus.WriteDoubleWord(uartControl, FifoUart);
            bus.WriteDoubleWord(baudDivisor, initialDivisor);
            bus.WriteDoubleWord(ipc, 0);
            bus.WriteDoubleWord(vectors, 0x20003000);
            bus.WriteDoubleWord(vectors + 4, entry | 1);
            bus.WriteDoubleWord(vectors + 12, handler | 1);
            bus.WriteDoubleWord(results, 0);
            cpu.AssembleBlock(entry, $@"
ldr r0, ={uartControl}
ldr r2, ={results}
movs r1, #{unread}
ldr.n r1, [r0]
str r1, [r2, #4]
movs r1, #{unread}
ldrb.n r1, [r0, #1]
str r1, [r2, #8]
ldr r0, ={baudDivisor}
movs r1, #{replacementDivisor}
strh.n r1, [r0]
ldr r3, ={ipc}
movs r1, #{ClockEnable}
str r1, [r3]
ldrh r1, [r0]
str r1, [r2, #12]
movs r1, #{replacementDivisor}
strh r1, [r0]
ldrh r1, [r0]
str r1, [r2, #64]
ldr r0, ={uartControl}
ldrb r1, [r0, #1]
str r1, [r2, #68]
wfi
b .");
            cpu.AssembleBlock(handler, $@"
ldr r0, ={results}
ldr r1, [r0]
adds r1, #1
str r1, [r0]
lsls r1, #4
adds r0, r0, r1
mrs r1, ipsr
str r1, [r0]
ldr r1, ={faultStatus}
ldr r2, [r1]
str r2, [r0, #4]
ldr r3, [r1, #16]
str r3, [r0, #8]
str r2, [r1]
ldr r1, [sp, #24]
adds r1, #2
str r1, [sp, #24]
bx lr");
            cpu.VectorTableOffset = vectors;
            cpu.PerformanceInMips = 10;
            cpu.IsHalted = false;
            RunFor(100_000);

            Equal(3, bus.ReadDoubleWord(results), "IPC31 rejects word and byte loads and a halfword store");
            CheckFault(results + 16, uartControl);
            CheckFault(results + 32, uartControl + 1);
            CheckFault(results + 48, baudDivisor);
            Equal(unread, bus.ReadDoubleWord(results + 4), "the faulting word load preserves its destination");
            Equal(unread, bus.ReadDoubleWord(results + 8), "the faulting byte load preserves its destination");
            Equal(initialDivisor, bus.ReadDoubleWord(results + 12), "the faulting halfword store preserves LINIBRR");
            Equal(replacementDivisor, bus.ReadDoubleWord(results + 64), "halfword access succeeds with the bus clock");
            Equal(FifoUart >> 8, bus.ReadDoubleWord(results + 68), "byte access succeeds with the bus clock");
            Console.WriteLine("LINFlexD4 guest register access requires the IPC31 bus clock");
            Environment.ExitCode = 0;

            void CheckFault(uint record, uint address)
            {
                Equal(3, bus.ReadDoubleWord(record), "a peripheral BusFault escalates to HardFault");
                Equal(0x8200, bus.ReadDoubleWord(record + 4) & 0xff00, "CFSR reports a precise addressed BusFault");
                Equal(address, bus.ReadDoubleWord(record + 8), "BFAR records the original guest access address");
            }
        }

        public static void CheckYuntuLINFlexDClockPhase(this IMachine machine)
        {
            var bus = machine.SystemBus;
            const int index = 4;
            var uart = (YuntuLINFlexD)machine["sysbus.socUart"];
            var address = FirstInstance + 0x1000 * index;
            var clock = IPCBase + 4 * (27 + index);
            var route = Instances[index].Routes[0];
            var sent = new List<byte>();
            uart.CharReceived += sent.Add;
            SetFastBusClock(bus);
            bus.WriteDoubleWord(route.RxMux, route.Function);
            bus.WriteDoubleWord(route.TxMux, route.Function);
            bus.WriteDoubleWord(clock, ClockEnable);

            bus.WriteDoubleWord(address + LineControl, 0x81);
            bus.WriteDoubleWord(address + IntegerBaud, 7);
            bus.WriteDoubleWord(address + FractionalBaud, 8);
            bus.WriteDoubleWord(address + TimeoutPreset, 10);
            bus.WriteDoubleWord(address + Control, BufferUart);
            bus.WriteDoubleWord(address + LineControl, 0x80);
            bus.WriteDoubleWord(address + InterruptEnable, 0xe);
            bus.WriteByte(address + TxData, 0x41);
            uart.WriteChar(0x52);
            RunFor(1_149);
            Equal(0, bus.ReadDoubleWord(address + TimeoutCounter), "first increment is still synchronizing after five Slow Bus cycles");
            RunFor(1);
            Equal(1, bus.ReadDoubleWord(address + TimeoutCounter), "first increment appears after six Slow Bus cycles");
            RunFor(1351);
            Equal(0, (uint)sent.Count, "first frame is still transmitting before gating");
            Equal(2, bus.ReadDoubleWord(address + TimeoutCounter), "timeout count before gating");

            bus.WriteDoubleWord(clock, 0);
            RunFor(41_000);
            Equal(0, (uint)sent.Count, "transmission pauses while gated");
            Equal(2, bus.ReadDoubleWord(address + TimeoutCounter), "timeout count pauses while gated");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "IRQ stays low while gated");
            bus.WriteDoubleWord(clock, ClockEnable);
            RunFor(7498);
            Equal(0, (uint)sent.Count, "TX stays pending one ns before its deadline");
            Equal(9, bus.ReadDoubleWord(address + TimeoutCounter), "timeout one ns before expiry");
            Equal(0x40, bus.ReadDoubleWord(address + Status), "RX and TX status before the deadline");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "IRQ stays low before the deadline");
            RunFor(1);
            Equal(1, (uint)sent.Count, "one TX byte at the deadline");
            Equal(0x41, sent[0], "transmitted byte");
            Equal(9, bus.ReadDoubleWord(address + TimeoutCounter), "readback keeps the old count at the timeout deadline");
            Equal(0x24e, bus.ReadDoubleWord(address + Status), "RX, TX and timeout are simultaneous");
            Equal(0x52, bus.ReadDoubleWord(address + RxData), "received byte");
            Equal(1, uart.IRQ.IsSet ? 1u : 0u, "IRQ at the deadline");
            RunFor(75);
            bus.WriteDoubleWord(clock, 0);
            RunFor(41_000);
            Equal(9, bus.ReadDoubleWord(address + TimeoutCounter), "gate pauses readback synchronization");
            bus.WriteDoubleWord(clock, ClockEnable);
            RunFor(74);
            Equal(9, bus.ReadDoubleWord(address + TimeoutCounter), "counter wrap is still synchronizing after release");
            RunFor(1);
            Equal(0, bus.ReadDoubleWord(address + TimeoutCounter), "counter wrap appears after six enabled Slow Bus cycles");

            bus.WriteDoubleWord(address + Status, 0x20e);
            bus.WriteByte(address + TxData, 0x42);
            RunFor(2251);
            bus.WriteDoubleWord(address + BidirectionalControl, 0x6200);
            RunFor(250);
            bus.WriteDoubleWord(clock, 0);
            RunFor(41_000);
            Equal(0x6200, bus.ReadDoubleWord(address + BidirectionalControl), "clock gate pauses the abort");
            Equal(1, (uint)sent.Count, "clock gate keeps the aborted frame pending");
            bus.WriteDoubleWord(clock, ClockEnable);
            RunFor(498);
            Equal(0x6200, bus.ReadDoubleWord(address + BidirectionalControl), "abort remains pending one ns before the bit boundary");
            RunFor(1);
            Equal(0x6000, bus.ReadDoubleWord(address + BidirectionalControl), "abort ends at the resumed bit boundary");
            Equal(1, (uint)sent.Count, "aborted byte was discarded");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "abort does not raise the completion IRQ");
            uart.CharReceived -= sent.Add;
            Console.WriteLine("LINFlexD clock phase verified");
        }

        public static void CheckYuntuLINFlexDFractionalBusClock(this IMachine machine)
        {
            const ulong address = SoCUartAddress, clock = IPCBase + 4 * (27 + SoCUartIndex);
            const ulong checksum = address + 0x2c;
            const uint receiveReady = 0x204, timeout = 1u << 3, monitorIdle = 1u << 31;
            var bus = machine.SystemBus;
            var uart = (YuntuLINFlexD)machine["sysbus.socUart"];
            var route = Instances[SoCUartIndex].Routes[0];
            var sent = new List<byte>();
            uart.CharReceived += sent.Add;

            // FIRC × 27 / (2 × 11), Fast Bus /1, Slow Bus /3.
            bus.WriteDoubleWord(ScuBase + 0x20, 0x1a0a11);
            bus.WriteDoubleWord(ScuBase + 4, 2);
            bus.WriteDoubleWord(ScuBase, 1);
            RunFor(600_000);
            bus.WriteDoubleWord(route.RxMux, route.Function);
            bus.WriteDoubleWord(route.TxMux, route.Function);
            bus.WriteDoubleWord(clock, ClockEnable);

            bus.WriteWord(address + LineControl, 0x8081);
            RunFor(1300); // Between Slow Bus edges 51 and 52 since enabling the IPC gate.
            bus.WriteByte(checksum, 0xa6);
            RunFor(74);
            Equal(0, bus.ReadDoubleWord(checksum), "the checksum write awaits Slow Bus edge 54");
            RunFor(1);
            var checksumAtDeadline = bus.ReadDoubleWord(checksum);

            bus.WriteByte(address + LineControl, 0x81);
            bus.WriteDoubleWord(address + IntegerBaud, 5);
            bus.WriteByte(address + FractionalBaud, 1);
            bus.WriteDoubleWord(address + Control, BufferUart);
            bus.WriteByte(address + LineControl, 0x80);
            bus.WriteByte(address + TxData, 0x51);
            uart.WriteChar(0x6b);
            RunFor(6874);
            Equal(0, (uint)sent.Count, "the fractional Fast Bus TX byte waits before 6,875 ns");
            Equal(0, bus.ReadDoubleWord(address + Status) & receiveReady, "the fractional Fast Bus RX byte waits before 6,875 ns");
            RunFor(1);
            Equal(1, (uint)sent.Count, "the fractional Fast Bus TX byte completes at 6,875 ns");
            Equal(0x51, sent[0], "the completed TX byte is preserved");
            Equal(receiveReady, bus.ReadDoubleWord(address + Status) & receiveReady, "the fractional Fast Bus RX byte completes at 6,875 ns");
            Equal(0x6b, bus.ReadByte(address + RxData), "the completed RX byte is preserved");
            Equal(0xa6, checksumAtDeadline, "the checksum write appears exactly at Slow Bus edge 54");

            bus.WriteByte(address + LineControl, 0x81);
            bus.WriteDoubleWord(address + IntegerBaud, 1);
            bus.WriteByte(address + FractionalBaud, 0);
            bus.WriteDoubleWord(address + TimeoutPreset, 1);
            bus.WriteDoubleWord(address + Control, monitorIdle | BufferUart);
            bus.WriteByte(address + LineControl, 0x80);
            bus.WriteByte(address + Status, (byte)timeout);
            bus.WriteByte(address + InterruptEnable, (byte)timeout);
            uart.WriteChar(0x72);
            // Ten frame bits and one idle bit span 1936 carrier cycles in total.
            RunFor(1358);
            Equal(0, bus.ReadDoubleWord(address + Status) & (receiveReady | timeout), "the idle counter waits for the stop bit");
            RunFor(1);
            Equal(receiveReady, bus.ReadDoubleWord(address + Status) & (receiveReady | timeout), "the stop bit ends at 1359 ns");
            Equal(0x72, bus.ReadByte(address + RxData), "idle monitoring preserves the completed RX byte");
            RunFor(134);
            Equal(0, bus.ReadDoubleWord(address + Status) & timeout, "one idle bit has not elapsed at 1493 ns");
            RunFor(1);
            Equal(timeout, bus.ReadDoubleWord(address + Status) & timeout, "the stop bit and idle timeout share a clock phase");
            Equal(1, uart.IRQ.IsSet ? 1u : 0u, "TOIE asserts the IRQ at the idle deadline");

            uart.CharReceived -= sent.Add;
            Console.WriteLine("LINFlexD exact fractional bus clocks verified");
        }

        public static void CheckYuntuLINFlexDConsecutiveFrames(this IMachine machine)
        {
            const ulong address = SoCUartAddress, clock = IPCBase + 4 * (27 + SoCUartIndex);
            const uint timeout = 1 << 3;
            var bus = machine.SystemBus;
            var uart = SetUpSoCUart(machine);
            var sent = new List<byte>();
            uart.CharReceived += sent.Add;

            bus.WriteByte(address + LineControl, 0x81);
            bus.WriteDoubleWord(address + IntegerBaud, 65);
            bus.WriteByte(address + FractionalBaud, 2);
            bus.WriteDoubleWord(address + TimeoutPreset, 10);
            bus.WriteDoubleWord(address + Control, FifoUart);
            bus.WriteByte(address + LineControl, 0x80);
            bus.WriteByte(address + Status, (byte)timeout);
            bus.WriteByte(address + InterruptEnable, (byte)timeout);
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "timeout IRQ is clear before starting the burst");

            bus.WriteByte(address + TxData, 0x41);
            bus.WriteByte(address + TxData, 0x42);
            bus.WriteByte(address + TxData, 0x43);
            uart.WriteChar(0x41);
            uart.WriteChar(0x42);
            uart.WriteChar(0x43);
            RunFor(86_833);
            CheckProgress(0, 0, "one ns before the first frame completes");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "first timeout is pending");
            RunFor(1);
            CheckProgress(1, 1, "first frame completes at 86,834 ns");
            Equal(1, uart.IRQ.IsSet ? 1u : 0u, "first timeout raises the IRQ");
            bus.WriteByte(address + Status, (byte)timeout);

            RunFor(100);
            bus.WriteDoubleWord(clock, 0);
            RunFor(100_000);
            bus.WriteDoubleWord(clock, ClockEnable);
            RunFor(86_732);
            CheckProgress(1, 1, "one ns before the second frame completes");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "second timeout keeps its fractional phase across clock gating");
            RunFor(1);
            CheckProgress(2, 2, "second frame completes at 173,667 ns of active clock");
            Equal(1, uart.IRQ.IsSet ? 1u : 0u, "second timeout raises the IRQ");
            bus.WriteByte(address + Status, (byte)timeout);

            RunFor(86_832);
            CheckProgress(2, 2, "one ns before the third frame completes");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "third timeout is pending");
            RunFor(1);
            CheckProgress(3, 3, "third frame completes at 260,500 ns of active clock");
            Equal(1, uart.IRQ.IsSet ? 1u : 0u, "third timeout raises the IRQ");
            for(var index = 0; index < 3; index++)
            {
                Equal((uint)(0x41 + index), sent[index], $"TX burst byte {index}");
                Equal(sent[index], bus.ReadByte(address + RxData), $"RX burst byte {index}");
            }
            bus.WriteByte(address + Status, (byte)timeout);

            RunFor(86_834);
            Equal(1, uart.IRQ.IsSet ? 1u : 0u, "the periodic timeout also runs while the link is idle");
            bus.WriteByte(address + Status, (byte)timeout);
            CheckFrameAfterIdle(0x44, 3);
            RunFor(10);
            CheckFrameAfterIdle(0x45, 4);

            uart.CharReceived -= sent.Add;
            Console.WriteLine("LINFlexD consecutive frames verified");

            void CheckFrameAfterIdle(byte value, uint previousCount)
            {
                bus.WriteByte(address + TxData, value);
                uart.WriteChar(value);
                RunFor(86_833);
                CheckProgress(previousCount, 0, "an idle gap starts a fresh frame phase");
                RunFor(1);
                CheckProgress(previousCount + 1, 1, "isolated frame completes after 86,834 ns");
                Equal(value, sent[sent.Count - 1], "TX data after the idle gap");
                Equal(value, bus.ReadByte(address + RxData), "RX data after the idle gap");
            }

            void CheckProgress(uint transmitted, uint received, string description)
            {
                Equal(transmitted, (uint)sent.Count, $"{description} TX count");
                Equal(received, (bus.ReadDoubleWord(address + Control) >> 10) & 7u, $"{description} RX FIFO count");
            }
        }

        public static void CheckYuntuLINFlexDTransmitAbort(this IMachine machine)
        {
            const ulong address = SoCUartAddress, clock = IPCBase + 4 * (27 + SoCUartIndex);
            const ulong requests = address + BidirectionalControl, tx = address + TxData;
            const uint idle = 0x6000, abortPending = idle | 1u << 9, dataRequest = 1u << 10;
            const uint threeByteBuffer = BufferUart | 2u << 13, txFifo = BufferUart | 1u << 8;
            var bus = machine.SystemBus;
            var uart = SetUpSoCUart(machine);
            var sent = new List<byte>();
            uart.CharReceived += sent.Add;

            ConfigureFormat(bus, threeByteBuffer);
            bus.WriteWord(requests, (ushort)(idle | dataRequest));
            Equal(0, bus.ReadDoubleWord(requests) & dataRequest, "UART cannot arm LIN DTRQ without a header");
            bus.WriteByte(address + InterruptEnable, (byte)TxFlag);
            WriteBuffer(0x41, 0x42, 0x43);
            uart.WriteChar(0x78);
            RunFor(12_251);
            CheckSent("first buffer byte before abort", 0x41);
            Equal(0x244, bus.ReadDoubleWord(address + Status), "RX completed while the buffer transmission remains active");
            bus.WriteByte(requests + 1, (byte)(abortPending >> 8));
            bus.WriteDoubleWord(requests, idle);
            Equal(abortPending, bus.ReadDoubleWord(requests), "hardware owns the pending abort bit");
            RunFor(748);
            Equal(abortPending, bus.ReadDoubleWord(requests), "abort waits through the current bit");
            CheckSent("before the buffer abort boundary", 0x41);
            RunFor(1);
            Equal(idle, bus.ReadDoubleWord(requests), "abort clears at the bit boundary");
            Equal(0x244, bus.ReadDoubleWord(address + Status), "buffer abort leaves the RX flags and DTF unchanged");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "abort does not raise a transmission completion IRQ");
            RunFor(40_000);
            CheckSent("the buffer suffix was discarded", 0x41);
            Equal(0x78, bus.ReadByte(address + RxData), "buffer abort preserves RX data");

            WriteBuffer(0x44, 0x45, 0x46);
            RunFor(30_000);
            CheckSent("the next buffer transmission completes", 0x41, 0x44, 0x45, 0x46);
            Equal(1, uart.IRQ.IsSet ? 1u : 0u, "a complete buffer transmission raises the IRQ");
            bus.WriteByte(address + Status, (byte)TxFlag);
            bus.WriteDoubleWord(requests, abortPending);
            Equal(idle, bus.ReadDoubleWord(requests), "idle abort acknowledges immediately");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "idle abort leaves the IRQ clear");

            CheckDriverRestart();

            ConfigureFormat(bus, txFifo);
            sent.Clear();
            bus.WriteByte(tx, 0x51);
            bus.WriteByte(tx, 0x52);
            bus.WriteByte(tx, 0x53);
            RunFor(1_250);
            bus.WriteDoubleWord(requests, abortPending);
            Equal(2, ReadTxCount(), "two FIFO words wait behind the active word");
            RunFor(250);
            bus.WriteDoubleWord(clock, 0);
            bus.WriteDoubleWord(ScuBase + 4, 0x10002);
            RunFor(40_000);
            Equal(abortPending, bus.ReadDoubleWord(requests), "the IPC gate pauses a pending FIFO abort");
            CheckSent("while the TX clock is gated");
            bus.WriteDoubleWord(clock, ClockEnable);
            RunFor(999);
            Equal(abortPending, bus.ReadDoubleWord(requests), "FIFO abort is pending one ns before the resumed bit boundary");
            Equal(2, ReadTxCount(), "the next FIFO word waits for the resumed bit boundary");
            RunFor(1);
            Equal(idle, bus.ReadDoubleWord(requests), "FIFO abort accounts for remaining bus cycles at the new frequency");
            CheckSent("the active FIFO word was aborted");
            Equal(1, ReadTxCount(), "the next FIFO word starts shifting at the abort boundary");
            RunFor(40_000);
            CheckSent("the queued FIFO words are transmitted in order", 0x52, 0x53);
            Equal(0x40, bus.ReadDoubleWord(address + Status), "the FIFO reports space after sending the remaining words");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "FIFO abort leaves the IRQ clear");

            ConfigureFormat(bus, txFifo);
            sent.Clear();
            bus.WriteByte(tx, 0x54);
            RunFor(1_000);
            bus.WriteDoubleWord(requests, abortPending);
            Equal(abortPending, bus.ReadDoubleWord(requests), "the final FIFO abort is pending");
            bus.WriteByte(address + LineControl, 0x81);
            Equal(idle, bus.ReadDoubleWord(requests), "entering INIT clears the pending abort");
            RunFor(20_000);
            CheckSent("INIT cancels the abort deadline");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "entering INIT clears the final IRQ");

            uart.CharReceived -= sent.Add;
            Console.WriteLine("LINFlexD transmission abort verified");

            void CheckDriverRestart()
            {
                const uint txEnable = 1u << 4;
                sent.Clear();
                ConfigureFormat(bus, BufferUart & ~txEnable);
                Send(0x55);
                RunFor(3_000);
                Disable();
                Send(0x33);
                Disable();
                Send(0xa5);
                RunFor(7_000);
                CheckSent("only the word already shifting drains", 0x55);
                CheckPending();
                RunFor(9_999);
                CheckSent("one nanosecond before the replacement finishes", 0x55);
                CheckPending();
                RunFor(1);
                CheckSent("the second restart replaces the queued word", 0x55, 0xa5);
                Equal(TxFlag, bus.ReadDoubleWord(address + Status) & TxFlag, "the replacement sets DTF");
                Equal(1, uart.IRQ.IsSet ? 1u : 0u, "the replacement raises the TX IRQ");
                bus.WriteByte(address + Status, (byte)TxFlag);
                Equal(0, uart.IRQ.IsSet ? 1u : 0u, "acknowledging the replacement clears the TX IRQ");

                Send(0x61);
                RunFor(3_000);
                Disable();
                RunFor(7_000);
                CheckSent("disabling TX without a restart drains the active word", 0x55, 0xa5, 0x61);
                CheckPending();

                void Send(byte value)
                {
                    bus.WriteDoubleWord(address + Control, BufferUart);
                    bus.WriteByte(address + Status, (byte)TxFlag);
                    bus.WriteByte(tx, value);
                    bus.WriteDoubleWord(address + InterruptEnable, TxFlag);
                }

                void Disable()
                {
                    // The interrupt driver aborts by clearing DTIE and TXEN without issuing ABRQ.
                    bus.WriteDoubleWord(address + InterruptEnable, 0);
                    bus.WriteDoubleWord(address + Control, BufferUart & ~txEnable);
                }

                void CheckPending()
                {
                    Equal(0, bus.ReadDoubleWord(address + Status) & TxFlag, "a canceled word cannot set DTF");
                    Equal(0, uart.IRQ.IsSet ? 1u : 0u, "only the replacement can raise the TX IRQ");
                }
            }

            void WriteBuffer(byte first, byte second, byte third)
            {
                bus.WriteByte(tx + 1, second);
                bus.WriteByte(tx + 2, third);
                bus.WriteByte(tx, first);
            }

            uint ReadTxCount() => (bus.ReadDoubleWord(address + Control) >> 13) & 7u;

            void CheckSent(string description, params byte[] expected)
            {
                Equal((uint)expected.Length, (uint)sent.Count, $"{description} byte count");
                for(var index = 0; index < expected.Length; index++)
                {
                    Equal(expected[index], sent[index], $"{description} byte {index}");
                }
            }
        }

        public static void CheckYuntuLINFlexDBaudConfiguration(this IMachine machine)
        {
            const ulong address = SoCUartAddress;
            const uint enterInit = 0x81, normalMode = 0x80, sleepMode = 0x82;
            var bus = machine.SystemBus;
            var uart = SetUpSoCUart(machine);
            var sent = new List<byte>();
            uart.CharReceived += sent.Add;

            bus.WriteDoubleWord(address + LineControl, enterInit);
            bus.WriteDoubleWord(address + IntegerBaud, 65);
            bus.WriteDoubleWord(address + FractionalBaud, 2);
            bus.WriteDoubleWord(address + TimeoutPreset, 10);
            bus.WriteDoubleWord(address + Control, BufferUart);
            bus.WriteDoubleWord(address + GlobalControl, 0);
            bus.WriteDoubleWord(address + LineControl, normalMode);
            bus.WriteDoubleWord(address + InterruptEnable, 0xe);
            bus.WriteByte(address + TxData, 0x41);
            uart.WriteChar(0x52);

            RunFor(20_000);
            Equal(2, bus.ReadDoubleWord(address + TimeoutCounter), "timeout count before writes in normal mode");
            bus.WriteWord(address + IntegerBaud, 4);
            bus.WriteByte(address + FractionalBaud, 15);
            Equal(65, bus.ReadDoubleWord(address + IntegerBaud), "normal mode preserves the integer divisor");
            Equal(2, bus.ReadDoubleWord(address + FractionalBaud), "normal mode preserves the fractional divisor");
            Equal(2, bus.ReadDoubleWord(address + TimeoutCounter), "normal mode preserves the timeout count");

            RunFor(66_833);
            Equal(0, (uint)sent.Count, "TX remains pending one ns before the original deadline");
            Equal(9, bus.ReadDoubleWord(address + TimeoutCounter), "timeout count one ns before the original deadline");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "RX, TX and timeout IRQ remains low before the original deadline");
            RunFor(1);
            Equal(1, (uint)sent.Count, "TX completes on the original deadline");
            Equal(0x41, sent[0], "byte transmitted at the original divisor");
            Equal(0x52, bus.ReadDoubleWord(address + RxData), "byte received at the original divisor");
            Equal(0xe, bus.ReadDoubleWord(address + Status) & 0xe, "RX, TX and timeout flags at the original deadline");
            Equal(1, uart.IRQ.IsSet ? 1u : 0u, "IRQ rises at the original deadline");

            bus.WriteDoubleWord(address + LineControl, sleepMode);
            bus.WriteDoubleWord(address + IntegerBaud, 1);
            bus.WriteDoubleWord(address + FractionalBaud, 0);
            Equal(65, bus.ReadDoubleWord(address + IntegerBaud), "sleep mode preserves the integer divisor");
            Equal(2, bus.ReadDoubleWord(address + FractionalBaud), "sleep mode preserves the fractional divisor");

            bus.WriteDoubleWord(address + LineControl, enterInit);
            bus.WriteDoubleWord(address + IntegerBaud, 0xfff00007);
            bus.WriteWord(address + FractionalBaud, 0xfff8);
            Equal(7, bus.ReadDoubleWord(address + IntegerBaud), "initialization mode accepts only defined integer divisor bits");
            Equal(8, bus.ReadDoubleWord(address + FractionalBaud), "initialization mode accepts only defined fractional divisor bits");
            bus.WriteDoubleWord(address + LineControl, normalMode);
            bus.WriteByte(address + TxData, 0x42);
            uart.WriteChar(0x53);

            RunFor(9_999);
            Equal(1, (uint)sent.Count, "second TX frame remains pending one ns before the new deadline");
            Equal(9, bus.ReadDoubleWord(address + TimeoutCounter), "timeout count one ns before the new deadline");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "IRQ stays low before the new deadline");
            RunFor(1);
            Equal(2, (uint)sent.Count, "second TX frame completes on the new deadline");
            Equal(0x42, sent[1], "byte transmitted at the new divisor");
            Equal(0x53, bus.ReadDoubleWord(address + RxData), "byte received at the new divisor");
            Equal(1, uart.IRQ.IsSet ? 1u : 0u, "IRQ rises at the new deadline");

            uart.CharReceived -= sent.Add;
            CheckGuestUartTransmit(machine, bus, uart);
            CheckGuestUartInterrupt(machine, bus, uart, TxFlag);
            CheckGuestUartTransmitDisable(machine, bus, uart);
            Console.WriteLine("LINFlexD baud configuration verified");
        }

        private static void CheckGuestUartTransmit(IMachine machine, IBusController bus, YuntuLINFlexD uart)
        {
            const uint vectors = 0x20000000, entry = 0x20000100, stack = 0x20003000;
            const uint cpuMips = 10, instructionsBeforeWrite = 41;
            const ulong firstDataBit = 8_684, stopBit = 78_150, frameTime = 86_834;
            const byte ucomFiller = 0x7d;
            const int transmitPin = 15;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            var gpio = (YuntuGPIO)machine["sysbus.gpioc"];
            RunTrial(useBoundary: true);
            RunTrial(useBoundary: false);

            void RunTrial(bool useBoundary)
            {
                cpu.Reset();
                cpu.IsHalted = true;
                ConfigureFormat(bus, BufferUart & ~(1u << 5), integerBaud: 65, fractionalBaud: 2);
                bus.WriteByte(SoCUartAddress + InterruptEnable, (byte)TxFlag);
                Equal(1, gpio.IsDrivingHigh(transmitPin) ? 1u : 0u, "PC15 is recessive before the guest writes BDRL");

                var separator = useBoundary ? "b.n write_data" : "nop";
                bus.WriteDoubleWord(vectors, stack);
                bus.WriteDoubleWord(vectors + 4, entry | 1);
                cpu.VectorTableOffset = vectors;
                cpu.PerformanceInMips = cpuMips;
                cpu.AssembleBlock(entry, $@"
movw r0, #{SoCUartAddress & 0xffff}
movt r0, #{SoCUartAddress >> 16}
movs r1, #{ucomFiller}
.rept {instructionsBeforeWrite - 4}
nop
.endr
{separator}
write_data:
strb r1, [r0, #0x{TxData:x}]
wfi
b .");

                ulong? enteredAt = null, completedAt = null;
                var edgeHigh = true;
                var edges = new List<(ulong Time, bool High)>();
                var emitted = new List<byte>();
                void RecordEntry(ICpuSupportingGdb _, ulong __)
                {
                    cpu.SyncTime();
                    enteredAt ??= machine.ClockSource.CurrentValue.Ticks;
                }

                void RecordPin(uint outputs)
                {
                    var high = (outputs & (1u << transmitPin)) != 0;
                    if(edgeHigh != high)
                    {
                        edgeHigh = high;
                        edges.Add((machine.ClockSource.CurrentValue.Ticks, high));
                    }
                }

                void RecordInterrupt(bool asserted)
                {
                    if(asserted)
                    {
                        completedAt ??= machine.ClockSource.CurrentValue.Ticks;
                    }
                }

                cpu.AddHook(entry, RecordEntry);
                gpio.OutputsChanged += RecordPin;
                uart.CharReceived += emitted.Add;
                uart.IRQ.AddStateChangedHook(RecordInterrupt);
                try
                {
                    cpu.IsHalted = false;
                    RunFor(100_000);
                }
                finally
                {
                    cpu.IsHalted = true;
                    uart.IRQ.RemoveStateChangedHook(RecordInterrupt);
                    uart.CharReceived -= emitted.Add;
                    gpio.OutputsChanged -= RecordPin;
                    cpu.RemoveHook(entry, RecordEntry);
                }

                Equal(1, (uint)emitted.Count, "the guest BDRL write transmits one byte");
                Equal(ucomFiller, emitted[0], "the transmitted UCOM byte comes from the guest BDRL store");
                Equal(1, edges.Count >= 3 && !edges[0].High && edges[1].High && edges[^1].High ? 1u : 0u,
                    "PC15 exposes the start, first data bit and final stop bit");
                var startAt = edges[0].Time;
                const ulong expectedStart = 1_000 * instructionsBeforeWrite / cpuMips;
                var startDelay = startAt - enteredAt;
                if(startDelay != expectedStart)
                {
                    var layout = useBoundary ? "split block" : "same block";
                    throw new RecoverableException($"PC15 starts at the guest BDRL store time ({layout}): expected {expectedStart} ns after entry, got {startDelay?.ToString() ?? "no entry timestamp"}");
                }
                Equal((uint)firstDataBit, (uint)(edges[1].Time - startAt), "PC15 presents bit zero one original bit period after start");
                Equal((uint)stopBit, (uint)(edges[^1].Time - startAt), "PC15 enters the stop bit after the nine leading periods");
                Equal(1, completedAt == startAt + frameTime ? 1u : 0u, "DTIE asserts after the original stop bit ends");
                Equal(TxFlag, bus.ReadDoubleWord(SoCUartAddress + Status) & TxFlag, "the guest byte leaves DTF set");
            }
        }

        private static void CheckGuestUartTransmitDisable(IMachine machine, IBusController bus, YuntuLINFlexD uart)
        {
            const uint vectors = 0x20000000, entry = 0x20000100, stack = 0x20003000;
            const uint cpuMips = 10, instructionsBeforeWrite = 41;
            const uint transmitEnable = 1 << 4, receiveComplete = 1 << 2;
            const ulong frameTime = 86_834;
            const int transmitPin = 15, gpioInput = 0x10;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            var gpio = (YuntuGPIO)machine["sysbus.gpioc"];
            RunTrial(useBoundary: true);
            RunTrial(useBoundary: false);

            void RunTrial(bool useBoundary)
            {
                cpu.Reset();
                cpu.IsHalted = true;
                ConfigureFormat(bus, BufferUart, integerBaud: 65, fractionalBaud: 2);
                gpio.OnGPIO(transmitPin, true);
                bus.WriteByte(SoCUartAddress + InterruptEnable, (byte)TxFlag);
                bus.WriteByte(SoCUartAddress + TxData, 0x7d);
                uart.WriteChar(0x52);
                RunFor(frameTime);
                Equal(TxFlag | receiveComplete, bus.ReadDoubleWord(SoCUartAddress + Status) & (TxFlag | receiveComplete),
                    "both frame flags are pending before UARTCR.TXEN is cleared");
                Equal(1, gpio.IsDrivingHigh(transmitPin) ? 1u : 0u, "PC15 actively drives idle high before the guest disables TX");
                bus.WriteByte(SoCUartAddress + InterruptEnable, 0);
                Equal(0, uart.IRQ.IsSet ? 1u : 0u, "the final TX handler masks DTIE before disabling TX");

                var separator = useBoundary ? "b.n disable_tx" : "nop";
                bus.WriteDoubleWord(vectors, stack);
                bus.WriteDoubleWord(vectors + 4, entry | 1);
                cpu.VectorTableOffset = vectors;
                cpu.PerformanceInMips = cpuMips;
                cpu.AssembleBlock(entry, $@"
movw r0, #{SoCUartAddress & 0xffff}
movt r0, #{SoCUartAddress >> 16}
ldr r1, [r0, #0x{Control:x}]
bic r1, r1, #{transmitEnable}
.rept {instructionsBeforeWrite - 5}
nop
.endr
{separator}
disable_tx:
str r1, [r0, #0x{Control:x}]
wfi
b .");

                ulong? enteredAt = null, releasedAt = null;
                void RecordEntry(ICpuSupportingGdb _, ulong __)
                {
                    cpu.SyncTime();
                    enteredAt ??= machine.ClockSource.CurrentValue.Ticks;
                }

                void RecordPin(uint outputs)
                {
                    if((outputs & (1u << transmitPin)) == 0)
                    {
                        releasedAt ??= machine.ClockSource.CurrentValue.Ticks;
                    }
                }

                cpu.AddHook(entry, RecordEntry);
                gpio.OutputsChanged += RecordPin;
                try
                {
                    cpu.IsHalted = false;
                    RunFor(20_000);
                }
                finally
                {
                    cpu.IsHalted = true;
                    gpio.OutputsChanged -= RecordPin;
                    cpu.RemoveHook(entry, RecordEntry);
                }

                const ulong expectedRelease = 1_000 * instructionsBeforeWrite / cpuMips;
                var releaseDelay = releasedAt - enteredAt;
                if(releaseDelay != expectedRelease)
                {
                    var layout = useBoundary ? "split block" : "same block";
                    throw new RecoverableException($"PC15 drive releases at the guest UARTCR store time ({layout}): expected {expectedRelease} ns after entry, got {releaseDelay?.ToString() ?? "no timestamp"}");
                }
                Equal(0, gpio.IsDrivingHigh(transmitPin) ? 1u : 0u, "PC15 no longer drives high after disabling TX");
                Equal(1u << transmitPin, gpio.ReadDoubleWord(gpioInput) & (1u << transmitPin),
                    "released PC15 follows the external high level");
                Equal(BufferUart & ~transmitEnable, bus.ReadDoubleWord(SoCUartAddress + Control), "the guest preserves RXEN");
                Equal(TxFlag | receiveComplete, bus.ReadDoubleWord(SoCUartAddress + Status) & (TxFlag | receiveComplete),
                    "disabling TX preserves DTF and DRF until acknowledged");
                bus.WriteByte(SoCUartAddress + Status, (byte)TxFlag);
                Equal(receiveComplete, bus.ReadDoubleWord(SoCUartAddress + Status) & (TxFlag | receiveComplete),
                    "acknowledging DTF leaves DRF pending");
                Equal(0x52, bus.ReadByte(SoCUartAddress + RxData), "disabling TX preserves the pending RX byte");
            }
        }

        public static void CheckYuntuLINFlexDTimeoutWrap(this IMachine machine)
        {
            const ulong address = SoCUartAddress;
            const uint timeout = 1 << 3, receiveEnable = 1 << 5;
            var bus = machine.SystemBus;
            var uart = (YuntuLINFlexD)machine["sysbus.socUart"];
            bus.WriteDoubleWord(ScuBase + 4, 0x10001); // 48 MHz Fast Bus, 24 MHz Slow Bus.
            bus.WriteDoubleWord(IPCBase + 4 * (27 + SoCUartIndex), ClockEnable);
            bus.WriteDoubleWord(address + LineControl, 0x81);
            bus.WriteDoubleWord(address + IntegerBaud, 1);
            bus.WriteDoubleWord(address + FractionalBaud, 0);
            bus.WriteDoubleWord(address + TimeoutPreset, 4);
            bus.WriteDoubleWord(address + Control, BufferUart);
            bus.WriteDoubleWord(address + LineControl, 0x80);
            bus.WriteDoubleWord(address + InterruptEnable, timeout);

            RunFor(1_333);
            Equal(0, bus.ReadDoubleWord(address + Status) & timeout, "before 64 Fast Bus cycles");
            RunFor(1);
            Equal(timeout, bus.ReadDoubleWord(address + Status) & timeout, "timeout at 64 Fast Bus cycles");
            Equal(1, uart.IRQ.IsSet ? 1u : 0u, "timeout IRQ follows the internal deadline");
            RunFor(249);
            Equal(3, bus.ReadDoubleWord(address + TimeoutCounter), "UARTCTO retains the previous count through the 37th Slow Bus edge");
            RunFor(1);
            Equal(0, bus.ReadDoubleWord(address + TimeoutCounter), "UARTCTO reflects wrap at the 38th Slow Bus edge");

            bus.WriteByte(address + Control, (byte)(BufferUart & ~receiveEnable));
            bus.WriteByte(address + Status, (byte)timeout);
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "the previous timeout is acknowledged with RXEN cleared");
            bus.WriteWord(address + TimeoutPreset, 0);
            Equal(timeout, bus.ReadDoubleWord(address + Status) & timeout, "writing zero to UARTPTO immediately sets TO with RXEN cleared");
            Equal(1, uart.IRQ.IsSet ? 1u : 0u, "the zero-preset timeout asserts the enabled IRQ");
            bus.WriteByte(address + Status, (byte)timeout);
            RunFor(2_000);
            Equal(0, bus.ReadDoubleWord(address + Status) & timeout, "a disabled receiver has no periodic timeout after W1C");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "acknowledging the zero-preset timeout clears the IRQ");
            Console.WriteLine("LINFlexD exact timeout wrap verified");
        }

        public static void CheckYuntuLINFlexDReceiveTimeout(this IMachine machine)
        {
            const ulong address = SoCUartAddress, clock = IPCBase + 4 * (27 + SoCUartIndex);
            const ulong preset = address + TimeoutPreset, counter = address + TimeoutCounter, status = address + Status;
            const uint timeout = 1 << 3, monitorIdle = 1u << 31, receiveOnly = BufferUart & ~(1u << 4);
            const uint fifoFrameMonitor = receiveOnly | (1u << 9) | (1u << 19) | (2u << 20) | (1u << 23) | (8u << 24);
            var bus = machine.SystemBus;
            var uart = SetUpSoCUart(machine);

            bus.WriteByte(address + LineControl, 0x81);
            bus.WriteDoubleWord(address + IntegerBaud, 7);
            bus.WriteByte(address + FractionalBaud, 8);
            bus.WriteDoubleWord(address + Control, monitorIdle | receiveOnly);
            bus.WriteDoubleWord(preset, 0xf000000c);
            Equal(12, bus.ReadDoubleWord(preset), "only the 12-bit UARTPTO field is writable");
            bus.WriteByte(address + LineControl, 0x80);
            RunFor(5_000);
            bus.WriteDoubleWord(counter, 0x55);
            Equal(4, bus.ReadDoubleWord(counter), "UARTCTO counts baud periods and is read-only");
            Equal(0, bus.ReadDoubleWord(status) & timeout, "the first timeout is pending");
            RunFor(150);
            Equal(5, bus.ReadDoubleWord(counter), "UARTCTO advances through the bus synchronizer");
            uart.WriteChar(0x41);
            RunFor(9_000);
            Equal(0, bus.ReadDoubleWord(counter), "idle monitoring pauses the counter during the frame");
            Equal(0, bus.ReadDoubleWord(status) & timeout, "a frame in progress keeps TO clear");
            RunFor(12_150);
            Equal(11, bus.ReadDoubleWord(counter), "the idle counter restarts after the stop bit");
            Equal(0, bus.ReadDoubleWord(status) & timeout, "the idle timeout is still pending");
            Equal(0x41, bus.ReadByte(address + RxData), "idle monitoring preserves the RX frame");
            RunFor(850);
            Equal(11, bus.ReadDoubleWord(counter), "the counter wrap is still synchronizing after timeout");
            Equal(timeout, bus.ReadDoubleWord(status) & timeout, "idle timeout immediately sets TO");
            CheckIrq(false, "TOIE masks the timeout IRQ");
            bus.WriteByte(address + InterruptEnable, (byte)timeout);
            CheckIrq(true, "enabling TOIE exposes the pending timeout IRQ");
            bus.WriteDoubleWord(status, 0);
            CheckIrq(true, "writing zero preserves TO and its IRQ");
            bus.WriteByte(status, (byte)timeout);
            Equal(0, bus.ReadDoubleWord(status) & timeout, "writing one clears TO");
            CheckIrq(false, "acknowledging TO clears the IRQ");

            RunFor(5_150);
            Equal(5, bus.ReadDoubleWord(counter), "the counter progresses after the wrap");
            bus.WriteDoubleWord(clock, 0);
            bus.WriteDoubleWord(ScuBase + 4, 0x10002);
            RunFor(40_000);
            Equal(5, bus.ReadDoubleWord(counter), "the IPC gate preserves the counter");
            CheckIrq(false, "the gated counter cannot reach the timeout");
            bus.WriteDoubleWord(clock, ClockEnable);
            RunFor(13_000);
            Equal(11, bus.ReadDoubleWord(counter), "remaining bits use the new clock frequency");
            CheckIrq(false, "the resumed timeout has not expired");
            RunFor(700);
            Equal(11, bus.ReadDoubleWord(counter), "the resumed wrap has not reached the synchronized register");
            CheckIrq(true, "the resumed timeout raises the IRQ");
            bus.WriteByte(status, (byte)timeout);
            bus.WriteDoubleWord(preset, 0);
            CheckIrq(true, "zero preset raises the timeout IRQ immediately");
            RunFor(300);
            Equal(0, bus.ReadDoubleWord(counter), "zero preset appears in the synchronized counter");

            bus.WriteByte(address + LineControl, 0x81);
            bus.WriteDoubleWord(ScuBase + 4, 2);
            bus.WriteDoubleWord(address + IntegerBaud, 15);
            bus.WriteDoubleWord(address + Control, fifoFrameMonitor);
            bus.WriteDoubleWord(preset, 30);
            bus.WriteByte(address + LineControl, 0x80);
            RunFor(5_000);
            Equal(4, bus.ReadDoubleWord(counter), "frame monitoring starts with the receiver enabled");
            uart.WriteChar(0x52);
            uart.WriteChar(0x53);
            RunFor(15_000);
            Equal(19, bus.ReadDoubleWord(counter), "frame monitoring keeps counting while receiving");
            CheckIrq(false, "timeout remains pending during the two frames");
            RunFor(5_000);
            Equal(24, bus.ReadDoubleWord(counter), "DTU reset is synchronizing after FIFO reception");
            Equal(2, (bus.ReadDoubleWord(address + Control) >> 10) & 7u, "both frames reached the RX FIFO");
            CheckIrq(false, "the expected frame count resets the counter before timeout");
            RunFor(150);
            Equal(0, bus.ReadDoubleWord(counter), "DTU clears the readback after the configured frame count");
            RunFor(29_000);
            Equal(29, bus.ReadDoubleWord(counter), "a fresh countdown follows DTU reset");
            CheckIrq(false, "the fresh timeout remains pending");
            RunFor(850);
            Equal(29, bus.ReadDoubleWord(counter), "the synchronized counter still precedes wrap");
            CheckIrq(true, "the FIFO timeout raises the IRQ");
            bus.WriteByte(address + LineControl, 0x81);
            bus.WriteByte(address + GlobalControl, 1);
            Equal(0, bus.ReadDoubleWord(counter), "soft reset clears elapsed receive time");
            Equal(0, bus.ReadDoubleWord(status) & timeout, "soft reset clears TO");
            Equal(30, bus.ReadDoubleWord(preset), "soft reset preserves UARTPTO");
            CheckIrq(false, "soft reset releases the timeout IRQ");

            bus.WriteByte(address + GlobalControl, 0);
            bus.WriteDoubleWord(address + IntegerBaud, 65);
            bus.WriteByte(address + FractionalBaud, 2);
            bus.WriteDoubleWord(address + Control, monitorIdle | receiveOnly);
            bus.WriteDoubleWord(preset, 0x103);
            bus.WriteByte(address + LineControl, 0x80);
            RunFor(9_000);
            Equal(1, bus.ReadDoubleWord(counter), "fractional divisor has completed one bit period");
            bus.WriteByte(preset + 1, 0);
            Equal(3, bus.ReadDoubleWord(preset), "partial preset write preserves the lower byte");
            Equal(1, bus.ReadDoubleWord(counter), "the old counter value remains while the reset synchronizes");
            RunFor(150);
            Equal(0, bus.ReadDoubleWord(counter), "partial preset write restarts the count");
            RunFor(25_850);
            Equal(2, bus.ReadDoubleWord(counter), "the counter reports two bit periods before 3,126 cycles");
            CheckIrq(false, "fractional timeout is still pending");
            RunFor(50);
            Equal(2, bus.ReadDoubleWord(counter), "fractional wrap is still synchronizing at the deadline");
            CheckIrq(true, "fractional timeout expires at 3,126 baud-clock cycles");

            bus.WriteByte(address + InterruptEnable, 0);
            CheckGuestTimeout();
            CheckGuestUartReceiveEnable(machine, bus, uart);
            CheckGuestUartInterrupt(machine, bus, uart, TimeoutFlag);
            Console.WriteLine("LINFlexD receive timeout verified");

            void CheckIrq(bool expected, string description)
                => Equal(expected ? 1u : 0u, uart.IRQ.IsSet ? 1u : 0u, description);

            void CheckGuestTimeout()
            {
                const uint vectors = 0x20000000, code = 0x20000100, results = 0x20000700;
                var cpu = (CortexM)machine["sysbus.cpu"];
                cpu.AssembleBlock(code, $@"
ldr r0, =0x{address:x}
ldr r1, =0x{results:x}
movs r2, #32
str r2, [r0, #0x{TimeoutPreset:x}]
movs r2, #{timeout}
strb r2, [r0, #0x{Status:x}]
wait_count:
ldr r2, [r0, #0x{TimeoutCounter:x}]
cmp r2, #4
blo wait_count
str r2, [r1]
wait_timeout:
ldr r2, [r0, #0x{Status:x}]
tst r2, #{timeout}
beq wait_timeout
str r2, [r1, #4]
movs r2, #{timeout}
strb r2, [r0, #0x{Status:x}]
ldr r2, [r0, #0x{Status:x}]
str r2, [r1, #8]
done:
b done
");
                bus.WriteDoubleWord(vectors, 0x20003000);
                bus.WriteDoubleWord(vectors + 4, code | 1);
                cpu.VectorTableOffset = vectors;
                cpu.IsHalted = false;
                RunFor(1_000_000);
                cpu.IsHalted = true;
                Equal(4, bus.ReadDoubleWord(results), "the guest observes UARTCTO reaching four bit periods");
                Equal(0x48, bus.ReadDoubleWord(results + 4), "the guest observes TO after polling UARTSR");
                Equal(0x40, bus.ReadDoubleWord(results + 8), "the guest acknowledges TO with a byte write");
            }
        }

        private static void CheckGuestUartReceiveEnable(IMachine machine, IBusController bus, YuntuLINFlexD uart)
        {
            const uint vectors = 0x20000000, entry = 0x20000100, stack = 0x20003000;
            const uint cpuMips = 10, instructionsBeforeWrite = 41;
            const uint receiveEnable = 1 << 5, timeout = 1 << 3;
            const ulong bitTime = 8_684;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            RunTrial(useBoundary: true);
            RunTrial(useBoundary: false);

            void RunTrial(bool useBoundary)
            {
                cpu.Reset();
                cpu.IsHalted = true;
                ConfigureFormat(bus, BufferUart & ~receiveEnable, integerBaud: 65, fractionalBaud: 2);
                bus.WriteWord(SoCUartAddress + TimeoutPreset, 1);
                bus.WriteByte(SoCUartAddress + Status, (byte)timeout);
                bus.WriteByte(SoCUartAddress + InterruptEnable, (byte)timeout);
                RunFor(bitTime);
                Equal(0, bus.ReadDoubleWord(SoCUartAddress + Status) & timeout, "UART timeout waits while RXEN is clear");

                var separator = useBoundary ? "b.n enable_rx" : "nop";
                bus.WriteDoubleWord(vectors, stack);
                bus.WriteDoubleWord(vectors + 4, entry | 1);
                cpu.VectorTableOffset = vectors;
                cpu.PerformanceInMips = cpuMips;
                cpu.AssembleBlock(entry, $@"
movw r0, #{SoCUartAddress & 0xffff}
movt r0, #{SoCUartAddress >> 16}
ldr r1, [r0, #0x{Control:x}]
orr r1, r1, #{receiveEnable}
.rept {instructionsBeforeWrite - 5}
nop
.endr
{separator}
enable_rx:
str r1, [r0, #0x{Control:x}]
wfi
b .");

                ulong? enteredAt = null, timedOutAt = null;
                void RecordEntry(ICpuSupportingGdb _, ulong __)
                {
                    cpu.SyncTime();
                    enteredAt ??= machine.ClockSource.CurrentValue.Ticks;
                }

                void RecordInterrupt(bool asserted)
                {
                    if(asserted)
                    {
                        timedOutAt ??= machine.ClockSource.CurrentValue.Ticks;
                    }
                }

                cpu.AddHook(entry, RecordEntry);
                uart.IRQ.AddStateChangedHook(RecordInterrupt);
                try
                {
                    cpu.IsHalted = false;
                    RunFor(20_000);
                }
                finally
                {
                    cpu.IsHalted = true;
                    uart.IRQ.RemoveStateChangedHook(RecordInterrupt);
                    cpu.RemoveHook(entry, RecordEntry);
                }

                const ulong expectedTimeout = 1_000 * instructionsBeforeWrite / cpuMips + bitTime;
                var timeoutDelay = timedOutAt - enteredAt;
                if(timeoutDelay != expectedTimeout)
                {
                    var layout = useBoundary ? "split block" : "same block";
                    throw new RecoverableException($"UART timeout counts from the guest RXEN store ({layout}): expected {expectedTimeout} ns after entry, got {timeoutDelay?.ToString() ?? "no timestamp"}");
                }
                Equal(BufferUart, bus.ReadDoubleWord(SoCUartAddress + Control), "the guest enables RX while preserving TXEN");
                Equal(timeout, bus.ReadDoubleWord(SoCUartAddress + Status) & timeout, "the timeout IRQ leaves TO pending");
            }
        }

        public static void CheckYuntuLINFlexDTransmitDisconnect(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const int txPin = 15;
            const ulong clock = IPCBase + 4 * (27 + SoCUartIndex), bitTime = 1_000, frameTime = 10 * bitTime;
            const uint pullUp = 3;
            var bus = machine.SystemBus;
            var uart = SetUpSoCUart(machine);
            var port = (YuntuGPIO)machine["sysbus.gpioc"];
            var route = Instances[SoCUartIndex].Routes[0];
            var sent = new List<byte>();
            bus.WriteDoubleWord(route.TxMux, route.Function | pullUp);
            ConfigureFormat(bus, BufferUart);
            Equal(Baud, uart.BaudRate, "the SoC UART runs at 1 Mbaud");
            uart.CharReceived += sent.Add;
            try
            {
                bus.WriteByte(SoCUartAddress + TxData, 0);
                RunFor(2 * bitTime);
                Equal(1, port.IsDrivingLow(txPin) ? 1u : 0u, "PC15 drives the low data bits");
                bus.WriteDoubleWord(route.TxMux, 0);
                CheckReleased("ALT0");
                RunFor(2 * bitTime);
                bus.WriteDoubleWord(route.TxMux, route.Function | pullUp);
                Equal(1, port.IsDrivingLow(txPin) ? 1u : 0u, "ALT5 restores the in-flight low level");
                RunFor(frameTime - 4 * bitTime - 1);
                Equal(0, bus.ReadDoubleWord(SoCUartAddress + Status) & TxFlag, "TX still awaits the end of the stop bit");
                RunFor(1);
                Equal(TxFlag, bus.ReadDoubleWord(SoCUartAddress + Status) & TxFlag, "the internal shifter completes on time");
                Equal(0, (uint)sent.Count, "the bridge discards the frame interrupted by the PC15 remux");

                bus.WriteDoubleWord(SoCUartAddress + Status, TxFlag);
                bus.WriteByte(SoCUartAddress + TxData, 0xa5);
                RunFor(frameTime);
                Equal(1, (uint)sent.Count, "the next complete frame reaches the bridge once");
                Equal(0xa5, sent[0], "the next frame preserves the payload");

                bus.WriteByte(SoCUartAddress + TxData, 0);
                RunFor(bitTime / 2);
                Equal(1, port.IsDrivingLow(txPin) ? 1u : 0u, "PC15 drives the start bit before reset");
                bus.WriteDoubleWord(clock, ClockEnable | SoftwareReset);
                CheckReleased("IPC31 reset");
                Equal(1u << txPin, port.ReadDoubleWord(0x10) & (1u << txPin), "the pull-up holds released PC15 high");
                bus.WriteDoubleWord(clock, ClockEnable);
                RunFor(frameTime);
                Equal(1, (uint)sent.Count, "the reset frame never reaches the bridge");
            }
            finally
            {
                uart.CharReceived -= sent.Add;
            }
            Console.WriteLine("LINFlexD PC15 disconnect and reset preserve complete bridge frames only");
            Environment.ExitCode = 0;

            void CheckReleased(string cause)
                => Equal(0, port.IsDrivingLow(txPin) || port.IsDrivingHigh(txPin) ? 1u : 0u, $"{cause} releases PC15");
        }

        public static void CheckYuntuLINFlexDAlternateRouteContinuity(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const ulong bitTime = 1_000, status = FirstInstance + Status;
            const uint completion = TxFlag | RxFlag | (1u << 9);
            var bus = machine.SystemBus;
            var uart = (YuntuLINFlexD)machine["sysbus.linFlexD0"];
            var portA = (YuntuGPIO)machine["sysbus.gpioa"];
            var portB = (YuntuGPIO)machine["sysbus.gpiob"];
            var sent = new List<byte>();
            SetFastBusClock(bus);
            bus.WriteDoubleWord(IPCBase + 4 * 27, ClockEnable);
            Select(0, true);
            Select(1, true);
            Configure(bus, FirstInstance, BufferUart);
            Equal(Baud, uart.BaudRate, "LINFlexD0 runs at 1 Mbaud");
            uart.CharReceived += sent.Add;
            try
            {
                bus.WriteByte(FirstInstance + TxData, 0xa6);
                uart.WriteChar(0x53);
                RunFor(4 * bitTime);
                Select(1, false);
                RunFor(6 * bitTime);
                Equal(completion, bus.ReadDoubleWord(status) & completion, "PA2 and PA3 carry both complete frames");
                Equal(1, (uint)sent.Count, "the second route does not duplicate or cancel the PA3 byte");
                Equal(0xa6, sent[0], "PA3 transmits the original byte");
                Equal(0x53, bus.ReadByte(FirstInstance + RxData), "PA2 receives the original byte");
                bus.WriteDoubleWord(status, completion);

                // The routes overlap for a bit, but neither carries the entire frame.
                bus.WriteByte(FirstInstance + TxData, 0);
                uart.WriteChar(0x34);
                RunFor(4 * bitTime);
                Select(1, true);
                Equal(1, portA.IsDrivingLow(3) && portB.IsDrivingLow(1) ? 1u : 0u, "both TX pads carry the same data bit");
                RunFor(bitTime);
                Select(0, false);
                Equal(1, !portA.IsDrivingLow(3) && portB.IsDrivingLow(1) ? 1u : 0u, "only PB1 still carries the TX frame");
                RunFor(5 * bitTime);
                Equal(1, (uint)sent.Count, "the bridge cannot splice PA3 and PB1 into a TX byte");
                Equal(TxFlag, bus.ReadDoubleWord(status) & completion, "TX completes internally but neither RX pad received a full byte");
                bus.WriteDoubleWord(status, completion);

                bus.WriteByte(FirstInstance + TxData, 0x5a);
                uart.WriteChar(0xc3);
                RunFrame();
                Equal(completion, bus.ReadDoubleWord(status) & completion, "PB0 and PB1 carry the next complete frames");
                Equal(2, (uint)sent.Count, "the next complete PB1 byte reaches the bridge once");
                Equal(0x5a, sent[1], "PB1 transmits the next byte");
                Equal(0xc3, bus.ReadByte(FirstInstance + RxData), "PB0 receives the next byte");
            }
            finally
            {
                uart.CharReceived -= sent.Add;
            }
            Console.WriteLine("LINFlexD0 bridges only complete frames on continuous UART routes");
            Environment.ExitCode = 0;

            void Select(int index, bool enabled)
            {
                var route = Instances[0].Routes[index];
                bus.WriteDoubleWord(route.TxMux, enabled ? route.Function : 0);
                bus.WriteDoubleWord(route.RxMux, enabled ? route.Function : 0);
            }
        }

        public static void CheckYuntuLINFlexDGlobalControl(this IMachine machine)
        {
            const ulong address = SoCUartAddress, gcr = address + GlobalControl;
            const ulong tx = address + TxData, rx = address + RxData;
            const uint softReset = 1, rxInvert = 1 << 2, txInvert = 1 << 3, rxMsbFirst = 1 << 4, txMsbFirst = 1 << 5;
            const uint reverseTxInvertRx = txMsbFirst | rxInvert, invertTxReverseRx = txInvert | rxMsbFirst;
            const uint frameInterrupts = 0x86;
            var bus = machine.SystemBus;
            var uart = SetUpSoCUart(machine);
            var sent = new List<byte>();
            uart.CharReceived += sent.Add;

            bus.WriteByte(address + LineControl, 0x81);
            bus.WriteDoubleWord(address + IntegerBaud, 65);
            bus.WriteByte(address + FractionalBaud, 2);
            bus.WriteDoubleWord(address + Control, BufferUart);
            bus.WriteDoubleWord(address + InterruptEnable, frameInterrupts);
            bus.WriteDoubleWord(gcr, reverseTxInvertRx);
            bus.WriteByte(gcr + 1, 0xff);
            Equal(reverseTxInvertRx, bus.ReadDoubleWord(gcr), "GCR masks reserved bits");
            bus.WriteByte(address + LineControl, 0x80);
            bus.WriteDoubleWord(gcr, softReset);
            Equal(reverseTxInvertRx, bus.ReadDoubleWord(gcr), "GCR is read-only outside INIT");
            bus.WriteByte(tx, 0x12);
            uart.WriteChar(0x26);
            RunFor(87_000);
            Equal(1, (uint)sent.Count, "one transformed TX byte completes");
            Equal(0x48, sent[0], "GCR reverses TX bit order");
            Equal(0xd9, bus.ReadByte(rx), "GCR inverts the RX payload");
            Equal(1, uart.IRQ.IsSet ? 1u : 0u, "GCR transformations preserve the completion IRQ");

            bus.WriteByte(address + LineControl, 0x81);
            bus.WriteDoubleWord(address + Control, FifoUart);
            bus.WriteByte(address + TxDmaEnable, 1);
            bus.WriteByte(address + RxDmaEnable, 1);
            bus.WriteDoubleWord(DmaMux, (uint)Instances[SoCUartIndex].TxRequest);
            bus.WriteByte(tx, 0xa5);
            Equal(0x2333, bus.ReadDoubleWord(address + Control), "one TX byte is staged before reset");
            bus.WriteByte(gcr, (byte)(invertTxReverseRx | softReset));
            Equal(invertTxReverseRx, bus.ReadDoubleWord(gcr), "GCR.SR reads zero while held");
            Equal(FifoUart, bus.ReadDoubleWord(address + Control), "GCR.SR empties the FIFO");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "GCR.SR clears the IRQ");

            bus.WriteByte(address + LineControl, 0x80);
            bus.WriteByte(tx, 0x7f);
            uart.WriteChar(0x7f);
            RunFor(100_000);
            Equal(1, (uint)sent.Count, "held reset keeps TX idle");
            Equal(0x44, bus.ReadDoubleWord(address + Status), "held reset keeps RX FIFO empty");
            Equal(0, bus.ReadDoubleWord(DmaRequests), "held reset suppresses DMA requests");
            Equal(FifoUart, bus.ReadDoubleWord(address + Control), "soft reset preserves UARTCR");
            Equal(frameInterrupts, bus.ReadDoubleWord(address + InterruptEnable), "soft reset preserves LINIER");
            Equal(65, bus.ReadDoubleWord(address + IntegerBaud), "soft reset preserves LINIBRR");
            Equal(1, bus.ReadDoubleWord(address + TxDmaEnable), "soft reset preserves DMATXE");
            Equal(1, bus.ReadDoubleWord(address + RxDmaEnable), "soft reset preserves DMARXE");

            ConfigureTransforms(FifoUart, invertTxReverseRx);
            Equal(1, bus.ReadDoubleWord(DmaRequests), "TX DMA request resumes after releasing reset");
            bus.WriteByte(tx, 0x26);
            uart.WriteChar(0x12);
            RunFor(87_000);
            Equal(2, (uint)sent.Count, "TX resumes after reset");
            Equal(0xd9, sent[1], "reset release restores TX inversion");
            Equal(0x48, bus.ReadByte(rx), "reset release restores RX bit order");

            ConfigureTransforms(BufferUart & ~2u, reverseTxInvertRx);
            bus.WriteByte(tx, 0x43);
            uart.WriteChar(0x12);
            RunFor(87_000);
            Equal(3, (uint)sent.Count, "seven-bit TX completes");
            Equal(0x61, sent[2], "GCR reverses only the seven TX data bits");
            Equal(0x6d, bus.ReadByte(rx), "GCR inverts only the seven RX data bits");

            ConfigureTransforms(FifoUart | 0x80, reverseTxInvertRx | invertTxReverseRx);
            bus.WriteWord(tx, 0x1234);
            uart.WriteChar(0xcd);
            uart.WriteChar(0xab);
            RunFor(157_000);
            Equal(5, (uint)sent.Count, "sixteen-bit TX emits two bytes");
            Equal(0xb7, sent[3], "GCR reverses and inverts the low TX byte of the word");
            Equal(0xd3, sent[4], "GCR reverses and inverts the high TX byte of the word");
            Equal(0x4c2a, bus.ReadWord(rx), "GCR reverses and inverts the whole RX word");

            uart.CharReceived -= sent.Add;
            CheckUartResetAtTransmitCompletion(bus, uart);
            CheckCoincidentUartTransmitControl(bus, uart);
            CheckUartResetFromTransmitPad(machine, bus, uart);
            CheckCoincidentUartReceiveGate(machine, bus, uart);
            Console.WriteLine("LINFlexD global control verified");

            void ConfigureTransforms(uint uartControl, uint globalControl)
            {
                bus.WriteByte(address + LineControl, 0x81);
                bus.WriteDoubleWord(address + Control, uartControl);
                bus.WriteDoubleWord(gcr, globalControl);
                bus.WriteByte(address + LineControl, 0x80);
            }
        }

        private static void CheckUartResetAtTransmitCompletion(IBusController bus, YuntuLINFlexD uart)
        {
            const ulong address = SoCUartAddress, clock = IPCBase + 4 * (27 + SoCUartIndex), frameTime = 86_834;
            const uint receiveReady = RxFlag | (1u << 9), completionFlags = TxFlag | receiveReady;
            var sent = new List<byte>();
            ConfigureFormat(bus, BufferUart, integerBaud: 65, fractionalBaud: 2);
            uart.CharReceived += ResetOnBridgeByte;
            try
            {
                bus.WriteByte(address + TxData, 0x6b);
                RunFor(40_000);
                uart.WriteChar(0x71);
                CheckUartLineState(bus, address, 0x8080, "RX is active before the reset at TX completion");
                RunFor(frameTime - 40_000);
            }
            finally
            {
                uart.CharReceived -= ResetOnBridgeByte;
            }
            Equal(1, (uint)sent.Count, "one fully transmitted byte reaches the bridge before reset");
            Equal(0x6b, sent[0], "the bridge receives the completed word");
            Equal(0x82, bus.ReadDoubleWord(address + LineControl), "IPC reset restores LIN Sleep");
            Equal(0, bus.ReadDoubleWord(address + Status), "the old TX completion leaves reset UARTSR clear");

            ConfigureFormat(bus, BufferUart, integerBaud: 65, fractionalBaud: 2);
            RunFor(frameTime);
            Equal(0, bus.ReadDoubleWord(address + Status) & completionFlags, "the old RX timer does not survive reconfiguration");
            bus.WriteByte(address + TxData, 0x62);
            uart.WriteChar(0x74);
            RunFor(frameTime);
            Equal(completionFlags, bus.ReadDoubleWord(address + Status) & completionFlags, "fresh RX and TX complete after reset");
            Equal(0x74, bus.ReadByte(address + RxData), "only the fresh byte reaches the receive buffer");

            void ResetOnBridgeByte(byte value)
            {
                sent.Add(value);
                bus.WriteDoubleWord(clock, ClockEnable | SoftwareReset);
                bus.WriteDoubleWord(clock, ClockEnable);
            }
        }

        private static void CheckCoincidentUartTransmitControl(IBusController bus, YuntuLINFlexD uart)
        {
            const ulong address = SoCUartAddress, clock = IPCBase + 4 * (27 + SoCUartIndex), frameTime = 10_000;
            const uint twoTransmitBytes = 1u << 13;
            var sent = new List<byte>();
            uart.CharReceived += sent.Add;
            try
            {
                RunToReceiveIRQ(BufferUart, 0x55, ResetUART);
                Equal(0, (uint)sent.Count, "reset discards the queued TX completion at the shared deadline");
                Equal(0, bus.ReadDoubleWord(address + Status), "the cancelled callback leaves the reset status clear");

                foreach(var pauseReplacement in new[] { false, true })
                {
                    RunToReceiveIRQ(BufferUart, 0x55, () =>
                    {
                        ResetUART();
                        ConfigureFormat(bus, BufferUart);
                        bus.WriteByte(address + TxData, 0);
                        if(pauseReplacement)
                        {
                            bus.WriteDoubleWord(clock, 0);
                        }
                    });
                    if(pauseReplacement)
                    {
                        RunFor(frameTime);
                        Equal(0, (uint)sent.Count, "a replacement paused at its start cannot consume the old expiry");
                        bus.WriteDoubleWord(clock, ClockEnable);
                    }
                    RunFor(frameTime - 1);
                    Equal(0, (uint)sent.Count, "the replacement retains all ten active bit periods");
                    RunFor(1);
                    Equal(1, (uint)sent.Count, "the replacement completes at its own deadline");
                    Equal(0, sent[0], "only the replacement reaches the bridge");
                    sent.Clear();
                }

                foreach(var (integer, fraction, first, second) in new (uint, uint, ulong, ulong)[]
                    { (7, 8, frameTime, frameTime), (65, 2, 86_834, 86_833) })
                {
                    RunToReceiveIRQ(BufferUart | twoTransmitBytes, 0x6200, () => bus.WriteDoubleWord(clock, 0),
                        first, integer, fraction);
                    RunFor(2 * first);
                    Equal(0, (uint)sent.Count, "neither buffered byte reaches the bridge while the gate is closed");
                    Equal(0, bus.ReadDoubleWord(address + Status) & TxFlag, "the gated transfer does not publish DTF");
                    bus.WriteDoubleWord(clock, ClockEnable);
                    Equal(1, (uint)sent.Count, "opening the gate retires the elapsed first byte");
                    Equal(0, sent[0], "the elapsed first byte precedes the queued byte");
                    RunFor(second - 1);
                    Equal(1, (uint)sent.Count, "the second byte needs a full frame after the gate opens");
                    RunFor(1);
                    Equal(2, (uint)sent.Count, $"the second byte preserves phase and completes after {second} ns");
                    Equal(0x62, sent[1], "the second buffered byte arrives unchanged");
                    Equal(TxFlag, bus.ReadDoubleWord(address + Status) & TxFlag, "the last byte publishes DTF");
                    sent.Clear();
                }
            }
            finally
            {
                uart.CharReceived -= sent.Add;
            }

            void RunToReceiveIRQ(uint format, ushort transmit, Action change, ulong deadline = frameTime,
                uint integerBaud = 7, uint fractionalBaud = 8)
            {
                ConfigureFormat(bus, format, integerBaud: integerBaud, fractionalBaud: fractionalBaud);
                bus.WriteDoubleWord(address + InterruptEnable, RxFlag);
                var received = false;
                uart.IRQ.AddStateChangedHook(OnReceive);
                try
                {
                    // RX and TX share a divisor and start at this same tick.
                    uart.WriteChar(0x71);
                    bus.WriteWord(address + TxData, transmit);
                    RunFor(deadline - 1);
                    Equal(0, received ? 1u : 0u, "the shared RX and TX deadline is still ahead");
                    Equal(0, (uint)sent.Count, "the original TX has not completed one nanosecond early");
                    RunFor(1);
                    Equal(1, received ? 1u : 0u, "the RX interrupt changes the transmitter at the shared deadline");
                }
                finally
                {
                    uart.IRQ.RemoveStateChangedHook(OnReceive);
                }

                void OnReceive(bool asserted)
                {
                    if(asserted && !received)
                    {
                        received = true;
                        change();
                    }
                }
            }

            void ResetUART()
            {
                bus.WriteDoubleWord(clock, ClockEnable | SoftwareReset);
                bus.WriteDoubleWord(clock, ClockEnable);
            }
        }

        private static void CheckCoincidentUartReceiveGate(IMachine machine, IBusController bus, YuntuLINFlexD uart)
        {
            const ulong address = SoCUartAddress, clock = IPCBase + 4 * (27 + SoCUartIndex);
            // At 120 MHz / 1042, two contiguous frames end after 173,667 ns of active clock.
            const ulong bitTime = 8_684, frameTime = 86_834, queuedFrameTime = 86_833;
            const ulong debugAddress = FirstInstance + 0x1000, debugClock = IPCBase + 4 * 28;
            const uint receiveReady = RxFlag | (1u << 9);
            var debug = (YuntuLINFlexD)machine["sysbus.debugUart"];
            var gpio = (YuntuGPIO)machine["sysbus.gpioc"];
            gpio.OnGPIO(14, true);
            var route = Instances[1].Routes[0];
            bus.WriteDoubleWord(route.RxMux, route.Function);
            bus.WriteDoubleWord(debugClock, ClockEnable);
            ConfigureFormat(bus, BufferUart, integerBaud: 65, fractionalBaud: 2, address: debugAddress);
            bus.WriteDoubleWord(debugAddress + InterruptEnable, RxFlag);

            // LINFlexD1's RX timer precedes LINFlexD4's. Both callbacks are pending when the first IRQ closes IPC31.
            debug.IRQ.AddStateChangedHook(GateReceiver);
            try
            {
                foreach(var (pin, reset) in new[] { (false, false), (false, true), (true, false), (true, true) })
                {
                    ConfigureFormat(bus, BufferUart, integerBaud: 65, fractionalBaud: 2);
                    bus.WriteDoubleWord(address + InterruptEnable, RxFlag);
                    debug.WriteChar(0x71);
                    if(pin)
                    {
                        DriveUCOMUntilLastNanosecond(gpio, 0xa5, bitTime, frameTime);
                    }
                    else
                    {
                        uart.WriteChar(0xa5);
                        uart.WriteChar(0x62);
                        RunFor(frameTime - 1);
                    }
                    CheckUartLineState(bus, address, 0x8080, "UCOM still receives the final stop bit");
                    CheckPending("the UCOM IRQ stays low one nanosecond before completion");
                    Equal(ClockEnable, bus.ReadDoubleWord(clock), "both receivers are active before the last stop bit ends");
                    RunFor(1);
                    Equal(0, bus.ReadDoubleWord(clock), "the debug RX interrupt gates the UCOM receiver at its deadline");
                    bus.WriteDoubleWord(debugAddress + Status, receiveReady);
                    RunFor(2 * frameTime);
                    CheckPending("the gated receiver holds the completed byte");
                    if(reset)
                    {
                        bus.WriteDoubleWord(clock, SoftwareReset);
                        bus.WriteDoubleWord(clock, ClockEnable);
                        CheckResetRegisters(bus, address, uart, "gated UCOM");
                        ConfigureFormat(bus, BufferUart, integerBaud: 65, fractionalBaud: 2);
                        RunFor(2 * frameTime);
                        CheckPending("SWREN cancels the completed byte and any queued data");
                        continue;
                    }

                    bus.WriteDoubleWord(clock, ClockEnable);
                    CheckReceived(0xa5, "reopening the gate retires the elapsed byte");
                    // A new falling edge starts a fresh phase. A queued bridge byte continues the old one.
                    if(pin) DriveUCOMUntilLastNanosecond(gpio, 0x62, bitTime, frameTime);
                    else RunFor(queuedFrameTime - 1);
                    CheckPending("the second byte requires a complete frame after the gate opens");
                    RunFor(1);
                    CheckReceived(0x62, pin ? "PC14 receives the next byte in 86,834 ns"
                        : "the queued byte preserves phase across the gate and completes in 86,833 ns");
                }
            }
            finally
            {
                debug.IRQ.RemoveStateChangedHook(GateReceiver);
            }

            void GateReceiver(bool asserted)
            {
                if(!asserted) return;
                CheckPending("LINFlexD1 raises its receive IRQ before LINFlexD4 at the shared deadline");
                bus.WriteDoubleWord(clock, 0);
            }

            void CheckPending(string description)
            {
                Equal(0, bus.ReadDoubleWord(address + Status) & (receiveReady | OverrunFlag), description);
                Equal(0, uart.IRQ.IsSet ? 1u : 0u, description);
            }

            void CheckReceived(byte expected, string description)
            {
                Equal(receiveReady, bus.ReadDoubleWord(address + Status) & (receiveReady | OverrunFlag), description);
                Equal(1, uart.IRQ.IsSet ? 1u : 0u, description);
                Equal(expected, bus.ReadByte(address + RxData), description);
                bus.WriteDoubleWord(address + Status, receiveReady);
            }
        }

        private static void CheckUartResetFromTransmitPad(IMachine machine, IBusController bus, YuntuLINFlexD uart)
        {
            const ulong address = SoCUartAddress, clock = IPCBase + 4 * (27 + SoCUartIndex), bitTime = 1_000;
            const uint receiveReady = RxFlag | (1u << 9);
            const int txPin = 15;
            var port = (YuntuGPIO)machine["sysbus.gpioc"];
            CheckReset(loopbackAfterReset: false);
            CheckReset(loopbackAfterReset: true);
            CheckReset(loopbackAfterReset: true, abort: true);

            void CheckReset(bool loopbackAfterReset, bool abort = false)
            {
                var sent = new List<byte>();
                var resetObserved = false;
                ConfigureFormat(bus, BufferUart);
                port.OutputsChanged += ResetOnEdge;
                uart.CharReceived += sent.Add;
                try
                {
                    if(abort)
                    {
                        // DATA0 is low, so only the abort can raise PC15 at the end of the start bit.
                        const uint abortRequest = 1u << 9;
                        bus.WriteByte(address + TxData, 0x80);
                        RunFor(bitTime / 2);
                        bus.WriteDoubleWord(address + BidirectionalControl, abortRequest);
                        RunFor(bitTime / 2 - 1);
                        Equal(0, resetObserved ? 1u : 0u, "ABRQ preserves the start bit until its boundary");
                        RunFor(1);
                    }
                    else
                    {
                        bus.WriteByte(address + TxData, 0x01);
                        if(!loopbackAfterReset) RunFor(bitTime);
                    }
                    Equal(1, resetObserved ? 1u : 0u, "the PC15 transition resets the UART while publishing the old TX");
                    Equal(0, port.IsDrivingHigh(txPin) ? 1u : 0u, "the replacement begins with PC15 low");
                    RunFor(9 * bitTime - 1);
                    Equal(0, port.IsDrivingHigh(txPin) ? 1u : 0u, "the replacement keeps its complete start and data interval");
                    Equal(0, (uint)sent.Count, "the old bit deadline cannot shorten the replacement");
                    RunFor(1);
                    Equal(1, port.IsDrivingHigh(txPin) ? 1u : 0u, "the replacement reaches its stop bit after nine periods");
                    RunFor(bitTime);
                    Equal(1, (uint)sent.Count, "one replacement byte completes at the end of its stop bit");
                    Equal(0, sent[0], "only the replacement leaves the UART");
                    if(loopbackAfterReset)
                    {
                        RunFor(10 * bitTime);
                        Equal(receiveReady, bus.ReadDoubleWord(address + Status) & (receiveReady | OverrunFlag),
                            abort ? "the old abort preserves the replacement's loopback reception"
                                : "the abandoned byte never enters the replacement's loopback");
                        Equal(0, bus.ReadByte(address + RxData), "loopback receives only the replacement byte");
                    }
                }
                finally
                {
                    port.OutputsChanged -= ResetOnEdge;
                    uart.CharReceived -= sent.Add;
                }

                void ResetOnEdge(uint outputs)
                {
                    var high = (outputs & (1u << txPin)) != 0;
                    var resetOnRising = abort || !loopbackAfterReset;
                    if(resetObserved || high != resetOnRising)
                    {
                        return;
                    }
                    resetObserved = true;
                    bus.WriteDoubleWord(clock, ClockEnable | SoftwareReset);
                    bus.WriteDoubleWord(clock, ClockEnable);
                    ConfigureFormat(bus, BufferUart, lineControl: loopbackAfterReset ? 0xa0u : 0x80u);
                    bus.WriteByte(address + TxData, 0);
                }
            }
        }

        public static void CheckYuntuLINFlexDFrameFormats(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var uart = SetUpSoCUart(machine);
            var sent = new List<byte>();
            uart.CharReceived += sent.Add;

            ConfigureFormat(bus, 0x40071);
            bus.WriteByte(SoCUartAddress + TxData, 0xff);
            uart.WriteChar(0x95);
            RunFor(9_000);
            Equal(0, (uint)sent.Count, "7-bit TX still has its mandatory parity period");
            Equal(0x40, bus.ReadDoubleWord(SoCUartAddress + Status), "status before 7-bit TX completes");
            Equal((uint)Parity.Forced0, (uint)uart.ParityBit, "7-bit TX parity");
            Equal((uint)Bits.One, (uint)uart.StopBits, "7-bit TX stops");
            RunFor(1_000);
            Equal(1, (uint)sent.Count, "7-bit TX completes after ten periods");
            Equal(0x7f, sent[0], "7-bit TX masks the top bit");
            Equal(0x42, bus.ReadDoubleWord(SoCUartAddress + Status), "7-bit TX completion status");
            RunFor(1_000);
            Equal(0x42, bus.ReadDoubleWord(SoCUartAddress + Status), "7-bit RX requires its third stop period");
            RunFor(1_000);
            Equal(0x246, bus.ReadDoubleWord(SoCUartAddress + Status), "7-bit RX completes after twelve periods");
            Equal(0x15, bus.ReadDoubleWord(SoCUartAddress + RxData), "7-bit RX masks the top bit");

            ConfigureFormat(bus, 0x203f9, globalControl: 2);
            sent.Clear();
            Equal((uint)Parity.Forced1, (uint)uart.ParityBit, "15-bit TX parity");
            Equal((uint)Bits.Two, (uint)uart.StopBits, "15-bit TX stops");
            bus.WriteWord(SoCUartAddress + TxData, 0xffcc);
            uart.WriteChar(0xee);
            uart.WriteChar(0xff);
            RunFor(18_000);
            Equal(0, (uint)sent.Count, "15-bit TX requires its second stop period");
            Equal(0x44, bus.ReadDoubleWord(SoCUartAddress + Status), "status before 15-bit RX and TX complete");
            RunFor(1_000);
            Equal(2, (uint)sent.Count, "15-bit TX completes after nineteen periods");
            Equal(0xcc, sent[0], "15-bit TX low byte");
            Equal(0x7f, sent[1], "15-bit TX high byte");
            Equal(0x7fee, bus.ReadWord(SoCUartAddress + RxData), "15-bit RX completes after nineteen periods");

            ConfigureFormat(bus, 0x103b3);
            sent.Clear();
            Equal((uint)Parity.None, (uint)uart.ParityBit, "WLS TX parity");
            bus.WriteWord(SoCUartAddress + TxData, 0xcf21);
            uart.WriteChar(0xfa);
            uart.WriteChar(0xf3);
            RunFor(14_000);
            Equal(0, (uint)sent.Count, "WLS TX at fourteen periods");
            Equal(0x44, bus.ReadDoubleWord(SoCUartAddress + Status), "WLS RX includes a parity period");
            RunFor(1_000);
            Equal(0, (uint)sent.Count, "WLS TX at fifteen periods");
            Equal(2, (bus.ReadDoubleWord(SoCUartAddress + Control) >> 10) & 7, "WLS RX FIFO byte count");
            Equal(0x03fa, bus.ReadWord(SoCUartAddress + RxData), "WLS RX delivers twelve bits as a halfword");
            RunFor(3_000);
            Equal(2, (uint)sent.Count, "WLS leaves TX at sixteen data bits");
            Equal(0x21, sent[0], "WLS TX low byte");
            Equal(0xcf, sent[1], "WLS TX high byte");

            ConfigureFormat(bus, 0x37);
            Equal((uint)Parity.Even, (uint)uart.ParityBit, "even TX parity");
            ConfigureFormat(bus, 0x3f);
            Equal((uint)Parity.Odd, (uint)uart.ParityBit, "odd TX parity");

            uart.CharReceived -= sent.Add;
            Console.WriteLine("LINFlexD frame formats verified");
        }

        public static void CheckYuntuLINFlexDReceiveErrors(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var uart = SetUpSoCUart(machine);
            var input = (IUARTWithFrameInfo)uart;

            ConfigureFormat(bus, 0x827);
            bus.WriteDoubleWord(SoCUartAddress + InterruptEnable, 0x100);
            input.WriteChar(0x11, new UARTFrame(UARTFrame.ParityBitValue.Zero, Bits.One, Baud, false));
            input.WriteChar(0x10, new UARTFrame(UARTFrame.ParityBitValue.Zero, Bits.One, Baud, false));
            input.WriteChar(0x33, new UARTFrame(UARTFrame.ParityBitValue.Zero, Bits.None, Baud, true));
            RunFor(21_000);
            Equal(0x40, bus.ReadDoubleWord(SoCUartAddress + Status), "UARTSR before erroneous frame completion");
            Equal(0, bus.ReadDoubleWord(SoCUartAddress + LinErrorStatus), "LINESR before erroneous frame completion");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "IRQ before erroneous frame completion");
            RunFor(1_000);
            Equal(0x840, bus.ReadDoubleWord(SoCUartAddress + Status), "PE1 reflects parity of the second byte");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "PE1 has no separate interrupt");
            RunFor(11_000);
            Equal(0xb45, bus.ReadDoubleWord(SoCUartAddress + Status), "framing and noise flags in UARTSR");
            Equal(0x101, bus.ReadDoubleWord(SoCUartAddress + LinErrorStatus), "framing and noise flags mirror into LINESR");
            Equal(1, uart.IRQ.IsSet ? 1u : 0u, "framing error IRQ");
            Equal(0x331011, bus.ReadDoubleWord(SoCUartAddress + RxData), "final stop error still completes buffer reception");

            bus.WriteDoubleWord(SoCUartAddress + LinErrorStatus, 0x100);
            Equal(1, bus.ReadDoubleWord(SoCUartAddress + LinErrorStatus), "clearing FEF leaves NF set");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "clearing FEF drops the IRQ");
            bus.WriteByte(SoCUartAddress + Status, 1);
            Equal(0, bus.ReadDoubleWord(SoCUartAddress + LinErrorStatus), "low UARTSR byte clears the LINESR NF alias");
            Equal(0xa44, bus.ReadDoubleWord(SoCUartAddress + Status), "low UARTSR byte clears NF only");
            bus.WriteByte(SoCUartAddress + Status + 1, 8);
            Equal(0x244, bus.ReadDoubleWord(SoCUartAddress + Status), "high UARTSR byte clears PE1 only");

            ConfigureFormat(bus, 0xca7);
            bus.WriteDoubleWord(SoCUartAddress + InterruptEnable, 4);
            input.WriteChar(1, new UARTFrame(UARTFrame.ParityBitValue.Zero, Bits.One, Baud, false));
            uart.WriteChar(0);
            input.WriteChar(0, new UARTFrame(UARTFrame.ParityBitValue.One, Bits.One, Baud, false));
            uart.WriteChar(3);
            RunFor(38_000);
            Equal(0x1644, bus.ReadDoubleWord(SoCUartAddress + Status), "halfword parity errors occupy PE0 and PE2");
            Equal(0x03000001, bus.ReadDoubleWord(SoCUartAddress + RxData), "both halfwords reach the receive buffer");
            Equal(1, uart.IRQ.IsSet ? 1u : 0u, "halfword buffer completion IRQ");

            ConfigureFormat(bus, 0x05820223, integerBaud: 24);
            bus.WriteDoubleWord(SoCUartAddress + InterruptEnable, 0x100);
            input.WriteChar(0x43, new UARTFrame(UARTFrame.ParityBitValue.None, Bits.None, Baud, true));
            RunFor(11_000);
            Equal(0x144, bus.ReadDoubleWord(SoCUartAddress + Status), "invalid early stop leaves FIFO empty");
            Equal(0x100, bus.ReadDoubleWord(SoCUartAddress + LinErrorStatus), "oversampling ratio five suppresses the noise flag");
            Equal(1, uart.IRQ.IsSet ? 1u : 0u, "invalid early stop raises the framing IRQ");
            bus.WriteDoubleWord(SoCUartAddress + Status, 0x100);
            input.WriteChar(0x44, new UARTFrame(UARTFrame.ParityBitValue.None, Bits.Two, Baud, true));
            RunFor(11_000);
            Equal(0x50, bus.ReadDoubleWord(SoCUartAddress + Status), "valid frame after framing error reaches FIFO");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "valid frame leaves framing IRQ low");
            Equal(0x44, bus.ReadByte(SoCUartAddress + RxData), "valid frame after framing error");

            CheckLockedUartReceiveBuffer(bus, uart);
            CheckUnlockedUartReceiveOverrun(bus, uart);

            const uint framingError = 1u << 8, receiveReady = 0x204;
            const ulong originalFrameTime = 86_834;
            ConfigureFormat(bus, BufferUart, integerBaud: 65, fractionalBaud: 2);
            bus.WriteDoubleWord(SoCUartAddress + InterruptEnable, framingError);
            input.WriteChar(0xa5, new UARTFrame(UARTFrame.ParityBitValue.None, Bits.One, 115_200, false));
            RunFor(originalFrameTime);
            Equal(receiveReady, bus.ReadDoubleWord(SoCUartAddress + Status) & (receiveReady | framingError),
                "115,200 baud works with the original receiver divisor");
            Equal(0xa5, bus.ReadByte(SoCUartAddress + RxData), "the matched-rate frame preserves the byte");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "the matched-rate frame leaves the framing IRQ low");
            bus.WriteDoubleWord(SoCUartAddress + Status, receiveReady);

            input.WriteChar(0, new UARTFrame(UARTFrame.ParityBitValue.None, Bits.One, 57_600, false));
            RunFor(originalFrameTime);
            Equal(framingError, bus.ReadDoubleWord(SoCUartAddress + LinErrorStatus) & framingError,
                "the half-rate zero is still dominant at the receiver's stop sample");
            Equal(1, uart.IRQ.IsSet ? 1u : 0u, "the half-rate frame raises the framing IRQ");

            const ulong senderStart = 4_341, lastStartSample = 4_884;
            var gpio = (YuntuGPIO)machine["sysbus.gpioc"];
            ConfigureFormat(bus, BufferUart, integerBaud: 65, fractionalBaud: 2);
            bus.WriteDoubleWord(SoCUartAddress + InterruptEnable, (1u << 2) | framingError);
            gpio.OnGPIO(14, true);
            gpio.OnGPIO(14, false);
            RunFor(senderStart);
            gpio.OnGPIO(14, true);
            CheckRejectedStart("pin RX");

            input.WriteChar(0xff, new UARTFrame(UARTFrame.ParityBitValue.None, Bits.One, 230_400, false));
            RunFor(senderStart);
            CheckRejectedStart("framed RX");

            const uint receiveInversion = 1u << 2, parityError = 1u << 10;
            const uint sevenBitEvenParity = (BufferUart & ~2u) | 4u;
            ConfigureFormat(bus, sevenBitEvenParity, globalControl: receiveInversion, integerBaud: 65, fractionalBaud: 2);
            foreach(var senderBaud in new[] { 115_200u, uart.BaudRate })
            {
                input.WriteChar(0, new UARTFrame(UARTFrame.ParityBitValue.Zero, Bits.One, senderBaud, false));
                RunFor(originalFrameTime);
                Equal(receiveReady, bus.ReadDoubleWord(SoCUartAddress + Status) & (receiveReady | parityError | framingError),
                    $"the wire parity remains valid with receive inversion at {senderBaud} baud");
                Equal(0x7f, bus.ReadByte(SoCUartAddress + RxData), "receive inversion applies to the seven payload bits");
                bus.WriteDoubleWord(SoCUartAddress + Status, receiveReady);
            }
            CheckGuestUartInterrupt(machine, bus, uart, RxFlag);
            CheckGuestUartInterrupt(machine, bus, uart, FrameErrorFlag);
            CheckGuestUartInterrupt(machine, bus, uart, FrameErrorFlag, acknowledgeRegister: LinErrorStatus);
            CheckGuestUartInterrupt(machine, bus, uart, OverrunFlag);
            Console.WriteLine("LINFlexD receive errors verified");

            void CheckRejectedStart(string inputName)
            {
                RunFor(lastStartSample - senderStart - 1);
                CheckUartLineState(bus, SoCUartAddress, 0x8080, $"{inputName} stays busy before the last start sample");
                RunFor(1);
                CheckUartLineState(bus, SoCUartAddress, 0x2000, $"{inputName} rejects the false start at the last sample");
                Equal(0, bus.ReadDoubleWord(SoCUartAddress + Status) & (receiveReady | framingError),
                    $"{inputName} rejects the false start without publishing a character or framing error");
                Equal(0, uart.IRQ.IsSet ? 1u : 0u, $"{inputName} rejects the false start without an IRQ");
            }
        }

        private static void CheckGuestUartInterrupt(
            IMachine machine, IBusController bus, YuntuLINFlexD uart, uint interruptFlag, ulong acknowledgeRegister = Status)
        {
            const ulong bitTime = 8_684;
            const byte ucomDelimiter = 0x9f;
            const uint bufferFull = 1u << 9, receiveEnable = 1u << 5;
            const uint vectors = 0x20000000, entry = 0x20000100, stack = 0x20003000, result = 0x20000700;
            const uint cpuMips = 10, instructionsBeforeWrite = 41;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            var gpio = (YuntuGPIO)machine["sysbus.gpioc"];
            var transmit = interruptFlag == TxFlag;
            var timeout = interruptFlag == TimeoutFlag;
            var receiveFlags = transmit || timeout ? 0u : RxFlag | bufferFull;
            var pendingFlags = interruptFlag | receiveFlags;
            var acknowledgeRegisterName = acknowledgeRegister == LinErrorStatus ? "LINESR" : "UARTSR";
            var (enableName, flagName) = interruptFlag switch
            {
                TxFlag => ("DTIE", "DTF"),
                RxFlag => ("DRIE", "DRF"),
                TimeoutFlag => ("TOIE", "TO"),
                FrameErrorFlag => ("FEIE", "FEF"),
                OverrunFlag => ("BOIE", "BOF"),
                _ => throw new ArgumentOutOfRangeException(nameof(interruptFlag))
            };
            RunTrial(useBoundary: true);
            RunTrial(useBoundary: false);

            void RunTrial(bool useBoundary)
            {
                cpu.Reset();
                cpu.IsHalted = true;
                ConfigureFormat(bus, timeout ? BufferUart & ~receiveEnable : BufferUart,
                    integerBaud: 65, fractionalBaud: 2);
                bus.WriteDoubleWord(SoCUartAddress + InterruptEnable, interruptFlag);
                if(timeout)
                {
                    // A zero preset latches TO without starting a periodic timeout while RXEN is clear.
                    bus.WriteWord(SoCUartAddress + TimeoutPreset, 0);
                }
                else if(transmit)
                {
                    bus.WriteByte(SoCUartAddress + TxData, 0x7d);
                    RunFor(86_834);
                }
                else
                {
                    gpio.OnGPIO(14, true);
                    if(interruptFlag == OverrunFlag)
                    {
                        SendPinFrame(0x7d, validStop: true);
                    }
                    SendPinFrame(ucomDelimiter, validStop: interruptFlag != FrameErrorFlag);
                    gpio.OnGPIO(14, true);
                }
                Equal(pendingFlags, bus.ReadDoubleWord(SoCUartAddress + Status) & pendingFlags,
                    $"the UART sets {flagName} before the guest runs");
                Equal(1, uart.IRQ.IsSet ? 1u : 0u, $"{flagName} asserts the IRQ with {enableName} enabled");

                bus.WriteDoubleWord(vectors, stack);
                bus.WriteDoubleWord(vectors + 4, entry | 1);
                bus.WriteDoubleWord(result, 0);
                bus.WriteDoubleWord(result + 4, 0);
                cpu.VectorTableOffset = vectors;
                cpu.PerformanceInMips = cpuMips;
                var readReceiveData = receiveFlags == 0 ? "nop" : $"ldrb r2, [r0, #0x{RxData:x}]";
                var acknowledgeStatus = interruptFlag is FrameErrorFlag or OverrunFlag ? "str" : "strb";
                cpu.AssembleBlock(entry, $@"
movw r0, #{SoCUartAddress & 0xffff}
movt r0, #{SoCUartAddress >> 16}
{readReceiveData}
movs r1, #0
.rept {instructionsBeforeWrite - 5}
nop
.endr
{Boundary("mask_interrupt")}
mask_interrupt:
str r1, [r0, #0x{InterruptEnable:x}]
ldr r4, [r0, #0x{Status:x}]
movs r1, #{interruptFlag}
.rept {instructionsBeforeWrite - 4}
nop
.endr
{Boundary("restore_interrupt")}
restore_interrupt:
str r1, [r0, #0x{InterruptEnable:x}]
.rept {instructionsBeforeWrite - 2}
nop
.endr
{Boundary("clear_flag")}
clear_flag:
{acknowledgeStatus} r1, [r0, #0x{acknowledgeRegister:x}]
movw r3, #{result & 0xffff}
movt r3, #{result >> 16}
strb r2, [r3]
str r4, [r3, #4]
wfi
b .");

                ulong? enteredAt = null;
                var irqEdges = new List<(ulong Time, bool Asserted)>();
                void RecordEntry(ICpuSupportingGdb _, ulong __)
                {
                    cpu.SyncTime();
                    enteredAt ??= machine.ClockSource.CurrentValue.Ticks;
                }

                void RecordInterrupt(bool asserted) => irqEdges.Add((machine.ClockSource.CurrentValue.Ticks, asserted));

                cpu.AddHook(entry, RecordEntry);
                uart.IRQ.AddStateChangedHook(RecordInterrupt);
                try
                {
                    cpu.IsHalted = false;
                    RunFor(16_000);
                }
                finally
                {
                    cpu.IsHalted = true;
                    uart.IRQ.RemoveStateChangedHook(RecordInterrupt);
                    cpu.RemoveHook(entry, RecordEntry);
                }

                if(receiveFlags != 0)
                {
                    Equal(ucomDelimiter, bus.ReadByte(result), "the guest reads the pin byte from DATA4");
                }
                Equal(pendingFlags, bus.ReadDoubleWord(result + 4) & pendingFlags,
                    $"masking {enableName} preserves pending buffer status");
                Equal(receiveFlags & ~interruptFlag, bus.ReadDoubleWord(SoCUartAddress + Status) & pendingFlags,
                    $"W1C clears {flagName} without modifying other buffer status");
                Equal(3, (uint)irqEdges.Count, $"masking {enableName}, restoring it and acknowledging {flagName} each change the IRQ");
                CheckInterruptEdge(0, false, $"masking LINIER.{enableName}");
                CheckInterruptEdge(1, true, $"restoring LINIER.{enableName} with {flagName} pending");
                CheckInterruptEdge(2, false, $"{acknowledgeRegisterName}.{flagName} W1C");

                string Boundary(string addressLabel) => useBoundary ? $"b.n {addressLabel}" : "nop";

                void CheckInterruptEdge(int index, bool asserted, string write)
                {
                    Equal(asserted ? 1u : 0u, irqEdges[index].Asserted ? 1u : 0u, $"{write} changes the IRQ level");
                    const ulong storeInterval = 1_000 * instructionsBeforeWrite / cpuMips;
                    var expectedDelay = storeInterval * (uint)(index + 1);
                    var delay = irqEdges[index].Time - enteredAt;
                    if(delay != expectedDelay)
                    {
                        var layout = useBoundary ? "split block" : "same block";
                        throw new RecoverableException($"{write} uses the guest store time ({layout}): expected {expectedDelay} ns after entry, got {delay?.ToString() ?? "no entry timestamp"}");
                    }
                }
            }

            void SendPinFrame(byte value, bool validStop)
            {
                Drive(false);
                for(var bit = 0; bit < 8; bit++)
                {
                    Drive((value & (1 << bit)) != 0);
                }
                Drive(validStop);
            }

            void Drive(bool high)
            {
                gpio.OnGPIO(14, high);
                RunFor(bitTime);
            }
        }

        private static void CheckLockedUartReceiveBuffer(IBusController bus, YuntuLINFlexD uart)
        {
            const ulong address = SoCUartAddress;
            const uint receiveComplete = 1 << 2, overrun = 1 << 7, bufferFull = 1 << 9;
            const uint receiveFlags = receiveComplete | overrun | bufferFull, lockBuffer = 1 << 2;
            foreach(var length in new[] { 1, 2 })
            {
                ConfigureFormat(bus, BufferUart | ((uint)(length - 1) << 10), lineControl: 0x80 | lockBuffer);
                bus.WriteDoubleWord(address + InterruptEnable, receiveComplete);
                uart.WriteChar(0xa5);
                if(length == 2)
                {
                    uart.WriteChar(0x5a);
                }
                RunFor((ulong)length * 10_000);
                Equal(receiveComplete | bufferFull, bus.ReadDoubleWord(address + Status) & receiveFlags, "received data fills the locked UART buffer");
                Equal(1, uart.IRQ.IsSet ? 1u : 0u, "DRIE signals initial reception");

                bus.WriteByte(address + Status, (byte)receiveComplete);
                Equal(bufferFull, bus.ReadDoubleWord(address + Status) & receiveFlags, "W1C of DRF retains the locked buffer");
                Equal(0, uart.IRQ.IsSet ? 1u : 0u, "DRF acknowledgment lowers the receive IRQ");

                uart.WriteChar(0x23);
                if(length == 2)
                {
                    RunFrame();
                    Equal(0, bus.ReadDoubleWord(address + Status) & receiveComplete, "an incomplete overrun group does not relatch DRF");
                    Equal(0, uart.IRQ.IsSet ? 1u : 0u, "DRIE still waits for the configured receive length");
                    bus.WriteByte(address + Status, (byte)overrun);
                    Equal(0, bus.ReadDoubleWord(address + Status) & overrun, "W1C clears BOF during a locked overrun group");
                    uart.WriteChar(0x24);
                }
                RunFrame();
                Equal(receiveFlags, bus.ReadDoubleWord(address + Status) & receiveFlags, "overrun completing the configured receive length relatches DRF");
                Equal(1, uart.IRQ.IsSet ? 1u : 0u, "DRIE signals completed reception with BOIE disabled");
                Equal(length == 1 ? 0xa5u : 0x5aa5u, bus.ReadDoubleWord(address + RxData), "RBLM preserves previously received data during overrun");
            }
        }

        private static void CheckUnlockedUartReceiveOverrun(IBusController bus, YuntuLINFlexD uart)
        {
            const ulong address = SoCUartAddress;
            const uint receiveComplete = 1 << 2, overrun = 1 << 7, bufferFull = 1 << 9;
            const uint receiveFlags = receiveComplete | overrun | bufferFull, twoByteBuffer = BufferUart | 1u << 10;
            ConfigureFormat(bus, twoByteBuffer);
            bus.WriteByte(address + InterruptEnable, (byte)overrun);
            uart.WriteChar(0xa5);
            uart.WriteChar(0x5a);
            RunFor(20_000);
            Equal(receiveComplete | bufferFull, bus.ReadDoubleWord(address + Status) & receiveFlags, "initial receive fills the unlocked buffer");
            bus.WriteByte(address + Status, (byte)receiveComplete);

            uart.WriteChar(0x23);
            RunFrame();
            Equal(bufferFull | overrun, bus.ReadDoubleWord(address + Status) & receiveFlags, "the first overwrite latches BOF while DRF awaits both bytes");
            Equal(1, uart.IRQ.IsSet ? 1u : 0u, "BOIE signals the first overwrite");
            bus.WriteByte(address + Status, (byte)overrun);
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "acknowledging BOF releases the IRQ between overwrite bytes");

            uart.WriteChar(0x24);
            RunFrame();
            Equal(receiveFlags, bus.ReadDoubleWord(address + Status) & receiveFlags, "the second overwrite relatches BOF while RMB stays set");
            Equal(1, uart.IRQ.IsSet ? 1u : 0u, "BOIE signals the second overwrite with DRIE masked");
            Equal(0x2423, bus.ReadWord(address + RxData), "RBLM clear leaves the new message in the buffer");
        }

        internal static YuntuLINFlexD SetUpSoCUart(IMachine machine)
        {
            var bus = machine.SystemBus;
            SetFastBusClock(bus);
            var route = Instances[SoCUartIndex].Routes[0];
            bus.WriteDoubleWord(route.RxMux, route.Function);
            bus.WriteDoubleWord(route.TxMux, route.Function);
            bus.WriteDoubleWord(IPCBase + 4 * (27 + SoCUartIndex), ClockEnable);
            return (YuntuLINFlexD)machine[$"sysbus.{Instances[SoCUartIndex].Name}"];
        }

        internal static void ConfigureFormat(IBusController bus, uint uartControl, uint globalControl = 0,
            uint integerBaud = 7, uint lineControl = 0x80, uint fractionalBaud = 8, ulong address = SoCUartAddress)
        {
            bus.WriteDoubleWord(address + LineControl, lineControl | 1);
            bus.WriteDoubleWord(address + IntegerBaud, integerBaud);
            bus.WriteDoubleWord(address + FractionalBaud, fractionalBaud);
            bus.WriteDoubleWord(address + Control, uartControl);
            bus.WriteDoubleWord(address + GlobalControl, globalControl);
            bus.WriteDoubleWord(address + LineControl, lineControl);
        }

        private static void SetFastBusClock(IBusController bus)
        {
            bus.WriteDoubleWord(ScuBase + 0x20, 0xe0001);
            bus.WriteDoubleWord(ScuBase, 1);
            bus.WriteDoubleWord(ScuBase + 4, 2);
            RunFor(820_000);
        }

        private static void CheckUartWakeup(IMachine machine, IBusController bus)
        {
            const ulong address = SoCUartAddress, lineStatus = 8;
            const ulong clock = IPCBase + 4 * (27 + SoCUartIndex);
            const uint wakeup = 1 << 5, rxHigh = 1 << 6, wakeupRequest = 1 << 12;
            var uart = (YuntuLINFlexD)machine["sysbus.socUart"];
            var gpio = (YuntuGPIO)machine["sysbus.gpioc"];
            var route = Instances[SoCUartIndex].Routes[0];
            bus.WriteDoubleWord(clock, ClockEnable);
            bus.WriteDoubleWord(route.RxMux, route.Function);
            ConfigureFormat(bus, BufferUart);
            CheckReadback(rxHigh, "undriven UART RX line stays recessive");
            bus.WriteByte(address + LineControl, 0x82);
            CheckUartLineState(bus, address, 0, "sleep reports the UART sleep state");
            bus.WriteByte(address + BidirectionalControl + 1, 0x70);
            Equal(0, bus.ReadDoubleWord(address + BidirectionalControl) & wakeupRequest, "UART Sleep rejects WURQ");
            gpio.OnGPIO(14, false);
            CheckReadback(0, "the first driven RX level updates RDI without creating a falling edge");
            gpio.OnGPIO(14, true);
            CheckReadback(rxHigh, "rising RX edge in Sleep does not latch WUF");
            gpio.OnGPIO(14, false);
            CheckReadback(wakeup, "falling RX edge in UART Sleep latches WUF");
            Equal(0x82, bus.ReadDoubleWord(address + LineControl), "manual UART wake leaves SLEEP set");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "wake interrupt remains masked");
            bus.WriteByte(address + InterruptEnable, (byte)wakeup);
            Equal(1, uart.IRQ.IsSet ? 1u : 0u, "unmasking WUF asserts the IRQ while asleep");
            bus.WriteByte(address + Status, (byte)rxHigh);
            CheckReadback(wakeup, "writing RDI preserves WUF");
            bus.WriteByte(address + Status, (byte)wakeup);
            CheckReadback(0, "UARTSR W1C clears the shared WUF flag");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "clearing WUF releases the IRQ");

            bus.WriteWord(address + LineControl, 0x1082);
            bus.WriteDoubleWord(clock, 0);
            gpio.OnGPIO(14, true);
            gpio.OnGPIO(14, false);
            bus.WriteDoubleWord(clock, ClockEnable);
            CheckReadback(0, "a falling edge while the IPC gate is closed leaves WUF clear");
            Equal(0x1082, bus.ReadDoubleWord(address + LineControl), "reopening the gate with RX low leaves SLEEP set");
            gpio.OnGPIO(14, true);
            gpio.OnGPIO(14, false);
            CheckReadback(wakeup, "wakeup flag is shared after automatic wake");
            Equal(0x1080, bus.ReadDoubleWord(address + LineControl), "UART AUTOWU clears SLEEP on the falling edge");
            CheckUartLineState(bus, address, 0x2000, "automatic wake returns the UART to idle");
            Equal(1, uart.IRQ.IsSet ? 1u : 0u, "automatic wakeup asserts the IRQ");
            bus.WriteByte(address + lineStatus, (byte)wakeup);
            CheckReadback(0, "LINSR W1C clears UART WUF");
            gpio.OnGPIO(14, true);
            gpio.OnGPIO(14, false);
            CheckReadback(0, "a falling edge in normal UART mode does not latch WUF");
            gpio.OnGPIO(14, true);
            RunFrame(); // The receiver rejects the zero-width start before the next frame.
            uart.WriteChar(0x53);
            CheckUartLineState(bus, address, 0x8080, "UART bridge reception reports data state and RXBUSY");
            RunFrame();
            CheckUartLineState(bus, address, 0x2000, "UART bridge completion returns to idle");
            Equal(0x53, bus.ReadByte(address + RxData), "UART receives a frame after automatic wakeup");

            const ushort receiveReady = 0x204;
            bus.WriteWord(address + Status, receiveReady);
            bus.WriteWord(address + LineControl, 0x1082);
            bus.WriteDoubleWord(clock, 0);
            uart.WriteChar(0x55);
            CheckReadback(rxHigh, "the gated UART does not wake from a bridge byte");
            bus.WriteDoubleWord(clock, ClockEnable);
            uart.WriteChar(0x55);
            CheckReadback(rxHigh | wakeup, "the UART bridge start bit latches WUF in Sleep");
            Equal(0x1080, bus.ReadDoubleWord(address + LineControl), "UART AUTOWU clears SLEEP on a bridge start bit");
            Equal(1, uart.IRQ.IsSet ? 1u : 0u, "bridge wakeup asserts the IRQ");
            bus.WriteByte(address + Status, (byte)wakeup);
            RunFrame();
            Equal(0, bus.ReadDoubleWord(address + Status) & receiveReady, "the bridge wake byte is not queued for reception");
            uart.WriteChar(0x6d);
            RunFrame();
            Equal(0x6d, bus.ReadByte(address + RxData), "the next bridge byte reaches RX after wakeup");

            bus.WriteWord(address + Status, receiveReady);
            bus.WriteByte(address + InterruptEnable, 1 << 2);
            uart.WriteChar(0x13);
            uart.WriteChar(0x24);
            RunFor(4_000);
            CheckUartLineState(bus, address, 0x8080, "bridge reception is active when firmware requests Sleep");
            bus.WriteWord(address + LineControl, 0x1082);
            CheckUartLineState(bus, address, 0, "the UART enters Sleep during bridge reception");
            RunFor(1_000);
            bus.WriteWord(address + LineControl, 0x1080);
            CheckUartLineState(bus, address, 0x2000, "leaving Sleep does not resume the interrupted reception");
            RunFrame();
            RunFrame();
            Equal(0, bus.ReadDoubleWord(address + Status) & receiveReady, "the interrupted and queued bridge bytes do not complete reception");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "the discarded bridge bytes leave the receive IRQ clear");
            Equal(0x6d, bus.ReadByte(address + RxData), "Sleep preserves the previous completed receive data");
            uart.WriteChar(0x4e);
            RunFrame();
            Equal(receiveReady, bus.ReadDoubleWord(address + Status) & receiveReady, "a fresh bridge byte completes reception after Sleep");
            Equal(1, uart.IRQ.IsSet ? 1u : 0u, "the fresh bridge byte asserts the receive IRQ");
            Equal(0x4e, bus.ReadByte(address + RxData), "the first byte submitted after leaving Sleep reaches RX");

            var irq = Instances[SoCUartIndex].IRQ;
            bus.WriteDoubleWord(NvicClearPending + (ulong)(4 * (irq / 32)), 1u << (irq % 32));
            bus.WriteDoubleWord(clock, ClockEnable | SoftwareReset);
            bus.WriteDoubleWord(clock, ClockEnable);
            Equal(rxHigh, bus.ReadDoubleWord(address + lineStatus) & rxHigh, "LINSR.RDI reflects a recessive pad after IPC reset");
            Equal(0, bus.ReadDoubleWord(address + Status), "UARTSR resets to zero with a recessive pad");
            gpio.OnGPIO(14, false);
            Equal(0, bus.ReadDoubleWord(address + lineStatus) & rxHigh, "LINSR.RDI tracks a dominant pad in LIN mode");
            Equal(0, bus.ReadDoubleWord(address + Status) & rxHigh, "UARTSR.RDI remains clear in LIN mode");
            gpio.OnGPIO(14, true);
            bus.WriteDoubleWord(route.RxMux, 0);
            bus.WriteDoubleWord(clock, ClockEnable | SoftwareReset);
            bus.WriteDoubleWord(clock, 0);

            void CheckReadback(uint expected, string checkpoint)
            {
                Equal(expected, bus.ReadDoubleWord(address + Status) & (rxHigh | wakeup), $"{checkpoint} in UARTSR");
                Equal(expected, bus.ReadDoubleWord(address + lineStatus) & (rxHigh | wakeup), $"{checkpoint} in LINSR");
            }
        }

        private static void CheckLinWakeup(IMachine machine, IBusController bus)
        {
            const ulong address = FirstInstance;
            const ulong clock = IPCBase + 4 * 27;
            const ulong lineStatus = 8;
            const uint wakeup = 1 << 5;
            const uint rxHigh = 1 << 6;
            const uint irqMask = 1u << 31;
            var uart = (YuntuLINFlexD)machine["sysbus.linFlexD0"];
            var gpioA = (YuntuGPIO)machine["sysbus.gpioa"];
            var gpioB = (YuntuGPIO)machine["sysbus.gpiob"];
            var routeA = Instances[0].Routes[0];
            var routeB = Instances[0].Routes[1];
            bus.WriteDoubleWord(clock, ClockEnable);
            Equal(0x82, bus.ReadDoubleWord(address + LineControl), "LINFlexD resets into LIN sleep");
            gpioA.OnGPIO(2, true);
            gpioA.OnGPIO(2, false);
            Equal(rxHigh, bus.ReadDoubleWord(address + lineStatus), "unmapped RX pad does not signal wakeup");
            bus.WriteDoubleWord(routeA.RxMux, routeA.Function);
            Equal(0, bus.ReadDoubleWord(address + lineStatus), "LINSR reflects the selected low RX pad");
            gpioA.OnGPIO(2, true);
            Equal(rxHigh, bus.ReadDoubleWord(address + lineStatus), "rising edge does not signal wakeup");
            gpioA.OnGPIO(2, false);
            Equal(wakeup, bus.ReadDoubleWord(address + lineStatus), "falling edge latches WUF while asleep");
            Equal(0x82, bus.ReadDoubleWord(address + LineControl), "manual wakeup leaves SLEEP set");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "WUF latches while its interrupt is masked");
            bus.WriteByte(address + InterruptEnable, (byte)wakeup);
            Equal(1, uart.IRQ.IsSet ? 1u : 0u, "unmasking latched WUF asserts IRQ");
            Equal(irqMask, bus.ReadDoubleWord(NvicSetPending) & irqMask, "wakeup reaches LINFlexD0 NVIC line");
            bus.WriteByte(address + lineStatus, (byte)rxHigh);
            Equal(wakeup, bus.ReadDoubleWord(address + lineStatus), "only writing WUF clears the flag");
            bus.WriteByte(address + lineStatus, (byte)wakeup);
            gpioA.OnGPIO(2, false);
            Equal(0, bus.ReadDoubleWord(address + lineStatus), "holding RX low does not regenerate WUF");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "clearing WUF deasserts IRQ");
            bus.WriteDoubleWord(NvicClearPending, irqMask);

            bus.WriteWord(address + LineControl, 0x1081);
            gpioA.OnGPIO(2, true);
            gpioA.OnGPIO(2, false);
            Equal(0x1000, bus.ReadDoubleWord(address + lineStatus), "initialization state ignores falling edges");
            bus.WriteWord(address + LineControl, 0x1082);
            gpioA.OnGPIO(2, true);
            gpioA.OnGPIO(2, false);
            Equal(0x1080, bus.ReadDoubleWord(address + LineControl), "AUTOWU clears SLEEP");
            Equal(0x2020, bus.ReadDoubleWord(address + lineStatus), "automatic wakeup enters LIN idle with WUF set");
            gpioA.OnGPIO(2, true);
            bus.WriteWord(address + LineControl, 0x1082);
            Equal(0x1080, bus.ReadDoubleWord(address + LineControl), "latched WUF clears a new Sleep request even with RX recessive");
            Equal(0x2060, bus.ReadDoubleWord(address + lineStatus), "automatic wakeup preserves WUF until software acknowledges it");
            bus.WriteDoubleWord(clock, 0);
            bus.WriteWord(address + LineControl, 0x1082);
            Equal(0x1082, bus.ReadDoubleWord(address + LineControl), "gating stops the automatic wakeup state transition");
            bus.WriteDoubleWord(clock, ClockEnable);
            Equal(0x1080, bus.ReadDoubleWord(address + LineControl), "restoring the gate lets retained WUF clear Sleep");
            bus.WriteByte(address + lineStatus, (byte)wakeup);
            bus.WriteWord(address + LineControl, 0x1082);
            Equal(0x1082, bus.ReadDoubleWord(address + LineControl), "clearing WUF allows the next Sleep request");
            bus.WriteWord(address + LineControl, 0x1080);
            gpioA.OnGPIO(2, false);
            Equal(0x2000, bus.ReadDoubleWord(address + lineStatus), "LIN slave idle does not latch WUF");

            bus.WriteWord(address + LineControl, 0x1091);
            bus.WriteWord(address + LineControl, 0x1090);
            bus.WriteDoubleWord(routeA.RxMux, 0);
            gpioB.OnGPIO(0, true);
            bus.WriteDoubleWord(routeB.RxMux, routeB.Function);
            gpioB.OnGPIO(0, false);
            Equal(0x2020, bus.ReadDoubleWord(address + lineStatus), "LIN master idle latches WUF on an alternate RX pad");
            bus.WriteWord(address + LineControl, 0x1091);
            Equal(0x1000, bus.ReadDoubleWord(address + lineStatus), "entering initialization clears WUF");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "entering initialization drops the wakeup IRQ");

            bus.WriteDoubleWord(routeB.RxMux, 0);
            bus.WriteDoubleWord(clock, ClockEnable | SoftwareReset);
            bus.WriteDoubleWord(clock, 0);
            bus.WriteDoubleWord(NvicClearPending, irqMask);
        }

        private static void CheckLinSoftwareReset(IMachine machine, IBusController bus)
        {
            const ulong address = FirstInstance, clock = IPCBase + 4 * 27, bitTime = 50_000;
            const ulong lineStatus = address + 8, requests = address + BidirectionalControl;
            const uint header = 1u << 8, wakeup = 1u << 12;
            const uint headerReceived = 1, wakeupFlag = 1u << 5, stateMask = 0xf000, txDma = 2;
            const uint idle = 2u << 12, breakField = 3u << 12, headerComplete = 7u << 12;
            const uint master = 0x390, slave = 0x80, init = 1, sleep = 2, autoWake = 1u << 12;
            var uart = (YuntuLINFlexD)machine["sysbus.linFlexD0"];
            var gpio = (YuntuGPIO)machine["sysbus.gpioa"];
            var route = Instances[0].Routes[0];
            gpio.OnGPIO(2, true);
            bus.WriteDoubleWord(route.RxMux, route.Function);
            bus.WriteDoubleWord(route.TxMux, route.Function);
            bus.WriteDoubleWord(clock, ClockEnable);

            bus.WriteDoubleWord(address + InterruptEnable, headerReceived | wakeupFlag);
            bus.WriteDoubleWord(address + LineControl, master | init);
            bus.WriteDoubleWord(address + IntegerBaud, 375);
            bus.WriteByte(address + GlobalControl, 1);
            bus.WriteDoubleWord(address + TxDmaEnable, 1);
            bus.WriteDoubleWord(address + RxDmaEnable, 1);
            bus.WriteDoubleWord(address + LineControl, master);
            Equal(0, bus.ReadDoubleWord(DmaRequests) & txDma, "LIN master DMA stays deasserted during GCR.SR");
            bus.WriteWord(requests, (ushort)(0x6000 | header));
            bus.WriteWord(requests, (ushort)(0x6000 | wakeup));
            Equal(0, bus.ReadDoubleWord(requests) & (header | wakeup), "held reset rejects header and wakeup transmit requests");
            Equal(idle, bus.ReadDoubleWord(lineStatus) & stateMask, "LIN master remains idle during held reset");

            bus.WriteDoubleWord(address + LineControl, slave | sleep | autoWake);
            gpio.OnGPIO(2, false);
            Equal(sleep, bus.ReadDoubleWord(address + LineControl) & sleep, "held reset suppresses automatic wakeup");
            Equal(0, bus.ReadDoubleWord(lineStatus) & wakeupFlag, "held reset ignores a falling RX edge in Sleep");
            gpio.OnGPIO(2, true);
            bus.WriteDoubleWord(address + LineControl, slave);
            SendHeader();
            Equal(idle, bus.ReadDoubleWord(lineStatus) & (stateMask | headerReceived), "held reset ignores a complete LIN header");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "held reset stops RX and wakeup interrupts");

            bus.WriteDoubleWord(address + LineControl, slave | init);
            bus.WriteByte(address + GlobalControl, 0);
            bus.WriteDoubleWord(address + LineControl, slave);
            SendHeader();
            Equal(headerComplete | headerReceived, bus.ReadDoubleWord(lineStatus) & (stateMask | headerReceived),
                "clearing GCR.SR resumes slave header reception with the retained divisor");
            Equal(1, uart.IRQ.IsSet ? 1u : 0u, "the first header after release raises the IRQ");

            bus.WriteDoubleWord(address + LineControl, master | init);
            bus.WriteDoubleWord(address + LineControl, master);
            Equal(txDma, bus.ReadDoubleWord(DmaRequests) & txDma, "LIN master DMA returns after clearing GCR.SR");
            bus.WriteWord(requests, (ushort)(0x6000 | header));
            Equal(breakField, bus.ReadDoubleWord(lineStatus) & stateMask, "a fresh header request starts LIN master transmission");

            bus.WriteDoubleWord(route.RxMux, 0);
            bus.WriteDoubleWord(route.TxMux, 0);
            bus.WriteDoubleWord(clock, ClockEnable | SoftwareReset);
            bus.WriteDoubleWord(clock, 0);
            bus.WriteDoubleWord(NvicClearPending, 1u << 31);

            void SendHeader()
            {
                gpio.OnGPIO(2, false);
                RunFor(13 * bitTime);
                gpio.OnGPIO(2, true);
                RunFor(bitTime);
                DriveLinReceiveSymbol(gpio, 0x55, bitTime);
                DriveLinReceiveSymbol(gpio, 0x92, bitTime);
            }
        }

        private static void CheckLinHeader(IMachine machine, IBusController bus)
        {
            const ulong address = FirstInstance;
            const ulong clock = IPCBase + 4 * 27;
            const ulong lineStatus = 8;
            const ulong identifier = 0x34;
            const ulong bitTime = 50_000; // 20 kbit/s from 120 MHz / (16 * 375).
            var uart = (YuntuLINFlexD)machine["sysbus.linFlexD0"];
            var gpioA = (YuntuGPIO)machine["sysbus.gpioa"];
            var route = Instances[0].Routes[0];
            bus.WriteDoubleWord(route.TxMux, route.Function);
            bus.WriteDoubleWord(clock, ClockEnable);
            bus.WriteDoubleWord(address + LineControl, 0x391);
            bus.WriteDoubleWord(address + IntegerBaud, 375);
            bus.WriteDoubleWord(address + identifier, 0x12);
            bus.WriteDoubleWord(address + BidirectionalControl, 0xe100);
            Equal(0xe000, bus.ReadDoubleWord(address + BidirectionalControl), "initialization mode ignores HTRQ");
            bus.WriteDoubleWord(address + LineControl, 0x390);
            bus.WriteDoubleWord(address + InterruptEnable, TxFlag);
            bus.WriteDoubleWord(address + BidirectionalControl, 0xe300);
            Equal(0xe100, bus.ReadDoubleWord(address + BidirectionalControl), "HTRQ takes precedence over ABRQ");
            Equal(3, (bus.ReadDoubleWord(address + lineStatus) >> 12) & 0xf, "LINS shows Break");
            Equal(0, gpioA.IsDrivingHigh(3) ? 1u : 0u, "LIN TX drives a dominant break");

            RunFor(4 * bitTime);
            bus.WriteDoubleWord(clock, 0);
            RunFor(10 * bitTime);
            Equal(3, (bus.ReadDoubleWord(address + lineStatus) >> 12) & 0xf, "clock gating holds the break state");
            Equal(0, gpioA.IsDrivingHigh(3) ? 1u : 0u, "clock gating holds the break level");
            bus.WriteDoubleWord(clock, ClockEnable);
            RunFor(9 * bitTime - 1);
            Equal(0, gpioA.IsDrivingHigh(3) ? 1u : 0u, "break remains dominant until thirteen bit periods");
            RunFor(1);
            Equal(4, (bus.ReadDoubleWord(address + lineStatus) >> 12) & 0xf, "LINS shows delimiter on the boundary");
            Equal(1, gpioA.IsDrivingHigh(3) ? 1u : 0u, "delimiter is recessive on TX");
            RunFor(2 * bitTime - 1);
            Equal(1, gpioA.IsDrivingHigh(3) ? 1u : 0u, "TBDE holds delimiter for two periods");
            RunFor(1);

            CheckLinSymbol(bus, gpioA, 5, 0x55, bitTime);
            // ID 0x12 has even P0 = 0 and odd P1 = 1.
            CheckLinSymbol(bus, gpioA, 6, 0x92, bitTime);
            Equal(7, (bus.ReadDoubleWord(address + lineStatus) >> 12) & 0xf, "LINS shows header complete");
            Equal(0xe000, bus.ReadDoubleWord(address + BidirectionalControl), "PID stop clears HTRQ without setting DTRQ for a subscriber");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "header completion does not trigger data-transmitted IRQ");

            CheckBreakLength(13, 23);
            CheckBreakLength(14, 36);
            CheckBreakLength(15, 50);
            RunFor(bitTime);
            Equal(5, (bus.ReadDoubleWord(address + lineStatus) >> 12) & 0xf, "single-bit delimiter enters Sync");
            RunFor(bitTime / 4);
            bus.WriteDoubleWord(address + BidirectionalControl, bus.ReadDoubleWord(address + BidirectionalControl) | 0x200);
            RunFor(3 * bitTime / 4 - 1);
            Equal(0x6300, bus.ReadDoubleWord(address + BidirectionalControl), "HTRQ and ABRQ remain pending until the current bit ends");
            Equal(0, gpioA.IsDrivingHigh(3) ? 1u : 0u, "aborted Sync start bit remains dominant until its boundary");
            RunFor(1);
            Equal(0x6000, bus.ReadDoubleWord(address + BidirectionalControl), "abort clears both requests");
            Equal(2, (bus.ReadDoubleWord(address + lineStatus) >> 12) & 0xf, "abort returns LIN to Idle");
            Equal(1, gpioA.IsDrivingHigh(3) ? 1u : 0u, "abort returns LIN TX to recessive");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "abort does not report data transmission");
            bus.WriteDoubleWord(route.TxMux, 0);
            bus.WriteDoubleWord(clock, ClockEnable | SoftwareReset);
            bus.WriteDoubleWord(clock, 0);

            void CheckBreakLength(uint encoding, ulong bitPeriods)
            {
                var configuration = (encoding << 8) | 0x90;
                bus.WriteDoubleWord(address + LineControl, configuration | 1);
                bus.WriteDoubleWord(address + BidirectionalControl, 0x6000);
                bus.WriteDoubleWord(address + LineControl, configuration);
                bus.WriteByte(address + BidirectionalControl + 1, 0x61);

                RunFor(bitPeriods * bitTime - 1);
                Equal(3, (bus.ReadDoubleWord(address + lineStatus) >> 12) & 0xf, $"MBL {encoding} remains in Break before {bitPeriods} periods");
                Equal(0, gpioA.IsDrivingHigh(3) ? 1u : 0u, $"MBL {encoding} keeps TX dominant through the break");
                RunFor(1);
                Equal(4, (bus.ReadDoubleWord(address + lineStatus) >> 12) & 0xf, $"MBL {encoding} enters Delimiter at {bitPeriods} periods");
                Equal(1, gpioA.IsDrivingHigh(3) ? 1u : 0u, $"MBL {encoding} releases the TX break at the delimiter");
            }
        }

        private static void CheckLinSymbol(IBusController bus, YuntuGPIO gpio, uint state, byte symbol, ulong bitTime, uint stopBits = 1)
        {
            Equal(state, (bus.ReadDoubleWord(FirstInstance + 8) >> 12) & 0xf, $"LINS transmits symbol 0x{symbol:x2}");
            Equal(0, gpio.IsDrivingHigh(3) ? 1u : 0u, $"start bit of symbol 0x{symbol:x2}");
            for(var bit = 0; bit < 8; bit++)
            {
                RunFor(bitTime);
                Equal((uint)(symbol >> bit) & 1u, gpio.IsDrivingHigh(3) ? 1u : 0u, $"bit {bit} of symbol 0x{symbol:x2}");
            }
            RunFor(bitTime);
            Equal(1, gpio.IsDrivingHigh(3) ? 1u : 0u, $"stop bit of symbol 0x{symbol:x2}");
            RunFor(stopBits * bitTime - 1);
            Equal(1, gpio.IsDrivingHigh(3) ? 1u : 0u, $"symbol 0x{symbol:x2} drives recessive through its stop bits");
            Equal(state, (bus.ReadDoubleWord(FirstInstance + 8) >> 12) & 0xf, $"symbol 0x{symbol:x2} remains active during its stop bits");
            Equal(0, bus.ReadDoubleWord(FirstInstance + 8) & TxFlag, "DTF remains clear during the stop bits");
            RunFor(1);
        }

        private static void CheckLinTransmitStopBits(IMachine machine, IBusController bus)
        {
            const ulong address = FirstInstance, clock = IPCBase + 4 * 27, bitTime = 50_000;
            const ulong lineStatus = address + 8, identifier = address + 0x34;
            const uint master = 0x310, headerRequest = 1u << 8;
            const uint twoStopBits = 1u << 1, oneBytePublisher = 0x312;
            var gpio = (YuntuGPIO)machine["sysbus.gpioa"];
            var route = Instances[0].Routes[0];
            gpio.OnGPIO(2, true);
            bus.WriteDoubleWord(route.RxMux, route.Function);
            bus.WriteDoubleWord(route.TxMux, route.Function);
            bus.WriteDoubleWord(clock, ClockEnable);
            bus.WriteDoubleWord(address + LineControl, master | 1);
            bus.WriteDoubleWord(address + IntegerBaud, 375);
            bus.WriteDoubleWord(address + GlobalControl, twoStopBits);
            bus.WriteDoubleWord(address + BidirectionalControl, 0x6000);
            bus.WriteDoubleWord(identifier, oneBytePublisher);
            bus.WriteByte(address + TxData, 0x12);
            bus.WriteDoubleWord(address + LineControl, master);
            bus.WriteDoubleWord(address + BidirectionalControl, 0x6000 | headerRequest);

            RunFor(15 * bitTime - 1);
            Equal(4, (bus.ReadDoubleWord(lineStatus) >> 12) & 0xf, "GCR.STOP keeps the two-bit delimiter active with TBDE clear");
            Equal(1, gpio.IsDrivingHigh(3) ? 1u : 0u, "the second delimiter bit stays recessive");
            RunFor(1);
            CheckLinSymbol(bus, gpio, 5, 0x55, bitTime, stopBits: 2);
            CheckLinSymbol(bus, gpio, 6, 0x92, bitTime, stopBits: 2);
            CheckLinSymbol(bus, gpio, 8, 0x12, bitTime, stopBits: 2);
            CheckLinSymbol(bus, gpio, 9, 0xed, bitTime, stopBits: 2);
            Equal(TxFlag, bus.ReadDoubleWord(lineStatus) & TxFlag, "LIN sets DTF at the end of the second checksum stop bit");
            Equal(2, (bus.ReadDoubleWord(lineStatus) >> 12) & 0xf, "LIN returns to Idle after two stop bits");
            Equal(0, bus.ReadDoubleWord(address + LinErrorStatus), "the two-stop-bit frame completes without a bit error");

            bus.WriteDoubleWord(route.RxMux, 0);
            bus.WriteDoubleWord(route.TxMux, 0);
            bus.WriteDoubleWord(clock, ClockEnable | SoftwareReset);
            bus.WriteDoubleWord(clock, 0);
        }

        private static void CheckLinPayloadFormatting(IMachine machine, IBusController bus)
        {
            const ulong address = FirstInstance, clock = IPCBase + 4 * 27, bitTime = 50_000;
            const ulong lineStatus = address + 8, identifier = address + 0x34;
            const uint master = 0x310, loopback = 1u << 5, headerRequest = 1u << 8;
            const uint payloadFormatting = 0x3c, dataReceived = 1u << 2, oneBytePublisher = 0x312, oneByteSubscriber = 0x112;
            var gpio = (YuntuGPIO)machine["sysbus.gpioa"];
            var route = Instances[0].Routes[0];
            gpio.OnGPIO(2, true);
            bus.WriteDoubleWord(route.RxMux, route.Function);
            bus.WriteDoubleWord(route.TxMux, route.Function);
            bus.WriteDoubleWord(clock, ClockEnable);

            bus.WriteDoubleWord(address + LineControl, master | loopback | 1);
            bus.WriteDoubleWord(address + IntegerBaud, 375);
            bus.WriteDoubleWord(address + GlobalControl, payloadFormatting);
            bus.WriteDoubleWord(identifier, oneBytePublisher);
            bus.WriteByte(address + TxData, 0x12);
            bus.WriteDoubleWord(address + LineControl, master | loopback);
            bus.WriteDoubleWord(address + BidirectionalControl, 0x6000 | headerRequest);
            RunFor(14 * bitTime);
            CheckLinSymbol(bus, gpio, 5, 0x55, bitTime);
            CheckLinSymbol(bus, gpio, 6, 0x92, bitTime);
            CheckLinSymbol(bus, gpio, 8, 0xb7, bitTime); // Reverse and invert 0x12.
            CheckLinSymbol(bus, gpio, 9, 0x48, bitTime); // Classic checksum over the wire byte.
            Equal(TxFlag | dataReceived, bus.ReadDoubleWord(lineStatus) & (TxFlag | dataReceived),
                "the formatted payload completes both directions in loopback");
            Equal(0x12, bus.ReadByte(address + TxData), "LIN loopback applies the receive mapping to the wire byte");

            bus.WriteDoubleWord(address + LineControl, master | 1);
            bus.WriteDoubleWord(identifier, oneByteSubscriber);
            bus.WriteDoubleWord(address + LineControl, master);
            bus.WriteDoubleWord(address + BidirectionalControl, 0x6000 | headerRequest);
            RunFor(34 * bitTime);
            DriveLinReceiveSymbol(gpio, 0x27, bitTime);
            DriveLinReceiveSymbol(gpio, 0xd8, bitTime);
            Equal(0, bus.ReadDoubleWord(address + LinErrorStatus), "checksum validates the received wire byte before payload mapping");
            Equal(dataReceived, bus.ReadDoubleWord(lineStatus) & dataReceived, "the formatted response completes");
            Equal(0x1b, bus.ReadByte(address + TxData), "LIN stores the reversed and inverted received payload");

            bus.WriteDoubleWord(route.RxMux, 0);
            bus.WriteDoubleWord(route.TxMux, 0);
            bus.WriteDoubleWord(clock, ClockEnable | SoftwareReset);
            bus.WriteDoubleWord(clock, 0);
        }

        private static void CheckLinResponse(IMachine machine, IBusController bus)
        {
            const ulong address = FirstInstance;
            const ulong clock = IPCBase + 4 * 27;
            const ulong lineStatus = 8, checksumField = 0x2c, identifier = 0x34;
            const ulong bitTime = 50_000;
            const uint irqMask = 1u << 31;
            var uart = (YuntuLINFlexD)machine["sysbus.linFlexD0"];
            var gpioA = (YuntuGPIO)machine["sysbus.gpioa"];
            var route = Instances[0].Routes[0];
            bus.WriteDoubleWord(route.TxMux, route.Function);
            bus.WriteDoubleWord(clock, ClockEnable);
            bus.WriteDoubleWord(address + LineControl, 0x391);
            bus.WriteDoubleWord(address + IntegerBaud, 375);
            bus.WriteDoubleWord(address + InterruptEnable, TxFlag);
            bus.WriteDoubleWord(address + TxData, 0xff10fe01);
            bus.WriteDoubleWord(address + RxData, 0x028c0000);
            bus.WriteWord(address + RxData, 0xa937);
            Equal(0x028ca937, bus.ReadDoubleWord(address + RxData), "LIN DATA8[4..7] support mixed-width MMIO");
            bus.WriteDoubleWord(address + checksumField, 0xffffffff);
            Equal(0, bus.ReadDoubleWord(address + checksumField), "LINCFR is read-only with CCD clear");

            StartResponse(0, 0x1e35);
            foreach(var data in new byte[] { 0x01, 0xfe, 0x10, 0xff, 0x37, 0xa9, 0x8c, 0x02 })
            {
                CheckLinSymbol(bus, gpioA, 8, data, bitTime);
            }
            Equal(0x6400, bus.ReadDoubleWord(address + BidirectionalControl), "DTRQ stays set while sending the checksum");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "DTIE stays clear until checksum completes");
            CheckLinSymbol(bus, gpioA, 9, 0x8a, bitTime);
            Equal(0x8a, bus.ReadDoubleWord(address + checksumField), "enhanced checksum includes PID 0xf5 and eight data bytes");
            CheckComplete();
            Equal(irqMask, bus.ReadDoubleWord(NvicSetPending) & irqMask, "LIN response IRQ reaches the NVIC");
            bus.WriteByte(address + lineStatus, (byte)TxFlag);
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "W1C DTF drops the response IRQ");
            bus.WriteDoubleWord(NvicClearPending, irqMask);

            bus.WriteWord(address + TxData, 0x10fe);
            StartResponse(0, 0x735);
            CheckLinSymbol(bus, gpioA, 8, 0xfe, bitTime);
            CheckLinSymbol(bus, gpioA, 8, 0x10, bitTime);
            CheckLinSymbol(bus, gpioA, 9, 0xf0, bitTime);
            Equal(0xf0, bus.ReadDoubleWord(address + checksumField), "classic checksum excludes the PID");
            CheckComplete();

            bus.WriteByte(address + TxData, 0x87);
            StartResponse(0x8000, 0x235, checksum: 0x33);
            CheckLinSymbol(bus, gpioA, 8, 0x87, bitTime);
            CheckLinSymbol(bus, gpioA, 9, 0x33, bitTime);
            Equal(0x33, bus.ReadDoubleWord(address + checksumField), "software checksum remains in LINCFR");
            CheckComplete();

            StartResponse(0xc000, 0x235);
            CheckLinSymbol(bus, gpioA, 8, 0x87, bitTime);
            CheckComplete();
            Equal(0x33, bus.ReadDoubleWord(address + checksumField), "disabling checksum calculation retains the software value");

            StartResponse(0x4000, 0x235);
            CheckLinSymbol(bus, gpioA, 8, 0x87, bitTime);
            CheckComplete();
            RunFor(bitTime);
            Equal(0x82, bus.ReadDoubleWord(address + checksumField), "CFD suppresses the symbol but publishes the hardware checksum");

            StartResponse(0, 0x235);
            RunFor(bitTime / 4);
            bus.WriteDoubleWord(address + BidirectionalControl, 0x6600);
            RunFor(3 * bitTime / 4 - 1);
            Equal(0x6600, bus.ReadDoubleWord(address + BidirectionalControl), "ABRQ waits for the response bit boundary");
            RunFor(1);
            Equal(0x6000, bus.ReadDoubleWord(address + BidirectionalControl), "response abort clears DTRQ and ABRQ");
            Equal(0x2000, bus.ReadDoubleWord(address + lineStatus) & 0xf002, "abort enters Idle without DTF");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "response abort leaves the IRQ low");
            bus.WriteDoubleWord(route.TxMux, 0);
            bus.WriteDoubleWord(clock, ClockEnable | SoftwareReset);
            bus.WriteDoubleWord(clock, 0);
            bus.WriteDoubleWord(NvicClearPending, irqMask);

            void StartResponse(uint mode, uint bidr, byte? checksum = null)
            {
                bus.WriteDoubleWord(address + LineControl, mode | 0x391);
                if(checksum.HasValue)
                {
                    var previousChecksum = bus.ReadByte(address + checksumField);
                    bus.WriteByte(address + checksumField, 0x11);
                    RunFor(26); // The register bus is 40 MHz, one edge per 25 ns.
                    bus.WriteWord(address + checksumField, (ushort)(0xff00 | checksum.Value));
                    Equal(previousChecksum, bus.ReadDoubleWord(address + checksumField), "software CRC writes await the register clock");
                    RunFor(49);
                    Equal(0x11, bus.ReadDoubleWord(address + checksumField), "the first CRC write crosses before the second");
                    bus.WriteDoubleWord(clock, 0);
                    RunFor(1_000);
                    Equal(0x11, bus.ReadDoubleWord(address + checksumField), "gating holds a pending CRC write");
                    bus.WriteDoubleWord(clock, ClockEnable);
                    RunFor(26);
                    Equal(checksum.Value, bus.ReadDoubleWord(address + checksumField), "the second CRC write resumes on the register clock");
                }
                bus.WriteDoubleWord(address + LineControl, mode | 0x390);
                bus.WriteDoubleWord(address + identifier, bidr);
                bus.WriteByte(address + BidirectionalControl + 1, 0x61);
                RunFor(34 * bitTime);
                Equal(0x6400, bus.ReadDoubleWord(address + BidirectionalControl), "HTRQ clears and DTRQ asserts at the end of PID");
                Equal(0, uart.IRQ.IsSet ? 1u : 0u, "data transmission starts with IRQ low");
            }

            void CheckComplete()
            {
                Equal(0x2002, bus.ReadDoubleWord(address + lineStatus) & 0xf002, "final stop enters Idle and latches DTF");
                Equal(0x6000, bus.ReadDoubleWord(address + BidirectionalControl), "final stop clears DTRQ");
                Equal(1, gpioA.IsDrivingHigh(3) ? 1u : 0u, "TX stays recessive after the response");
                Equal(1, uart.IRQ.IsSet ? 1u : 0u, "DTIE asserts after response completion");
            }
        }

        private static void CheckLinReceiveNoise(IMachine machine, IBusController bus)
        {
            const ulong address = FirstInstance, clock = IPCBase + 4 * 27, bitTime = 50_000;
            const ulong lineStatus = address + 8, errors = address + LinErrorStatus;
            const uint noise = 1, received = 4, framingError = 1u << 8, irqMask = 1u << 31;
            var uart = (YuntuLINFlexD)machine["sysbus.linFlexD0"];
            var gpioA = (YuntuGPIO)machine["sysbus.gpioa"];
            var route = Instances[0].Routes[0];
            gpioA.OnGPIO(2, true);
            bus.WriteDoubleWord(route.RxMux, route.Function);
            bus.WriteDoubleWord(route.TxMux, route.Function);
            bus.WriteDoubleWord(clock, ClockEnable);
            bus.WriteDoubleWord(address + LineControl, 0x4311); // Master, no checksum byte.
            bus.WriteDoubleWord(address + IntegerBaud, 375);
            bus.WriteDoubleWord(address + Control, 0x04800001); // UART with reduced oversampling of four.
            bus.WriteDoubleWord(address + Control, 0);
            Equal(20_000, uart.BaudRate, "LIN ignores the previous UART oversampling configuration");
            bus.WriteDoubleWord(address + InterruptEnable, received | framingError);
            bus.WriteDoubleWord(address + LineControl, 0x4310);
            bus.WriteDoubleWord(address + 0x34, 0x12);

            StartHeader();
            Drive(false);
            DriveNoisyBit(true);
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "a mixed data sample does not signal the frame IRQ early");
            gpioA.OnGPIO(2, false);
            RunFor(7 * bitTime);
            Drive(true);
            Equal(1, bus.ReadByte(address + TxData), "the LIN majority preserves the first data bit despite a low midpoint");
            Equal(noise, bus.ReadDoubleWord(errors) & (noise | framingError), "the mixed data samples latch NF without a framing error");
            Equal(received, bus.ReadDoubleWord(lineStatus) & received, "the noisy but valid character still completes the response");
            bus.WriteWord(lineStatus, 0x304);
            bus.WriteByte(errors, (byte)noise);
            Equal(0, bus.ReadDoubleWord(errors) & noise, "NF is write-one-to-clear");

            StartHeader();
            gpioA.OnGPIO(2, false);
            RunFor(9 * bitTime);
            DriveNoisyBit(false);
            gpioA.OnGPIO(2, true);
            Equal(noise | framingError, bus.ReadDoubleWord(errors) & (noise | framingError), "a dominant stop majority raises FEF despite a recessive midpoint");
            Equal(0, bus.ReadDoubleWord(lineStatus) & received, "the invalid stop does not complete a LIN response");
            bus.WriteWord(errors, (ushort)(noise | framingError));

            StartHeader();
            DriveNoisyBit(false);
            gpioA.OnGPIO(2, false);
            RunFor(8 * bitTime);
            Drive(true);
            Equal(noise, bus.ReadDoubleWord(errors) & (noise | framingError), "a noisy dominant start majority still qualifies the character");
            Equal(received, bus.ReadDoubleWord(lineStatus) & received, "the next response completes after the bad stop");

            bus.WriteDoubleWord(route.RxMux, 0);
            bus.WriteDoubleWord(route.TxMux, 0);
            bus.WriteDoubleWord(clock, ClockEnable | SoftwareReset);
            bus.WriteDoubleWord(clock, 0);
            bus.WriteDoubleWord(NvicClearPending, irqMask);

            void StartHeader()
            {
                bus.WriteWord(address + BidirectionalControl, 0x6100);
                RunFor(34 * bitTime);
                Equal(0x7000, bus.ReadDoubleWord(lineStatus) & 0xf000, "master is ready to receive a response");
            }

            void Drive(bool high)
            {
                gpioA.OnGPIO(2, high);
                RunFor(bitTime);
            }

            void DriveNoisyBit(bool high)
            {
                gpioA.OnGPIO(2, high);
                RunFor(15 * bitTime / 32);
                gpioA.OnGPIO(2, !high);
                RunFor(bitTime / 16);
                gpioA.OnGPIO(2, high);
                RunFor(15 * bitTime / 32);
            }
        }

        private static void CheckLinReceive(IMachine machine, IBusController bus)
        {
            const ulong address = FirstInstance, clock = IPCBase + 4 * 27;
            const ulong lineStatus = 8, checksumField = 0x2c, identifier = 0x34;
            const ulong bitTime = 50_000;
            const uint rxBusy = 0x80, rxDataPending = 0x100, rxMessageReady = 0x200, rxFlag = 4;
            const uint checksumError = 0x1000, frameError = 0x100, overrun = 0x80, irqMask = 1u << 31;
            var uart = (YuntuLINFlexD)machine["sysbus.linFlexD0"];
            var gpioA = (YuntuGPIO)machine["sysbus.gpioa"];
            var gpioB = (YuntuGPIO)machine["sysbus.gpiob"];
            var route = Instances[0].Routes[0];
            gpioA.OnGPIO(2, true);
            bus.WriteDoubleWord(route.RxMux, route.Function);
            bus.WriteDoubleWord(route.TxMux, route.Function);
            bus.WriteDoubleWord(clock, ClockEnable);
            bus.WriteDoubleWord(address + LineControl, 0x395);
            bus.WriteDoubleWord(address + IntegerBaud, 375);
            bus.WriteDoubleWord(address + InterruptEnable, checksumError | frameError | overrun | rxFlag);
            bus.WriteDoubleWord(address + LineControl, 0x394);
            bus.WriteDoubleWord(address + identifier, 0x412);
            StartHeader();
            gpioB.OnGPIO(0, true);
            gpioB.OnGPIO(0, false);
            RunFor(bitTime);
            Equal(0x7000, bus.ReadDoubleWord(address + lineStatus) & 0xf080, "an unselected pad cannot start LIN reception");

            SendSymbol(0x11, beforeStopSample: () =>
            {
                Equal(0x8000 | rxBusy, bus.ReadDoubleWord(address + lineStatus) & 0xf384, "first data byte awaits its stop sample");
                Equal(0, bus.ReadByte(address + TxData), "DATA0 remains unchanged before the stop sample");
            });
            Equal(rxDataPending, bus.ReadDoubleWord(address + lineStatus) & (rxDataPending | rxMessageReady | rxFlag), "DRBNE latches on the first data byte");
            Equal(0x11, bus.ReadByte(address + TxData), "received DATA0 at its LIN buffer address");
            SendSymbol(0xa5);
            Equal(0x19180, bus.ReadDoubleWord(address + lineStatus) & 0x7f384, "RDC and RXBUSY during checksum reception");
            Equal(0xa511, bus.ReadWord(address + TxData), "DATA0 and DATA1 are available before the checksum");
            SendSymbol(0xb6, beforeStopSample: () =>
            {
                Equal(0, uart.IRQ.IsSet ? 1u : 0u, "IRQ stays low before the checksum stop sample");
                Equal(0, bus.ReadDoubleWord(address + lineStatus) & rxFlag, "DRF stays clear before the checksum stop sample");
            }, atStopSample: () =>
            {
                Equal(rxFlag, bus.ReadDoubleWord(address + lineStatus) & rxFlag, "checksum validation completes on the protocol clock");
                RunFor(124);
                Equal(0, bus.ReadDoubleWord(address + checksumField), "hardware checksum readback holds before five full register-clock periods");
                RunFor(26);
                Equal(0xb6, bus.ReadDoubleWord(address + checksumField), "the hardware checksum becomes visible within six register clocks");
            });
            Equal(0x12304, bus.ReadDoubleWord(address + lineStatus) & 0x7f384, "valid checksum latches RMB and DRF and returns to Idle");
            Equal(0xb6, bus.ReadDoubleWord(address + checksumField), "calculated enhanced receive checksum");
            Equal(irqMask, bus.ReadDoubleWord(NvicSetPending) & irqMask, "LIN receive completion reaches the NVIC");
            bus.WriteByte(address + lineStatus, (byte)rxFlag);
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "DRF acknowledgement drops the LIN receive interrupt");
            bus.WriteDoubleWord(NvicClearPending, irqMask);

            StartHeader();
            SendSymbol(0x22);
            Equal(overrun, bus.ReadDoubleWord(address + LinErrorStatus), "unreleased RMB raises BOF on new data");
            bus.WriteByte(address + LinErrorStatus, (byte)overrun);
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "clearing BOF drops the IRQ between overrun bytes");
            SendSymbol(0xb1);
            Equal(overrun, bus.ReadDoubleWord(address + LinErrorStatus), "the next data byte relatches BOF while RMB stays set");
            Equal(1, uart.IRQ.IsSet ? 1u : 0u, "the relatched BOF raises its IRQ");
            SendSymbol(0x99);
            Equal(0xa511, bus.ReadWord(address + TxData), "RBLM preserves the unread frame on overrun");
            Equal(0, bus.ReadDoubleWord(address + lineStatus) & rxFlag, "discarded frame does not latch DRF");
            bus.WriteDoubleWord(address + LinErrorStatus, overrun);
            bus.WriteWord(address + lineStatus, (ushort)(rxDataPending | rxMessageReady));
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "BOF write-one-to-clear drops its interrupt");

            StartHeader();
            SendSymbol(0x11);
            SendSymbol(0xa5);
            SendSymbol(0xb7);
            Equal(checksumError, bus.ReadDoubleWord(address + LinErrorStatus), "bad checksum latches CEF");
            Equal(0x2100, bus.ReadDoubleWord(address + lineStatus) & 0xf384, "bad checksum returns to Idle with bytes pending and DRF clear");
            Equal(1, uart.IRQ.IsSet ? 1u : 0u, "CEF raises its interrupt");
            bus.WriteDoubleWord(address + LinErrorStatus, checksumError);
            bus.WriteWord(address + lineStatus, (ushort)rxDataPending);

            StartHeader();
            SendSymbol(0x11, stop: false);
            Equal(frameError, bus.ReadDoubleWord(address + LinErrorStatus), "dominant stop bit latches FEF");
            Equal(0x2000, bus.ReadDoubleWord(address + lineStatus) & 0xf384, "framing error discards the incomplete byte and ends reception");
            Equal(1, uart.IRQ.IsSet ? 1u : 0u, "FEF raises its interrupt");
            bus.WriteDoubleWord(address + LinErrorStatus, frameError);
            gpioA.OnGPIO(2, true);

            bus.WriteDoubleWord(address + LineControl, 0x4395);
            bus.WriteDoubleWord(address + LineControl, 0x4394);
            bus.WriteDoubleWord(address + identifier, 0x12);
            StartHeader();
            SendSymbol(0xda);
            Equal(rxFlag, bus.ReadDoubleWord(address + lineStatus) & rxFlag, "CFD completes reception at the final data byte");
            Equal(0xda, bus.ReadByte(address + TxData), "the released buffer accepts the next valid response");
            Equal(0, bus.ReadDoubleWord(address + LinErrorStatus) & checksumError, "CFD suppresses checksum errors");
            Equal(0x92, bus.ReadDoubleWord(address + checksumField), "CFD leaves hardware checksum calculation enabled");

            bus.WriteDoubleWord(route.RxMux, 0);
            bus.WriteDoubleWord(route.TxMux, 0);
            bus.WriteDoubleWord(clock, ClockEnable | SoftwareReset);
            bus.WriteDoubleWord(clock, 0);
            bus.WriteDoubleWord(NvicClearPending, irqMask);

            void StartHeader()
            {
                bus.WriteByte(address + BidirectionalControl + 1, 0x61);
                RunFor(34 * bitTime);
                Equal(0x7000, bus.ReadDoubleWord(address + lineStatus) & 0xf080, "master awaits a response after its header");
            }

            void SendSymbol(byte value, bool stop = true, Action beforeStopSample = null, Action atStopSample = null)
                => DriveLinReceiveSymbol(gpioA, value, bitTime, stop, beforeStopSample, atStopSample);
        }

        private static void CheckUartPinTransmit(IMachine machine, IBusController bus)
        {
            const ulong address = FirstInstance, clock = IPCBase + 4 * 27, bitTime = 50_000;
            const uint abort = 1u << 9, irqMask = 1u << 31;
            var uart = (YuntuLINFlexD)machine["sysbus.linFlexD0"];
            var gpioA = (YuntuGPIO)machine["sysbus.gpioa"];
            var route = Instances[0].Routes[0];
            var emitted = new List<byte>();
            uart.CharReceived += emitted.Add;
            try
            {
                bus.WriteDoubleWord(clock, ClockEnable);
                bus.WriteDoubleWord(route.TxMux, route.Function);
                bus.WriteDoubleWord(address + LineControl, 1);
                bus.WriteDoubleWord(address + Control, 0x17); // 8E2, TX enabled.
                bus.WriteDoubleWord(address + IntegerBaud, 375);
                bus.WriteDoubleWord(address + GlobalControl, 0x2a); // MSB first, inverted payload, two stop bits.
                bus.WriteDoubleWord(address + InterruptEnable, TxFlag);
                bus.WriteDoubleWord(address + LineControl, 0);
                CheckUartLineState(bus, address, 0x2000, "enabled UART starts idle");
                CheckLevel(true, "enabled UART TX is recessive at idle");
                bus.WriteByte(address + TxData, 0x31);
                CheckUartLineState(bus, address, 0x8000, "UART TX reports data state without RXBUSY");
                CheckLevel(false, "a write starts with a dominant start bit");
                RunFor(bitTime / 4);
                bus.WriteDoubleWord(clock, 0);
                RunFor(20 * bitTime);
                CheckLevel(false, "gating holds the start bit");
                bus.WriteDoubleWord(clock, ClockEnable);
                RunFor(3 * bitTime / 4 - 1);
                CheckLevel(false, "start bit is still on the pad one ns before the first data bit");
                RunFor(1);

                // The reversed and inverted wire byte is 0x73. Its even parity bit is high.
                foreach(var high in new[] { true, true, false, false, true, true, true, false, true, true, true })
                {
                    CheckLevel(high, "data, parity or stop bit");
                    Equal(0, (uint)emitted.Count, "the byte bridge reports no data before the stop bits end");
                    Equal(0, bus.ReadDoubleWord(address + Status) & TxFlag, "DTF stays clear while the word is on the pad");
                    RunFor(bitTime);
                }
                CheckUartLineState(bus, address, 0x2000, "UART TX returns to idle after the second stop bit");
                Equal(1, (uint)emitted.Count, "the byte bridge delivers once at the end of the physical word");
                Equal(0x73, emitted[0], "the byte bridge and GPIO use the same wire payload");
                Equal(TxFlag, bus.ReadDoubleWord(address + Status) & TxFlag, "DTF is set after the second stop bit");
                Equal(irqMask, bus.ReadDoubleWord(NvicSetPending) & irqMask, "physical UART TX completion reaches the NVIC");
                bus.WriteByte(address + Status, (byte)TxFlag);
                bus.WriteDoubleWord(NvicClearPending, irqMask);

                bus.WriteByte(address + TxData, 0xff); // Inversion gives a long dominant run.
                RunFor(3 * bitTime + bitTime / 2);
                bus.WriteDoubleWord(address + BidirectionalControl, abort);
                RunFor(bitTime / 2 - 1);
                CheckLevel(false, "ABRQ preserves the rest of the current bit within a long run");
                CheckUartLineState(bus, address, 0x8000, "UART TX remains in data state until the abort boundary");
                RunFor(1);
                CheckLevel(true, "ABRQ returns TX to recessive at the bit boundary");
                CheckUartLineState(bus, address, 0x2000, "UART TX returns to idle at the abort boundary");
                RunFor(10 * bitTime);
                Equal(1, (uint)emitted.Count, "the aborted word never reaches the byte bridge");
                Equal(0, bus.ReadDoubleWord(address + Status) & TxFlag, "the aborted word never sets DTF");

                bus.WriteByte(address + TxData, 0xff);
                RunFor(bitTime / 2);
                bus.WriteDoubleWord(address + LineControl, 1);
                CheckUartLineState(bus, address, 0x1000, "INIT replaces an active UART transmission state");
                bus.WriteDoubleWord(address + LineControl, 0);
                RunFor(12 * bitTime);
                CheckUartLineState(bus, address, 0x2000, "leaving INIT does not resume the old word");
                Equal(1, (uint)emitted.Count, "the word discarded by INIT never reaches the byte bridge");
                Equal(0, bus.ReadDoubleWord(address + Status) & TxFlag, "the word discarded by INIT never sets DTF");
            }
            finally
            {
                uart.CharReceived -= emitted.Add;
            }
            bus.WriteDoubleWord(route.TxMux, 0);
            bus.WriteDoubleWord(clock, ClockEnable | SoftwareReset);
            bus.WriteDoubleWord(clock, 0);
            bus.WriteDoubleWord(NvicClearPending, irqMask);

            void CheckLevel(bool high, string description)
                => Equal(high ? 1u : 0u, gpioA.IsDrivingHigh(3) ? 1u : 0u, description);
        }

        private static void CheckUartPinReceive(IMachine machine, IBusController bus)
        {
            const ulong address = FirstInstance, clock = IPCBase + 4 * 27, bitTime = 50_000;
            const uint receiveReady = 0x204, framingError = 1u << 8, parityError = 1u << 10, noise = 1;
            const uint irqMask = 1u << 31;
            const byte receiveEnable = 1 << 5;
            var uart = (YuntuLINFlexD)machine["sysbus.linFlexD0"];
            var gpioA = (YuntuGPIO)machine["sysbus.gpioa"];
            var route = Instances[0].Routes[0];
            bus.WriteDoubleWord(clock, ClockEnable);
            bus.WriteDoubleWord(route.RxMux, route.Function);
            gpioA.OnGPIO(2, true);
            ConfigureReceiver(0x23); // 8N1.

            gpioA.OnGPIO(2, false);
            RunFor(bitTime / 4);
            gpioA.OnGPIO(2, true);
            RunFor(10 * bitTime);
            Equal(0, bus.ReadDoubleWord(address + Status) & (receiveReady | framingError), "a short pulse is rejected as a false UART start");
            CheckUartLineState(bus, address, 0x2000, "rejected UART start returns to idle");

            gpioA.OnGPIO(2, false);
            RunFor(bitTime / 4);
            bus.WriteDoubleWord(clock, 0);
            RunFor(bitTime * 4);
            Equal(0, bus.ReadDoubleWord(address + Status) & receiveReady, "the clock gate holds the pending UART start");
            bus.WriteDoubleWord(clock, ClockEnable);
            RunFor(3 * bitTime / 4);
            DriveData(0xa5, 8, noisyFirstBit: true);
            gpioA.OnGPIO(2, true);
            RunFor(bitTime - 1);
            CheckUartLineState(bus, address, 0x8080, "pin reception keeps data state and RXBUSY through the stop bit");
            Equal(0, bus.ReadDoubleWord(address + Status) & receiveReady, "the pin byte stays pending until the stop bit ends");
            RunFor(1);
            CheckUartLineState(bus, address, 0x2000, "pin reception returns to idle at the stop boundary");
            Equal(receiveReady | noise, bus.ReadDoubleWord(address + Status) & (receiveReady | framingError | noise), "majority sampling keeps the byte and sets NF");
            Equal(0xa5, bus.ReadByte(address + RxData), "the UART reads the actual GPIO waveform");
            Equal(irqMask, bus.ReadDoubleWord(NvicSetPending) & irqMask, "pin reception reaches the NVIC");
            bus.WriteDoubleWord(NvicClearPending, irqMask);

            ConfigureReceiver(0x27); // 8E1.
            Start();
            DriveData(0x21, 8);
            Drive(true); // Incorrect parity for two set bits.
            Drive(false); // Invalid final stop bit.
            Equal(receiveReady | parityError | framingError, bus.ReadDoubleWord(address + Status) & (receiveReady | parityError | framingError),
                "pin parity and stop errors reach the UART buffer flags");
            Equal(0x21, bus.ReadByte(address + RxData), "the received payload remains available for error handling");
            Equal(framingError, bus.ReadDoubleWord(address + LinErrorStatus) & framingError, "the pin framing error also reaches LINESR");
            bus.WriteDoubleWord(NvicClearPending, irqMask);

            gpioA.OnGPIO(2, true);
            ConfigureReceiver(0x23);
            Start();
            bus.WriteByte(address + Control, 0);
            CheckUartLineState(bus, address, 0x8080, "clearing RXEN after a pin start preserves RXBUSY");
            DriveData(0x37, 8);
            Drive(true);
            Equal(receiveReady, bus.ReadDoubleWord(address + Status) & receiveReady, "the active pin byte completes with RXEN clear");
            Equal(0x37, bus.ReadByte(address + RxData), "the final pin byte is readable with RXEN clear");
            bus.WriteWord(address + Status, (ushort)receiveReady);
            Start();
            DriveData(0x38, 8);
            Drive(true);
            Equal(0, bus.ReadDoubleWord(address + Status) & receiveReady, "the disabled receiver ignores the next pin start");

            bus.WriteByte(address + Control, receiveEnable);
            uart.WriteChar(0x41);
            uart.WriteChar(0x42);
            RunFor(bitTime);
            bus.WriteByte(address + Control, 0);
            RunFor(9 * bitTime);
            Equal(receiveReady, bus.ReadDoubleWord(address + Status) & receiveReady, "the active bridge byte completes with RXEN clear");
            Equal(0x41, bus.ReadByte(address + RxData), "the final bridge byte is readable with RXEN clear");
            bus.WriteWord(address + Status, (ushort)receiveReady);
            bus.WriteByte(address + Control, receiveEnable);
            uart.WriteChar(0x43);
            RunFor(10 * bitTime);
            Equal(receiveReady, bus.ReadDoubleWord(address + Status) & receiveReady, "the bridge receives again after RXEN is set");
            Equal(0x43, bus.ReadByte(address + RxData), "an unstarted bridge byte is discarded when RXEN is clear");

            const uint fifoEmpty = 1u << 2, fifoNotEmpty = 1u << 4, fifoFlags = fifoEmpty | fifoNotEmpty;
            ConfigureReceiver(0x223); // 8N1 in receive FIFO mode.
            Start();
            bus.WriteByte(address + Control, 0);
            DriveData(0x51, 8);
            Drive(true);
            Equal(fifoNotEmpty, bus.ReadDoubleWord(address + Status) & fifoFlags, "the active pin byte reaches the FIFO with RXEN clear");
            Equal(0x51, bus.ReadByte(address + RxData), "the final pin FIFO byte is readable with RXEN clear");
            Start();
            DriveData(0x52, 8);
            Drive(true);
            Equal(fifoEmpty, bus.ReadDoubleWord(address + Status) & fifoFlags, "the disabled FIFO receiver ignores the next pin start");

            bus.WriteByte(address + Control, receiveEnable);
            uart.WriteChar(0x53);
            uart.WriteChar(0x54);
            RunFor(bitTime);
            bus.WriteByte(address + Control, 0);
            RunFor(9 * bitTime);
            Equal(fifoNotEmpty, bus.ReadDoubleWord(address + Status) & fifoFlags, "the active bridge byte reaches the FIFO with RXEN clear");
            Equal(0x53, bus.ReadByte(address + RxData), "the final bridge FIFO byte is readable with RXEN clear");
            uart.WriteChar(0x55);
            bus.WriteByte(address + Control, receiveEnable);
            uart.WriteChar(0x56);
            RunFor(10 * bitTime);
            Equal(0x56, bus.ReadByte(address + RxData), "the FIFO receives again after RXEN is set without accepting disabled starts");

            ConfigureReceiver(0x34800223); // FIFO, ROSE, OSR=4, CSP=3, still 50 us per bit.
            bus.WriteDoubleWord(address + RxDmaEnable, 1);
            Start();
            gpioA.OnGPIO(2, false);
            RunFor(5 * bitTime / 8);
            gpioA.OnGPIO(2, true); // The first data bit is high at CSP=3, low at the bit midpoint.
            RunFor(3 * bitTime / 8);
            DriveData(0x2d, 7);
            Drive(true);
            Equal(1, bus.ReadDoubleWord(DmaRequests) & 1, "a byte from the RX pin activates the UART RX DMA source");
            Equal(0x5b, bus.ReadByte(address + RxData), "reduced oversampling uses CSP on the actual pin");
            Equal(0, bus.ReadDoubleWord(DmaRequests) & 1, "popping the pin byte lowers the DMA request");

            ConfigureReceiver(0x78800023, reducedDivisor: 750); // 8N1, ROSE, OSR=8, CSP=7.
            Start();
            // The first of the three samples is low. The later samples vote high.
            RunFor(7 * bitTime / 16);
            gpioA.OnGPIO(2, true);
            RunFor(bitTime / 4);
            gpioA.OnGPIO(2, false);
            RunFor(5 * bitTime / 16);
            DriveData(0x2d, 7);
            Drive(true);
            Equal(receiveReady | noise, bus.ReadDoubleWord(address + Status) & (receiveReady | framingError | noise),
                "eightfold oversampling detects mixed samples and completes reception");
            Equal(0x5b, bus.ReadByte(address + RxData), "eightfold oversampling chooses the majority with CSP set to seven");

            const uint unsupportedOversampling = 7u << 24, reducedOversampling = 1u << 23;
            ConfigureReceiver(0x23 | unsupportedOversampling | reducedOversampling);
            gpioA.OnGPIO(2, false);
            CheckUartLineState(bus, address, 0x2000, "unsupported reduced oversampling cannot start reception on the pin");
            gpioA.OnGPIO(2, true);
            uart.WriteChar(0x61);
            RunFor(20 * bitTime);
            Equal(0, bus.ReadDoubleWord(address + Status) & receiveReady, "unsupported reduced oversampling rejects a bridge frame");

            ConfigureReceiver(0x33 | unsupportedOversampling | reducedOversampling, loopback: true);
            bus.WriteByte(address + TxData, 0x62);
            RunFor(20 * bitTime);
            Equal(0, bus.ReadDoubleWord(address + Status) & receiveReady, "unsupported reduced oversampling rejects a loopback frame");

            ConfigureReceiver(0x33 | unsupportedOversampling, loopback: true);
            bus.WriteByte(address + TxData, 0x63);
            RunFor(10 * bitTime);
            Equal(receiveReady, bus.ReadDoubleWord(address + Status) & receiveReady, "normal oversampling ignores the OSR field");
            Equal(0x63, bus.ReadByte(address + RxData), "loopback receives the byte with normal oversampling");

            bus.WriteDoubleWord(route.RxMux, 0);
            bus.WriteDoubleWord(clock, ClockEnable | SoftwareReset);
            bus.WriteDoubleWord(clock, 0);
            bus.WriteDoubleWord(NvicClearPending, irqMask);

            void ConfigureReceiver(uint configuration, bool loopback = false, uint reducedDivisor = 1500)
            {
                var lineMode = loopback ? 1u << 5 : 0u;
                bus.WriteDoubleWord(address + LineControl, lineMode | 1);
                bus.WriteDoubleWord(address + Control, configuration);
                bus.WriteDoubleWord(address + IntegerBaud, (configuration & (1u << 23)) == 0 ? 375u : reducedDivisor);
                bus.WriteDoubleWord(address + InterruptEnable, (receiveReady & 4) | framingError);
                bus.WriteDoubleWord(address + LineControl, lineMode);
            }

            void Start()
            {
                gpioA.OnGPIO(2, true);
                Drive(false);
            }

            void Drive(bool high)
            {
                gpioA.OnGPIO(2, high);
                RunFor(bitTime);
            }

            void DriveData(uint data, int bits, bool noisyFirstBit = false)
            {
                for(var bit = 0; bit < bits; bit++)
                {
                    var high = ((data >> bit) & 1) != 0;
                    if(bit == 0 && noisyFirstBit)
                    {
                        var glitch = 15 * bitTime / 32;
                        gpioA.OnGPIO(2, !high);
                        RunFor(glitch);
                        gpioA.OnGPIO(2, high);
                        RunFor(bitTime - glitch);
                    }
                    else
                    {
                        Drive(high);
                    }
                }
            }
        }

        private static void CheckInternalLoopback(IMachine machine, IBusController bus)
        {
            const ulong address = FirstInstance, clock = IPCBase + 4 * 27, bitTime = 50_000;
            const ulong control = address + LineControl, status = address + 8, uartStatus = address + Status;
            const ulong identifier = address + 0x34, requests = address + BidirectionalControl;
            const uint loopback = 1u << 5, master = 0x310, received = 1u << 2, receiveReady = 1u << 9;
            const uint headerRequest = 1u << 8, abort = 1u << 9, idleOnBitError = 1u << 14;
            const uint completion = TxFlag | received, irqMask = 1u << 31;
            var uart = (YuntuLINFlexD)machine["sysbus.linFlexD0"];
            var gpioA = (YuntuGPIO)machine["sysbus.gpioa"];
            var route = Instances[0].Routes[0];
            bus.WriteDoubleWord(clock, ClockEnable);
            bus.WriteDoubleWord(route.RxMux, route.Function);
            bus.WriteDoubleWord(route.TxMux, route.Function);
            gpioA.OnGPIO(2, false);
            bus.WriteDoubleWord(control, master | loopback | 1);
            bus.WriteDoubleWord(address + IntegerBaud, 375);
            bus.WriteDoubleWord(address + InterruptEnable, completion);
            bus.WriteDoubleWord(identifier, 0x712); // Two bytes, classic checksum, publisher, ID 0x12.
            bus.WriteWord(address + TxData, 0x5427);
            bus.WriteDoubleWord(control, master | loopback);
            bus.WriteDoubleWord(requests, headerRequest | idleOnBitError);
            Equal(0, gpioA.IsDrivingHigh(3) ? 1u : 0u, "the loopback LIN header still drives the TX pad");
            bus.WriteByte(identifier, 0x01);
            bus.WriteWord(address + TxData, 0);
            RunFor(34 * bitTime);
            Equal(0x12, bus.ReadByte(identifier), "LIN loopback receives its transmitted identifier");
            RunFor(30 * bitTime - 1);
            Equal(0, bus.ReadDoubleWord(status) & completion, "LIN loopback waits through the final stop bit");
            RunFor(1);
            Equal(completion | receiveReady, bus.ReadDoubleWord(status) & (completion | receiveReady), "LIN loopback completes TX and RX");
            Equal(0x5427, bus.ReadWord(address + TxData), "LIN loopback stores the bytes observed on the internal wire");
            Equal(0, bus.ReadDoubleWord(address + LinErrorStatus), "LIN loopback ignores the mismatched external RX pin");
            Equal(irqMask, bus.ReadDoubleWord(NvicSetPending) & irqMask, "LIN loopback completion reaches the NVIC");
            bus.WriteDoubleWord(control, master);
            Equal(loopback, bus.ReadDoubleWord(control) & loopback, "normal mode preserves LBKM");

            bus.WriteDoubleWord(control, loopback | 1);
            bus.WriteDoubleWord(route.RxMux, 0);
            bus.WriteDoubleWord(route.TxMux, 0);
            bus.WriteDoubleWord(NvicClearPending, irqMask);
            bus.WriteDoubleWord(address + Control, 0x33); // 8N1 with both TX and RX enabled.
            bus.WriteDoubleWord(control, loopback);
            uart.WriteChar(0x99);
            bus.WriteByte(address + TxData, 0x5a);
            RunFor(4 * bitTime);
            bus.WriteDoubleWord(clock, 0);
            RunFor(10 * bitTime);
            Equal(0, bus.ReadDoubleWord(uartStatus) & completion, "gating pauses both sides of UART loopback");
            bus.WriteDoubleWord(clock, ClockEnable);
            RunFor(6 * bitTime - 1);
            Equal(0, bus.ReadDoubleWord(uartStatus) & completion, "UART loopback waits for the stop bit");
            RunFor(1);
            Equal(completion | receiveReady, bus.ReadDoubleWord(uartStatus) & (completion | receiveReady), "UART loopback completes both sides on the same word");
            Equal(0x5a, bus.ReadByte(address + RxData), "UART loopback works without RX or TX mux and ignores the host byte");
            bus.WriteDoubleWord(uartStatus, completion | receiveReady);
            bus.WriteDoubleWord(NvicClearPending, irqMask);

            bus.WriteByte(address + TxData, 0x37);
            RunFor(3 * bitTime + bitTime / 2);
            bus.WriteDoubleWord(requests, abort);
            RunFor(12 * bitTime);
            Equal(0, bus.ReadDoubleWord(uartStatus) & completion, "ABRQ stops the unfinished loopback word from reaching RX");
            bus.WriteByte(address + TxData, 0xc3);
            RunFor(10 * bitTime);
            Equal(0xc3, bus.ReadByte(address + RxData), "UART loopback recovers after the aborted word");

            bus.WriteDoubleWord(control, loopback | 1);
            bus.WriteDoubleWord(address + Control, 0x333); // 8N1, TX and RX FIFOs.
            bus.WriteDoubleWord(address + IntegerBaud, 7);
            bus.WriteDoubleWord(address + FractionalBaud, 13); // 125 cycles per bit at 120 MHz.
            bus.WriteDoubleWord(route.TxMux, route.Function);
            bus.WriteDoubleWord(control, loopback);
            var emitted = new List<byte>();
            uart.CharReceived += emitted.Add;
            try
            {
                bus.WriteByte(address + TxData, 0x10);
                bus.WriteByte(address + TxData, 0x20);
                bus.WriteByte(address + TxData, 0x30);
                var previous = 0ul;
                foreach(var (deadline, expected) in new (ulong, byte)[] { (10_417, 0x10), (20_834, 0x20), (31_250, 0x30) })
                {
                    RunFor(deadline - previous - 1);
                    Equal(0, bus.ReadDoubleWord(address + Control) & (7u << 10), "UART FIFO loopback has no byte before the deadline");
                    RunFor(1);
                    Equal(1u << 10, bus.ReadDoubleWord(address + Control) & (7u << 10),
                        $"UART FIFO loopback receives byte 0x{expected:x2} at {deadline} ns with {emitted.Count} external bytes sent");
                    Equal(expected, bus.ReadByte(address + RxData), "UART FIFO loopback preserves byte ordering");
                    Equal(expected, emitted[emitted.Count - 1], "UART FIFO loopback transmits externally with TX selected");
                    previous = deadline;
                }
            }
            finally
            {
                uart.CharReceived -= emitted.Add;
            }

            bus.WriteDoubleWord(route.TxMux, 0);
            gpioA.OnGPIO(2, true);
            bus.WriteDoubleWord(clock, ClockEnable | SoftwareReset);
            bus.WriteDoubleWord(clock, 0);
            bus.WriteDoubleWord(NvicClearPending, irqMask);
        }

        private static void CheckLinTransmitBitError(IMachine machine, IBusController bus)
        {
            const ulong address = FirstInstance, clock = IPCBase + 4 * 27, lineStatus = address + 8, bitTime = 50_000;
            const ulong errorStatus = address + LinErrorStatus, requests = address + BidirectionalControl;
            const uint header = 1u << 8, data = 1u << 10, idleOnBitError = 1u << 14, wakeup = 1u << 12;
            const uint bitError = 1u << 13, captureState = 1u << 16, irqMask = 1u << 31;
            var uart = (YuntuLINFlexD)machine["sysbus.linFlexD0"];
            var gpioA = (YuntuGPIO)machine["sysbus.gpioa"];
            var route = Instances[0].Routes[0];
            gpioA.OnGPIO(2, true);
            bus.WriteDoubleWord(route.RxMux, route.Function);
            bus.WriteDoubleWord(route.TxMux, route.Function);
            bus.WriteDoubleWord(clock, ClockEnable);
            bus.WriteDoubleWord(address + LineControl, 0x311 | captureState);
            bus.WriteDoubleWord(address + IntegerBaud, 375);
            bus.WriteDoubleWord(address + 0x34, 0x312); // One-byte publisher, classic checksum, ID 0x12.
            bus.WriteByte(address + TxData, 0xff);
            bus.WriteDoubleWord(address + LineControl, 0x310 | captureState);

            bus.WriteDoubleWord(requests, header | idleOnBitError);
            RunFor(5 * bitTime);
            Equal(0, bus.ReadDoubleWord(errorStatus), "matching break feedback keeps BEF clear");
            gpioA.OnGPIO(2, true); // The transceiver fails to echo the dominant break.
            RunFor(bitTime / 4);
            bus.WriteDoubleWord(clock, 0);
            RunFor(3 * bitTime);
            Equal(0, bus.ReadDoubleWord(errorStatus), "clock gate holds the LIN transmit sample");
            bus.WriteDoubleWord(clock, ClockEnable);
            RunFor(bitTime / 4 - 1);
            Equal(0, bus.ReadDoubleWord(errorStatus), "BEF is clear one ns before the bit sample");
            RunFor(1);
            Equal(bitError, bus.ReadDoubleWord(errorStatus), "the sampled RX/TX mismatch sets BEF");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "BEF latches when BEIE is masked");
            bus.WriteDoubleWord(address + InterruptEnable, bitError);
            Equal(irqMask, bus.ReadDoubleWord(NvicSetPending) & irqMask, "unmasking BEIE sends BEF to the NVIC");
            bus.WriteDoubleWord(errorStatus, bitError);
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "BEF is W1C");
            bus.WriteDoubleWord(NvicClearPending, irqMask);
            RunFor(bitTime / 2 - 1);
            Equal(0x3000, bus.ReadDoubleWord(lineStatus) & 0xf000, "IOBE preserves the rest of the corrupt bit");
            RunFor(1);
            Equal(0x2000, bus.ReadDoubleWord(lineStatus) & 0xf002, "IOBE returns to Idle without DTF even after acknowledging BEF");
            Equal(0, bus.ReadDoubleWord(requests) & (header | data), "the pending header request is dropped");
            Equal(1, gpioA.IsDrivingHigh(3) ? 1u : 0u, "the aborted break releases TX to recessive");

            bus.WriteDoubleWord(requests, header);
            RunFor(35 * bitTime); // Enter the first data bit after the 34-bit header and the start bit.
            gpioA.OnGPIO(2, false);
            RunFor(bitTime / 2);
            Equal(bitError, bus.ReadDoubleWord(errorStatus), "a recessive data bit seen as dominant also sets BEF");
            Equal(0x8000, bus.ReadDoubleWord(lineStatus) & 0xf000, "IOBE clear keeps transmitting data");
            gpioA.OnGPIO(2, true);
            RunFor(20 * bitTime);
            Equal(0, bus.ReadDoubleWord(requests) & (header | data), "capture does not stall the frame engine");
            Equal(0x8000, bus.ReadDoubleWord(lineStatus) & 0xf002, "NLSE preserves the data state after the frame ends without DTF");
            bus.WriteDoubleWord(errorStatus, bitError);
            bus.WriteDoubleWord(NvicClearPending, irqMask);
            Equal(0x2000, bus.ReadDoubleWord(lineStatus) & 0xf002, "clearing BEF exposes the current idle state");
            Equal(0, bus.ReadDoubleWord(errorStatus), "matching feedback after acknowledgment produces no new bit error");

            bus.WriteDoubleWord(requests, header | idleOnBitError);
            RunFor(54 * bitTime);
            Equal(TxFlag, bus.ReadDoubleWord(lineStatus) & TxFlag, "the next clean frame signals DTF");
            bus.WriteByte(lineStatus, (byte)TxFlag);
            bus.WriteDoubleWord(requests, wakeup | idleOnBitError);
            gpioA.OnGPIO(2, true);
            RunFor(bitTime / 2);
            Equal(0, bus.ReadDoubleWord(errorStatus), "wake-up transmission skips the bit error check");
            Equal(wakeup, bus.ReadDoubleWord(requests) & wakeup, "a wake-up request remains active on mismatched feedback");
            RunFor(10 * bitTime - bitTime / 2);
            Equal(0, bus.ReadDoubleWord(requests) & wakeup, "the wake-up request completes despite the mismatch");

            bus.WriteDoubleWord(address + LineControl, 1);
            bus.WriteDoubleWord(address + 0x40, 1);
            bus.WriteDoubleWord(address + 0x4c, 0x312); // One-byte slave publisher for the same header.
            bus.WriteDoubleWord(address + LineControl, 0);
            DriveLinHeader(gpioA, 0x92, bitTime);
            bus.WriteDoubleWord(requests, data | idleOnBitError);
            gpioA.OnGPIO(2, true);
            RunFor(bitTime);
            Equal(bitError, bus.ReadDoubleWord(errorStatus), "slave response mismatch sets BEF");
            Equal(0, bus.ReadDoubleWord(requests) & data, "IOBE clears the slave response request");
            Equal(0x2000, bus.ReadDoubleWord(lineStatus) & 0xf003, "slave abort clears HRF and returns to Idle without DTF");
            Equal(irqMask, bus.ReadDoubleWord(NvicSetPending) & irqMask, "slave BEF reaches the same NVIC line");

            bus.WriteDoubleWord(route.RxMux, 0);
            bus.WriteDoubleWord(route.TxMux, 0);
            bus.WriteDoubleWord(clock, ClockEnable | SoftwareReset);
            bus.WriteDoubleWord(clock, 0);
            bus.WriteDoubleWord(NvicClearPending, irqMask);
        }

        private static void CheckLinStateInterrupt(IMachine machine, IBusController bus)
        {
            const ulong address = FirstInstance, clock = IPCBase + 4 * 27, lineStatus = address + 8, bitTime = 50_000;
            const uint stateMask = 0xf000, stateInterruptEnable = 1u << 6, irqMask = 1u << 31;
            const uint receiveComplete = 1u << 2;
            const uint delimiter = 4, sync = 5, identifier = 6, checksum = 9;
            var uart = (YuntuLINFlexD)machine["sysbus.linFlexD0"];
            var gpioA = (YuntuGPIO)machine["sysbus.gpioa"];
            var route = Instances[0].Routes[0];
            bus.WriteDoubleWord(clock, ClockEnable);
            bus.WriteDoubleWord(route.TxMux, route.Function);
            bus.WriteDoubleWord(address + LineControl, 0x311);
            bus.WriteDoubleWord(address + IntegerBaud, 375);
            bus.WriteDoubleWord(address + InterruptEnable, stateInterruptEnable);
            bus.WriteDoubleWord(address + 0x34, 0x312); // One-byte publisher, classic checksum, ID 0x12.
            bus.WriteByte(address + TxData, 0x5a);
            bus.WriteDoubleWord(address + LineControl, 0x310);
            bus.WriteDoubleWord(address + BidirectionalControl, 1u << 8);
            RunFor(13 * bitTime - 1);
            CheckState(3, false);
            RunFor(1);
            CheckState(delimiter, true);
            bus.WriteWord(lineStatus, 0xe000);
            CheckState(delimiter, true);
            Acknowledge(delimiter);
            RunFor(bitTime);
            CheckState(sync, true);
            bus.WriteDoubleWord(clock, 0);
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "IPC gating masks the pending state interrupt");
            RunFor(2 * bitTime);
            bus.WriteDoubleWord(clock, ClockEnable);
            CheckState(sync, true);
            Acknowledge(sync);
            RunFor(10 * bitTime);
            CheckState(identifier, true);
            Acknowledge(identifier);
            RunFor(10 * bitTime);
            CheckState(8, false);
            RunFor(10 * bitTime);
            CheckState(checksum, true);
            Acknowledge(checksum);
            RunFor(10 * bitTime);
            CheckState(2, false);

            gpioA.OnGPIO(2, true);
            bus.WriteDoubleWord(route.RxMux, route.Function);
            bus.WriteDoubleWord(address + LineControl, 1);
            bus.WriteDoubleWord(address + 0x40, 1);
            bus.WriteDoubleWord(address + 0x4c, 0x112); // One-byte subscriber, classic checksum, ID 0x12.
            bus.WriteDoubleWord(address + InterruptEnable, receiveComplete);
            bus.WriteDoubleWord(address + LineControl, 0);
            gpioA.OnGPIO(2, false);
            RunFor(11 * bitTime);
            CheckState(delimiter, false);
            bus.WriteDoubleWord(address + InterruptEnable, stateInterruptEnable | receiveComplete);
            CheckState(delimiter, false);
            RunFor(2 * bitTime);
            gpioA.OnGPIO(2, true);
            RunFor(bitTime);
            CheckState(sync, true);
            Acknowledge(sync);
            DriveLinReceiveSymbol(gpioA, 0x55, bitTime);
            CheckState(identifier, true);
            Acknowledge(identifier);
            DriveLinReceiveSymbol(gpioA, 0x92, bitTime);
            CheckState(7, false);
            DriveLinReceiveSymbol(gpioA, 0x5a, bitTime);
            CheckState(checksum, true);
            DriveLinReceiveSymbol(gpioA, 0xa5, bitTime);
            CheckState(2, true);
            bus.WriteByte(lineStatus + 1, 0xf0);
            CheckState(2, true);
            bus.WriteByte(lineStatus, (byte)receiveComplete);
            bus.WriteDoubleWord(NvicClearPending, irqMask);
            CheckState(2, false);

            gpioA.OnGPIO(2, false);
            RunFor(11 * bitTime);
            CheckState(delimiter, true);
            bus.WriteDoubleWord(address + LineControl, 1);
            gpioA.OnGPIO(2, true);
            bus.WriteDoubleWord(NvicClearPending, irqMask);
            CheckState(1, false);

            bus.WriteDoubleWord(route.RxMux, 0);
            bus.WriteDoubleWord(route.TxMux, 0);
            bus.WriteDoubleWord(clock, ClockEnable | SoftwareReset);
            bus.WriteDoubleWord(clock, 0);

            void CheckState(uint expected, bool interrupt)
            {
                Equal(expected << 12, bus.ReadDoubleWord(lineStatus) & stateMask, "LIN state");
                Equal(interrupt ? 1u : 0u, uart.IRQ.IsSet ? 1u : 0u, $"LIN state {expected} IRQ");
                Equal(interrupt ? irqMask : 0, bus.ReadDoubleWord(NvicSetPending) & irqMask, $"LIN state {expected} NVIC pending");
            }

            void Acknowledge(uint expected)
            {
                bus.WriteByte(lineStatus + 1, 0xf0);
                bus.WriteDoubleWord(NvicClearPending, irqMask);
                CheckState(expected, false);
            }
        }

        private static void CheckLinSlaveHeader(IMachine machine, IBusController bus)
        {
            const ulong address = FirstInstance, clock = IPCBase + 4 * 27;
            const ulong lineStatus = 8, identifier = 0x34, bitTime = 50_000;
            const uint headerReceived = 1, rxFlag = 4, headerInterrupts = 0x801;
            const uint badParity = 0x200, badDelimiter = 0x400, badSync = 0x800, irqMask = 1u << 31;
            var uart = (YuntuLINFlexD)machine["sysbus.linFlexD0"];
            var gpioA = (YuntuGPIO)machine["sysbus.gpioa"];
            var route = Instances[0].Routes[0];
            gpioA.OnGPIO(2, true);
            bus.WriteDoubleWord(route.RxMux, route.Function);
            bus.WriteDoubleWord(clock, ClockEnable);
            bus.WriteDoubleWord(address + LineControl, 0x4081);
            bus.WriteDoubleWord(address + IntegerBaud, 375);
            bus.WriteDoubleWord(address + InterruptEnable, headerInterrupts | rxFlag);
            bus.WriteDoubleWord(address + LineControl, 0x4080);

            gpioA.OnGPIO(2, false);
            RunFor(11 * bitTime - 1);
            Equal(3, State(), "11-bit setting keeps an undersized pulse in Break");
            gpioA.OnGPIO(2, true);
            Equal(2, State(), "undersized break returns to Idle without HRF");
            Equal(0, bus.ReadDoubleWord(address + LinErrorStatus), "undersized break is ignored");

            EnterSync();
            DriveLinReceiveSymbol(gpioA, 0x54, bitTime);
            Equal(badSync, bus.ReadDoubleWord(address + LinErrorStatus), "malformed sync latches SFEF");
            Equal(1, uart.IRQ.IsSet ? 1u : 0u, "HEIE routes SFEF to the IRQ");
            Equal(2, State(), "malformed sync returns the slave to Idle");
            bus.WriteDoubleWord(address + LinErrorStatus, badSync);

            EnterSync();
            DriveLinReceiveSymbol(gpioA, 0x55, bitTime);
            Equal(6, State(), "valid sync enters Identifier");
            DriveLinReceiveSymbol(gpioA, 0xd2, bitTime);
            Equal(badParity, bus.ReadDoubleWord(address + LinErrorStatus), "malformed PID latches IDPEF");
            Equal(2, State(), "IOPE returns the slave to Idle after invalid PID parity");
            Equal(0, bus.ReadDoubleWord(address + lineStatus) & headerReceived, "invalid PID does not latch HRF with IOPE");
            bus.WriteDoubleWord(address + LinErrorStatus, badParity);

            gpioA.OnGPIO(2, false);
            RunFor(11 * bitTime);
            Equal(4, State(), "11th dominant bit qualifies the break");
            gpioA.OnGPIO(2, true);
            RunFor(bitTime / 2);
            gpioA.OnGPIO(2, false);
            Equal(badDelimiter, bus.ReadDoubleWord(address + LinErrorStatus), "short recessive delimiter latches SDEF");
            Equal(1, uart.IRQ.IsSet ? 1u : 0u, "HEIE routes SDEF to the IRQ");
            gpioA.OnGPIO(2, true);
            bus.WriteDoubleWord(address + LinErrorStatus, badDelimiter);
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "W1C header errors release IRQ");
            bus.WriteDoubleWord(NvicClearPending, irqMask);

            bus.WriteDoubleWord(address + LineControl, 0x4089);
            bus.WriteDoubleWord(address + LineControl, 0x4088);
            EnterSync(breakBits: 10);
            DriveLinReceiveSymbol(gpioA, 0x55, bitTime);
            DriveLinReceiveSymbol(gpioA, 0x92, bitTime, beforeStopSample: () =>
            {
                Equal(0, bus.ReadDoubleWord(address + lineStatus) & headerReceived, "HRF awaits the PID stop sample");
                Equal(0, uart.IRQ.IsSet ? 1u : 0u, "header IRQ remains low during PID reception");
            });
            Equal(7, State(), "valid PID with BF enables software header selection");
            Equal(0x12, bus.ReadByte(address + identifier), "BIDR contains the identifier without parity");
            Equal(headerReceived, bus.ReadDoubleWord(address + lineStatus) & headerReceived, "bypassed filter latches HRF");
            Equal(irqMask, bus.ReadDoubleWord(NvicSetPending) & irqMask, "slave header IRQ reaches the NVIC");
            bus.WriteByte(address + lineStatus, (byte)headerReceived);
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "W1C HRF clears the header interrupt");
            DriveLinReceiveSymbol(gpioA, 0x57, bitTime);
            Equal(rxFlag, bus.ReadDoubleWord(address + lineStatus) & (headerReceived | rxFlag), "slave response latches DRF");
            Equal(0x57, bus.ReadByte(address + TxData), "slave response uses the LIN data buffer");

            const byte idleOnBitError = 1 << 6, idleOnParityError = 1 << 5;
            bus.WriteDoubleWord(address + LineControl, 0x4081);
            bus.WriteByte(address + BidirectionalControl + 1, idleOnBitError);
            bus.WriteDoubleWord(address + LineControl, 0x4080);
            EnterSync();
            DriveLinReceiveSymbol(gpioA, 0x55, bitTime);
            DriveLinReceiveSymbol(gpioA, 0xd2, bitTime);
            Equal(7, State(), "IOPE clear leaves the slave in HeaderComplete after a parity error");
            Equal(badParity, bus.ReadDoubleWord(address + LinErrorStatus), "IDPEF still latches with IOPE clear");
            Equal(headerReceived, bus.ReadDoubleWord(address + lineStatus) & headerReceived, "filter bypass signals HRF with IOPE clear");
            bus.WriteDoubleWord(address + LinErrorStatus, badParity);
            Equal(1, uart.IRQ.IsSet ? 1u : 0u, "HRF keeps the shared IRQ asserted after acknowledging IDPEF");
            bus.WriteByte(address + lineStatus, (byte)headerReceived);
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "acknowledging HRF releases the shared IRQ");
            DriveLinReceiveSymbol(gpioA, 0x58, bitTime);
            Equal(rxFlag, bus.ReadDoubleWord(address + lineStatus) & rxFlag, "the response completes with IOPE clear");
            Equal(0x58, bus.ReadByte(address + TxData), "the slave stores the response after a parity error with IOPE clear");

            bus.WriteDoubleWord(address + LineControl, 0x4001);
            bus.WriteByte(address + BidirectionalControl + 1, idleOnBitError | idleOnParityError);
            bus.WriteDoubleWord(address + LineControl, 0x4000);
            EnterSync();
            DriveLinReceiveSymbol(gpioA, 0x55, bitTime);
            DriveLinReceiveSymbol(gpioA, 0x92, bitTime);
            Equal(2, State(), "with BF clear and no active filters, the header is ignored");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "ignored header does not raise IRQ");

            bus.WriteDoubleWord(route.RxMux, 0);
            bus.WriteDoubleWord(clock, ClockEnable | SoftwareReset);
            bus.WriteDoubleWord(clock, 0);
            bus.WriteDoubleWord(NvicClearPending, irqMask);

            uint State() => (bus.ReadDoubleWord(address + lineStatus) >> 12) & 0xf;

            void EnterSync(uint breakBits = 11)
            {
                gpioA.OnGPIO(2, false);
                RunFor(breakBits * bitTime);
                Equal(4, State(), "configured break length enters Delimiter");
                gpioA.OnGPIO(2, true);
                RunFor(bitTime - 1);
                Equal(4, State(), "slave requires a complete recessive delimiter bit");
                RunFor(1);
                Equal(5, State(), "complete break delimiter enters Sync");
            }
        }

        private static void CheckLinSlaveResponse(IMachine machine, IBusController bus)
        {
            const ulong address = FirstInstance, clock = IPCBase + 4 * 27;
            const ulong lineStatus = 8, checksum = 0x2c, identifier = 0x34, bitTime = 50_000;
            const uint irqMask = 1u << 31;
            var uart = (YuntuLINFlexD)machine["sysbus.linFlexD0"];
            var gpioA = (YuntuGPIO)machine["sysbus.gpioa"];
            var route = Instances[0].Routes[0];
            gpioA.OnGPIO(2, true);
            bus.WriteDoubleWord(route.RxMux, route.Function);
            bus.WriteDoubleWord(route.TxMux, route.Function);
            bus.WriteDoubleWord(clock, ClockEnable);
            bus.WriteDoubleWord(address + LineControl, 0x81);
            bus.WriteDoubleWord(address + IntegerBaud, 375);
            bus.WriteDoubleWord(address + InterruptEnable, 3);
            bus.WriteDoubleWord(address + LineControl, 0x80);
            bus.WriteDoubleWord(address + BidirectionalControl, 0x6400);
            Equal(0x6000, bus.ReadDoubleWord(address + BidirectionalControl), "slave rejects DTRQ before receiving a header");

            ReceiveHeader(atStopSample: () =>
            {
                Equal(0x7001, bus.ReadDoubleWord(address + lineStatus) & 0xf001, "HRF becomes visible during the PID stop bit");
                bus.WriteDoubleWord(address + TxData, 0xcdab);
                bus.WriteDoubleWord(address + identifier, 0x600);
                bus.WriteDoubleWord(address + BidirectionalControl, 0x6600);
                Equal(0x6400, bus.ReadDoubleWord(address + BidirectionalControl), "new DTRQ takes precedence over simultaneous ABRQ");
                Equal(7, (bus.ReadDoubleWord(address + lineStatus) >> 12) & 0xf, "slave remains in HeaderComplete through the PID stop bit");
                Equal(1, gpioA.IsDrivingHigh(3) ? 1u : 0u, "slave TX remains recessive until the PID stop bit ends");
                bus.WriteByte(address + lineStatus, 1);
                Equal(0, uart.IRQ.IsSet ? 1u : 0u, "HRF W1C removes IRQ without canceling the accepted DTRQ");
                bus.WriteDoubleWord(NvicClearPending, irqMask);
            });
            CheckLinSymbol(bus, gpioA, 8, 0xab, bitTime);
            CheckLinSymbol(bus, gpioA, 8, 0xcd, bitTime);
            CheckLinSymbol(bus, gpioA, 9, 0xf3, bitTime);
            Equal(0xf3, bus.ReadDoubleWord(address + checksum), "slave checksum includes the received PID and the two programmed bytes");
            Equal(0x2002, bus.ReadDoubleWord(address + lineStatus) & 0xf003, "last checksum bit enters Idle and latches DTF");
            Equal(0x6000, bus.ReadDoubleWord(address + BidirectionalControl), "last checksum bit clears DTRQ");
            Equal(1, uart.IRQ.IsSet ? 1u : 0u, "DTIE signals the slave response completion");
            Equal(irqMask, bus.ReadDoubleWord(NvicSetPending) & irqMask, "slave response reaches the NVIC");
            bus.WriteByte(address + lineStatus, (byte)TxFlag);
            bus.WriteDoubleWord(NvicClearPending, irqMask);

            ReceiveHeader();
            bus.WriteDoubleWord(address + BidirectionalControl, 0x6400);
            RunFor(bitTime / 4);
            bus.WriteDoubleWord(address + BidirectionalControl, 0x6600);
            RunFor(3 * bitTime / 4 - 1);
            Equal(0x6600, bus.ReadDoubleWord(address + BidirectionalControl), "slave ABRQ stays pending until the current bit ends");
            RunFor(1);
            Equal(0x6000, bus.ReadDoubleWord(address + BidirectionalControl), "slave abort clears DTRQ and ABRQ");
            Equal(0x2000, bus.ReadDoubleWord(address + lineStatus) & 0xf003, "slave abort clears HRF and leaves DTF clear");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "slave abort deasserts the uncleared HRF interrupt");

            ReceiveHeader();
            bus.WriteByte(address + lineStatus, 1);
            bus.WriteDoubleWord(address + BidirectionalControl, 0x6400);
            Equal(0x6000, bus.ReadDoubleWord(address + BidirectionalControl), "clearing HRF before DTRQ rejects the transmit request");
            Equal(1, gpioA.IsDrivingHigh(3) ? 1u : 0u, "rejected DTRQ leaves TX recessive");

            bus.WriteDoubleWord(route.RxMux, 0);
            bus.WriteDoubleWord(route.TxMux, 0);
            bus.WriteDoubleWord(clock, ClockEnable | SoftwareReset);
            bus.WriteDoubleWord(clock, 0);
            bus.WriteDoubleWord(NvicClearPending, irqMask);

            void ReceiveHeader(Action atStopSample = null)
                => DriveLinHeader(gpioA, 0x92, bitTime, atStopSample);
        }

        private static void CheckLinSlaveFilters(IMachine machine, IBusController bus)
        {
            const ulong address = FirstInstance, clock = IPCBase + 4 * 27;
            const ulong lineStatus = 8, identifier = 0x34, checksum = 0x2c, bitTime = 50_000;
            const ulong filterEnable = 0x40, filterMatch = 0x44, filterMode = 0x48, firstFilter = 0x4c;
            const uint irqMask = 1u << 31;
            var uart = (YuntuLINFlexD)machine["sysbus.linFlexD0"];
            var gpioA = (YuntuGPIO)machine["sysbus.gpioa"];
            var route = Instances[0].Routes[0];
            gpioA.OnGPIO(2, true);
            bus.WriteDoubleWord(route.RxMux, route.Function);
            bus.WriteDoubleWord(route.TxMux, route.Function);
            bus.WriteDoubleWord(clock, ClockEnable);
            bus.WriteDoubleWord(address + LineControl, 1);
            bus.WriteDoubleWord(address + IntegerBaud, 375);
            bus.WriteDoubleWord(address + InterruptEnable, 7);
            bus.WriteWord(address + filterEnable, 0x2e);
            bus.WriteDoubleWord(address + filterMode, 0xffffff06);
            bus.WriteDoubleWord(address + firstFilter, 0x212);
            bus.WriteWord(address + firstFilter + 4, 0x512);
            bus.WriteDoubleWord(address + firstFilter + 8, 0x234);
            bus.WriteByte(address + firstFilter + 12, 0x3c);
            bus.WriteDoubleWord(address + firstFilter + 16, 0x3a);
            bus.WriteDoubleWord(address + firstFilter + 20, 0x3a);
            bus.WriteDoubleWord(address + LineControl, 0);
            bus.WriteDoubleWord(address + filterEnable, 0);
            bus.WriteDoubleWord(address + filterMode, 0);
            bus.WriteWord(address + firstFilter + 4, 0xffff);
            Equal(0x2e, bus.ReadDoubleWord(address + filterEnable), "Normal mode protects FACT bits");
            Equal(6, bus.ReadDoubleWord(address + filterMode), "Normal mode protects IFM bits, with reserved bits clear");
            Equal(0x512, bus.ReadDoubleWord(address + firstFilter + 4), "Normal mode protects IFCR");

            DriveLinHeader(gpioA, 0xba, bitTime);
            Equal(0, bus.ReadDoubleWord(address + filterMatch), "odd FACT bit does not activate a masked pair");
            Equal(0x2000, bus.ReadDoubleWord(address + lineStatus) & 0xf007, "non-matching header is discarded with bypass disabled");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "rejected header has no IRQ");

            DriveLinHeader(gpioA, 0x92, bitTime);
            Equal(2, bus.ReadDoubleWord(address + filterMatch), "odd list filter 1 matches while filter 0 is disabled");
            bus.WriteByte(address + filterMatch, 13);
            Equal(2, bus.ReadDoubleWord(address + filterMatch), "IFMI is read-only");
            Equal(0x512, bus.ReadDoubleWord(address + identifier), "RX filter supplies classic checksum, direction and two-byte length");
            Equal(0x7000, bus.ReadDoubleWord(address + lineStatus) & 0xf007, "RX filter match waits for payload without HRF");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "RX filter does not raise a header IRQ");
            DriveLinReceiveSymbol(gpioA, 0x10, bitTime);
            DriveLinReceiveSymbol(gpioA, 0x20, bitTime);
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "RX filter waits for the configured checksum");
            DriveLinReceiveSymbol(gpioA, 0xcf, bitTime);
            Equal(0x2010, bus.ReadWord(address + TxData), "filtered RX frame deposits both bytes");
            Equal(4, bus.ReadDoubleWord(address + lineStatus) & 7, "filtered RX frame latches DRF only");
            Equal(irqMask, bus.ReadDoubleWord(NvicSetPending) & irqMask, "filtered RX assertion reaches NVIC");
            bus.WriteWord(address + lineStatus, 0x304);
            bus.WriteDoubleWord(NvicClearPending, irqMask);

            DriveLinHeader(gpioA, 0xf5, bitTime);
            Equal(3, bus.ReadDoubleWord(address + filterMatch), "masked filter 2 accepts ID 0x35 using mask 0x3c");
            Equal(0x235, bus.ReadDoubleWord(address + identifier), "masked TX filter preserves the wire ID and supplies its configuration");
            Equal(1, bus.ReadDoubleWord(address + lineStatus) & 7, "TX match latches HRF");
            Equal(irqMask, bus.ReadDoubleWord(NvicSetPending) & irqMask, "TX filter header assertion reaches NVIC");
            bus.WriteByte(address + TxData, 0x2a);
            bus.WriteByte(address + BidirectionalControl + 1, 0x64);
            bus.WriteByte(address + lineStatus, 1);
            bus.WriteDoubleWord(NvicClearPending, irqMask);
            CheckLinSymbol(bus, gpioA, 8, 0x2a, bitTime);
            CheckLinSymbol(bus, gpioA, 9, 0xdf, bitTime);
            Equal(0xdf, bus.ReadDoubleWord(address + checksum), "masked TX checksum uses the wire's complete protected ID");
            Equal(TxFlag, bus.ReadDoubleWord(address + lineStatus) & 7, "filtered TX frame latches DTF only");

            bus.WriteDoubleWord(address + LineControl, 0x81);
            bus.WriteDoubleWord(address + identifier, 0);
            bus.WriteDoubleWord(address + LineControl, 0x80);
            DriveLinHeader(gpioA, 0xba, bitTime);
            Equal(0, bus.ReadDoubleWord(address + filterMatch), "unmatched BF header publishes a zero match index");
            Equal(0x7001, bus.ReadDoubleWord(address + lineStatus) & 0xf007, "BF lets software handle unmatched headers with filters active");
            Equal(1, uart.IRQ.IsSet ? 1u : 0u, "unmatched BF header raises HRF IRQ");

            bus.WriteDoubleWord(route.RxMux, 0);
            bus.WriteDoubleWord(route.TxMux, 0);
            bus.WriteDoubleWord(clock, ClockEnable | SoftwareReset);
            bus.WriteDoubleWord(clock, 0);
            bus.WriteDoubleWord(NvicClearPending, irqMask);
        }

        private static void CheckLinMasterDMA(IMachine machine, IBusController bus)
        {
            const ulong address = FirstInstance, clock = IPCBase + 4 * 27, bitTime = 50_000;
            const ulong lineStatus = address + 8, linControl2 = address + BidirectionalControl;
            const ulong dmaClock = IPCBase + 4 * 8, dmaBase = 0x40008000, rxDescriptor = dmaBase + 0x400;
            const ulong txDescriptor = rxDescriptor + 0x20, requestEnable = dmaBase + 0x18, done = dmaBase + 0x24;
            const uint rx = 1, tx = 2, received = 4, checksumError = 1u << 12, discard = 1u << 11;
            const uint publishWords = 0x20000540, discardWords = 0x20000550, receiveWords = 0x20000560;
            const uint discardDescriptor = 0x20000580, receiveDescriptor = 0x200005a0, lastDescriptor = 0x200005c0;
            const uint destination = 0x20000600;
            var gpioA = (YuntuGPIO)machine["sysbus.gpioa"];
            var route = Instances[0].Routes[0];
            gpioA.OnGPIO(2, true);
            bus.WriteDoubleWord(clock, ClockEnable);
            bus.WriteDoubleWord(dmaClock, ClockEnable);
            bus.WriteDoubleWord(route.RxMux, route.Function);
            bus.WriteDoubleWord(route.TxMux, route.Function);
            bus.WriteDoubleWord(address + LineControl, 0x311);
            bus.WriteDoubleWord(address + IntegerBaud, 375);
            bus.WriteDoubleWord(address + LineControl, 0x310);

            bus.WriteDoubleWord(publishWords, 0x6000);
            bus.WriteDoubleWord(publishWords + 4, 0x712); // Publisher, classic checksum, two bytes, ID 0x12.
            bus.WriteDoubleWord(publishWords + 8, 0x2211);
            bus.WriteDoubleWord(discardWords, 0x6000 | discard);
            bus.WriteDoubleWord(discardWords + 4, 0x512); // Subscriber ID, but discard its response.
            bus.WriteDoubleWord(receiveWords, 0x6000);
            bus.WriteDoubleWord(receiveWords + 4, 0x512);
            ConfigureTransmit(txDescriptor, publishWords, 12, discardDescriptor);
            ConfigureTransmit(discardDescriptor, discardWords, 8, receiveDescriptor);
            ConfigureTransmit(receiveDescriptor, receiveWords, 8, lastDescriptor);
            ConfigureTransmit(lastDescriptor, publishWords, 12);
            ConfigureDescriptor(rxDescriptor, (uint)(address + 0x34), destination, 8);
            bus.WriteByte(address + TxDmaEnable, 2);
            bus.WriteDoubleWord(requestEnable, tx);
            bus.WriteByte(address + RxDmaEnable, 1);
            Equal(0, bus.ReadDoubleWord(DmaRequests) & tx, "a LIN master uses only DMA enable bit zero");
            bus.WriteByte(address + RxDmaEnable, 0);
            bus.WriteByte(address + TxDmaEnable, 1);
            Equal(0x2000, bus.ReadDoubleWord(lineStatus) & 0xf000, "master DMA waits until both directions are enabled");
            bus.WriteByte(address + RxDmaEnable, 1);
            CheckHeader();
            CheckPublisherData();

            Equal(discard, bus.ReadDoubleWord(linControl2) & discard, "DMA writes DDRQ before replacing the previous publisher BIDR");
            CheckHeader();
            CheckHeader();
            Equal(0x7000, bus.ReadDoubleWord(lineStatus) & 0xf000, "the subscriber header waits for the response");
            Equal(0, bus.ReadDoubleWord(DmaRequests) & (rx | tx), "the next TX descriptor is held and RX waits for data");
            ReceiveResponse(0xcf);
            Equal(rx, bus.ReadDoubleWord(DmaRequests) & (rx | tx), "valid response requests RX before permitting the next header");
            Equal(received, bus.ReadDoubleWord(lineStatus) & received, "DRF waits for DMA acknowledgement");
            bus.WriteDoubleWord(requestEnable, rx | tx);
            Equal(0x512, bus.ReadDoubleWord(destination), "master RX DMA includes BIDR");
            Equal(0x2010, bus.ReadWord(destination + 4), "master RX DMA copies both response bytes to SRAM");
            Equal(0, bus.ReadDoubleWord(lineStatus) & received, "RX completion clears DRF");
            CheckHeader();
            CheckPublisherData();
            Equal(rx | tx, bus.ReadDoubleWord(done) & (rx | tx), "the transmit chain and receive descriptor finish");

            bus.WriteWord(lineStatus, 0x304);
            ConfigureTransmit(txDescriptor, receiveWords, 8);
            bus.WriteDoubleWord(requestEnable, tx);
            CheckHeader();
            ReceiveResponse(0xce);
            Equal(checksumError, bus.ReadDoubleWord(address + LinErrorStatus) & checksumError, "bad response reports a LIN checksum error");
            Equal(0, bus.ReadDoubleWord(DmaRequests) & (rx | tx), "no RX DMA for a corrupt response and TX waits for software recovery");
            ConfigureTransmit(txDescriptor, publishWords, 12);
            bus.WriteDoubleWord(requestEnable, tx);
            Equal(0x2000, bus.ReadDoubleWord(lineStatus) & 0xf000, "a pending failed exchange holds the next header");
            bus.WriteDoubleWord(address + LinErrorStatus, checksumError);
            bus.WriteByte(address + RxDmaEnable, 0);
            Equal(0x2000, bus.ReadDoubleWord(lineStatus) & 0xf000, "the master stays idle while RX DMA is disabled");
            bus.WriteByte(address + RxDmaEnable, 1);
            CheckHeader();
            CheckPublisherData();

            bus.WriteDoubleWord(route.RxMux, 0);
            bus.WriteDoubleWord(route.TxMux, 0);
            bus.WriteDoubleWord(clock, ClockEnable | SoftwareReset);
            bus.WriteDoubleWord(clock, 0);
            bus.WriteDoubleWord(done, rx | tx);
            bus.WriteDoubleWord(dmaClock, 0);

            void CheckHeader()
            {
                Equal(0x3000, bus.ReadDoubleWord(lineStatus) & 0xf000, "the DMA descriptor starts the break");
                Equal(0, gpioA.IsDrivingHigh(3) ? 1u : 0u, "master DMA starts a dominant break");
                RunFor(13 * bitTime);
                Equal(0x4000, bus.ReadDoubleWord(lineStatus) & 0xf000, "delimiter follows the break");
                RunFor(bitTime);
                CheckLinSymbol(bus, gpioA, 5, 0x55, bitTime);
                CheckLinSymbol(bus, gpioA, 6, 0x92, bitTime);
            }

            void CheckPublisherData()
            {
                CheckLinSymbol(bus, gpioA, 8, 0x11, bitTime);
                CheckLinSymbol(bus, gpioA, 8, 0x22, bitTime);
                CheckLinSymbol(bus, gpioA, 9, 0xcc, bitTime);
                Equal(0, bus.ReadDoubleWord(lineStatus) & TxFlag, "DMA acknowledges the published frame");
            }

            void ReceiveResponse(byte checksum)
            {
                DriveLinReceiveSymbol(gpioA, 0x10, bitTime);
                DriveLinReceiveSymbol(gpioA, 0x20, bitTime);
                Equal(0, bus.ReadDoubleWord(DmaRequests) & (rx | tx), "DMA waits for checksum validation");
                DriveLinReceiveSymbol(gpioA, checksum, bitTime);
            }

            void ConfigureTransmit(ulong descriptor, uint source, uint bytes, uint next = 0)
                => ConfigureDescriptor(descriptor, source, (uint)linControl2, bytes, next);

            void ConfigureDescriptor(ulong descriptor, uint source, uint target, uint bytes, uint next = 0)
            {
                bus.WriteDoubleWord(descriptor, source);
                bus.WriteDoubleWord(descriptor + 4, 0x02020004);
                bus.WriteDoubleWord(descriptor + 8, bytes);
                bus.WriteDoubleWord(descriptor + 0xc, 0);
                bus.WriteDoubleWord(descriptor + 0x10, target);
                bus.WriteDoubleWord(descriptor + 0x14, 0x10004);
                bus.WriteDoubleWord(descriptor + 0x18, next);
                bus.WriteDoubleWord(descriptor + 0x1c, 0x10000u | (next == 0 ? 8u : 0x40u));
            }
        }

        private static void CheckLinSlaveReceiveDMA(IMachine machine, IBusController bus)
        {
            const ulong address = FirstInstance, clock = IPCBase + 4 * 27, bitTime = 50_000;
            const ulong lineStatus = address + 8, identifier = address + 0x34, receiveEnable = address + RxDmaEnable;
            const ulong dmaClock = IPCBase + 4 * 8, dmaBase = 0x40008000, descriptor = dmaBase + 0x400;
            const ulong requestEnable = dmaBase + 0x18, start = dmaBase + 0x20, done = dmaBase + 0x24;
            const uint receiveComplete = 4, checksumError = 1u << 12, destination = 0x20000500;
            const uint filter = 1u << 1, unrelatedFilter = 1, source = 2, channel = 1;
            var gpioA = (YuntuGPIO)machine["sysbus.gpioa"];
            var route = Instances[0].Routes[0];
            gpioA.OnGPIO(2, true);
            bus.WriteDoubleWord(clock, ClockEnable);
            bus.WriteDoubleWord(dmaClock, ClockEnable);
            bus.WriteDoubleWord(route.RxMux, route.Function);
            bus.WriteByte(DmaMux, (byte)source);
            bus.WriteDoubleWord(address + LineControl, 1);
            bus.WriteDoubleWord(address + IntegerBaud, 375);
            bus.WriteDoubleWord(address + 0x40, filter);
            bus.WriteDoubleWord(address + 0x50, 0x512); // IFCR1, ID 0x12, two bytes, classic checksum.
            bus.WriteDoubleWord(address + LineControl, 0);

            bus.WriteWord(receiveEnable, (ushort)unrelatedFilter);
            ReceiveFrame(0xcf);
            Equal(receiveComplete, bus.ReadDoubleWord(lineStatus) & receiveComplete, "a filter without DMA still receives the frame");
            Equal(0, bus.ReadDoubleWord(DmaRequests) & channel, "DMARXE is indexed by the matching filter");
            bus.WriteWord(lineStatus, 0x304);

            bus.WriteWord(receiveEnable, (ushort)filter);
            ReceiveFrame(0xce);
            Equal(checksumError, bus.ReadDoubleWord(address + LinErrorStatus) & checksumError, "a corrupt frame sets CEF");
            Equal(0, bus.ReadDoubleWord(DmaRequests) & channel, "a corrupt frame does not request DMA");
            bus.WriteDoubleWord(address + LinErrorStatus, checksumError);
            bus.WriteWord(lineStatus, 0x304);

            ReceiveFrame(0xcf);
            Equal(channel, bus.ReadDoubleWord(DmaRequests) & channel, "a valid filtered response requests DMA after the checksum");
            bus.WriteDoubleWord(clock, 0);
            Equal(0, bus.ReadDoubleWord(DmaRequests) & channel, "gating LINFlexD lowers the request");
            bus.WriteDoubleWord(clock, ClockEnable);
            Equal(channel, bus.ReadDoubleWord(DmaRequests) & channel, "reopening the gate exposes the pending frame again");

            ConfigureTransfer(1);
            bus.WriteDoubleWord(start, channel);
            Equal(receiveComplete, bus.ReadDoubleWord(lineStatus) & receiveComplete, "a software DMA start does not acknowledge LIN");
            bus.WriteDoubleWord(destination, 0);
            bus.WriteDoubleWord(destination + 4, 0);
            ConfigureTransfer(2, busWait: 0x30);
            bus.WriteDoubleWord(requestEnable, channel);
            Equal(receiveComplete, bus.ReadDoubleWord(lineStatus) & receiveComplete, "DRF stays set while the DMA transfer is active");
            RunFor(1_000);
            Equal(channel, bus.ReadDoubleWord(done) & channel, "the hardware request services both minor loops");
            Equal(0x512, bus.ReadDoubleWord(destination), "DMA reads the received identifier before the data");
            Equal(0x2010, bus.ReadWord(destination + 4), "DMA copies the response from the receive registers to SRAM");
            Equal(0, bus.ReadDoubleWord(lineStatus) & receiveComplete, "the DMA major completion acknowledges DRF");
            Equal(0, bus.ReadDoubleWord(DmaRequests) & channel, "acknowledging the frame lowers the request");

            bus.WriteDoubleWord(route.RxMux, 0);
            bus.WriteDoubleWord(clock, ClockEnable | SoftwareReset);
            bus.WriteDoubleWord(clock, 0);
            bus.WriteDoubleWord(done, channel);
            bus.WriteDoubleWord(dmaClock, 0);

            void ReceiveFrame(byte checksum)
            {
                DriveLinHeader(gpioA, 0x92, bitTime);
                DriveLinReceiveSymbol(gpioA, 0x10, bitTime);
                DriveLinReceiveSymbol(gpioA, 0x20, bitTime);
                Equal(0, bus.ReadDoubleWord(DmaRequests) & channel, "the data alone does not request DMA before the checksum");
                DriveLinReceiveSymbol(gpioA, checksum, bitTime);
            }

            void ConfigureTransfer(uint iterations, uint busWait = 0)
            {
                bus.WriteDoubleWord(descriptor, (uint)identifier);
                bus.WriteDoubleWord(descriptor + 4, 0x02020004);
                bus.WriteDoubleWord(descriptor + 8, 4);
                bus.WriteDoubleWord(descriptor + 0x10, destination);
                bus.WriteDoubleWord(descriptor + 0x14, (iterations << 16) | 4);
                bus.WriteDoubleWord(descriptor + 0x1c, (iterations << 16) | busWait | 8);
            }
        }

        private static void CheckLinSlaveTransmitDMA(IMachine machine, IBusController bus)
        {
            const ulong address = FirstInstance, clock = IPCBase + 4 * 27, bitTime = 50_000;
            const ulong lineStatus = address + 8, requests = address + BidirectionalControl, transmitEnable = address + TxDmaEnable;
            const ulong dmaClock = IPCBase + 4 * 8, dmaBase = 0x40008000, descriptor = dmaBase + 0x420;
            const ulong requestEnable = dmaBase + 0x18, done = dmaBase + 0x24;
            const uint dataRequest = 1u << 10, filter = 1u << 2, unrelatedFilter = 1, channel = 1u << 1;
            const uint source = 0x20000510;
            var gpioA = (YuntuGPIO)machine["sysbus.gpioa"];
            var route = Instances[0].Routes[0];
            gpioA.OnGPIO(2, true);
            bus.WriteDoubleWord(clock, ClockEnable);
            bus.WriteDoubleWord(dmaClock, ClockEnable);
            bus.WriteDoubleWord(route.RxMux, route.Function);
            bus.WriteDoubleWord(route.TxMux, route.Function);
            bus.WriteDoubleWord(address + LineControl, 1);
            bus.WriteDoubleWord(address + IntegerBaud, 375);
            bus.WriteDoubleWord(address + 0x40, filter);
            bus.WriteDoubleWord(address + 0x54, 0x712); // IFCR2, ID 0x12, two bytes, classic checksum, publisher.
            bus.WriteDoubleWord(address + LineControl, 0);
            bus.WriteDoubleWord(source, 0x3412);

            for(var frame = 0; frame < 2; frame++)
            {
                bus.WriteWord(transmitEnable, (ushort)unrelatedFilter);
                bus.WriteDoubleWord(descriptor, source);
                bus.WriteDoubleWord(descriptor + 4, 0x02020000);
                bus.WriteDoubleWord(descriptor + 8, 4);
                bus.WriteDoubleWord(descriptor + 0x10, (uint)(address + TxData));
                bus.WriteDoubleWord(descriptor + 0x14, 1u << 16);
                bus.WriteDoubleWord(descriptor + 0x1c, (1u << 16) | 8u);
                bus.WriteDoubleWord(requestEnable, channel);
                Equal(0, bus.ReadDoubleWord(done) & channel, "slave TX waits for a matching header");

                DriveLinHeader(gpioA, 0x92, bitTime, atStopSample: () =>
                {
                    Equal(0, bus.ReadDoubleWord(done) & channel, "the wrong DMATXE filter never serves the header");
                    bus.WriteWord(transmitEnable, (ushort)filter);
                    Equal(channel, bus.ReadDoubleWord(done) & channel, "the matching filter fetches a response from SRAM");
                    Equal(0x3412, bus.ReadWord(address + TxData), "DMA fills the response before requesting DTRQ");
                    Equal(dataRequest, bus.ReadDoubleWord(requests) & dataRequest, "DMA automatically requests DTRQ");
                    Equal(1, gpioA.IsDrivingHigh(3) ? 1u : 0u, "TX stays recessive until the PID stop bit ends");
                });
                if(frame != 0)
                {
                    bus.WriteWord(transmitEnable, 0);
                }
                CheckLinSymbol(bus, gpioA, 8, 0x12, bitTime);
                CheckLinSymbol(bus, gpioA, 8, 0x34, bitTime);
                CheckLinSymbol(bus, gpioA, 9, 0xb9, bitTime);
                Equal(frame == 0 ? 0u : TxFlag, bus.ReadDoubleWord(lineStatus) & (0x1 | TxFlag),
                    "the DMA interface acknowledges DTF only while its channel is enabled");
                bus.WriteByte(lineStatus, (byte)TxFlag);
                bus.WriteDoubleWord(done, channel);
            }

            bus.WriteDoubleWord(route.RxMux, 0);
            bus.WriteDoubleWord(route.TxMux, 0);
            bus.WriteDoubleWord(clock, ClockEnable | SoftwareReset);
            bus.WriteDoubleWord(clock, 0);
            bus.WriteDoubleWord(dmaClock, 0);
        }

        private static void DriveLinHeader(YuntuGPIO gpio, byte pid, ulong bitTime, Action atStopSample = null)
        {
            gpio.OnGPIO(2, false);
            RunFor(13 * bitTime);
            gpio.OnGPIO(2, true);
            RunFor(bitTime);
            DriveLinReceiveSymbol(gpio, 0x55, bitTime);
            DriveLinReceiveSymbol(gpio, pid, bitTime, atStopSample: atStopSample);
        }

        private static void CheckLinAutoSync(IMachine machine, IBusController bus)
        {
            const ulong address = FirstInstance, clock = IPCBase + 4 * 27, lineStatus = 8;
            const uint syncComplete = 1 << 19, badSync = 1 << 11, irqMask = 1u << 31;
            var uart = (YuntuLINFlexD)machine["sysbus.linFlexD0"];
            var gpioA = (YuntuGPIO)machine["sysbus.gpioa"];
            var route = Instances[0].Routes[0];
            gpioA.OnGPIO(2, true);
            bus.WriteDoubleWord(route.RxMux, route.Function);
            bus.WriteDoubleWord(clock, ClockEnable);
            bus.WriteDoubleWord(address + LineControl, 0x6081);
            bus.WriteDoubleWord(address + IntegerBaud, 375);
            bus.WriteDoubleWord(address + InterruptEnable, 0x805);
            bus.WriteDoubleWord(address + LineControl, 0x6080);

            CheckRate(bitTime: 55_125, integer: 413, fractional: 7, payload: 0xa6);
            CheckRate(bitTime: 45_125, integer: 338, fractional: 7, payload: 0x57);

            EnterSync(60_000);
            DriveLinReceiveSymbol(gpioA, 0x55, 60_000);
            Equal(badSync, bus.ReadDoubleWord(address + LinErrorStatus), "sync outside the nominal tolerance raises SFEF");
            Equal(0, bus.ReadDoubleWord(address + lineStatus) & syncComplete, "out-of-range sync never publishes a completion flag");
            Equal(375, bus.ReadDoubleWord(address + IntegerBaud), "failed autosync retains the programmed nominal divisor");
            Equal(1, uart.IRQ.IsSet ? 1u : 0u, "HEIE reports autosync timing failure");
            Equal(irqMask, bus.ReadDoubleWord(NvicSetPending) & irqMask, "autosync error IRQ reaches the NVIC");
            bus.WriteDoubleWord(address + LinErrorStatus, badSync);
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "SFEF acknowledgement deasserts the autosync error IRQ");

            bus.WriteDoubleWord(route.RxMux, 0);
            bus.WriteDoubleWord(clock, ClockEnable | SoftwareReset);
            bus.WriteDoubleWord(clock, 0);
            bus.WriteDoubleWord(NvicClearPending, irqMask);

            void EnterSync(ulong bitTime)
            {
                gpioA.OnGPIO(2, false);
                RunFor(13 * bitTime);
                gpioA.OnGPIO(2, true);
                RunFor(bitTime);
                Equal(5, (bus.ReadDoubleWord(address + lineStatus) >> 12) & 0xf, "autosync slave accepts break and delimiter at the master's rate");
            }

            void CheckRate(ulong bitTime, uint integer, uint fractional, byte payload)
            {
                EnterSync(bitTime);
                gpioA.OnGPIO(2, false);
                for(var bit = 0; bit < 8; bit++)
                {
                    RunFor(bitTime);
                    if(bit == 7)
                    {
                        Equal(0, bus.ReadDoubleWord(address + lineStatus) & syncComplete, "four falling edges leave autosync incomplete");
                    }
                    gpioA.OnGPIO(2, (bit & 1) == 0);
                }
                Equal(syncComplete, bus.ReadDoubleWord(address + lineStatus) & syncComplete, "fifth falling edge publishes AUTOSYNC_COMP");
                Equal(integer, bus.ReadDoubleWord(address + IntegerBaud), "measured mantissa");
                Equal(fractional, bus.ReadDoubleWord(address + FractionalBaud), "measured fractional divider");
                RunFor(bitTime);
                gpioA.OnGPIO(2, true);
                RunFor(bitTime);
                Equal(6, (bus.ReadDoubleWord(address + lineStatus) >> 12) & 0xf, "validated sync stop enters Identifier");
                DriveLinReceiveSymbol(gpioA, 0x92, bitTime);
                Equal(1, bus.ReadDoubleWord(address + lineStatus) & 7, "slave samples protected ID using the updated divisor");
                bus.WriteByte(address + lineStatus, 1);
                DriveLinReceiveSymbol(gpioA, payload, bitTime);
                Equal(4, bus.ReadDoubleWord(address + lineStatus) & 7, "slave receives payload at the synchronized rate");
                Equal(payload, bus.ReadByte(address + TxData), "payload through the selected RX pad");
                Equal(integer, bus.ReadDoubleWord(address + IntegerBaud), "measurement remains visible while AUTOSYNC_COMP is pending");
                bus.WriteDoubleWord(address + lineStatus, syncComplete | 0x304);
                Equal(375, bus.ReadDoubleWord(address + IntegerBaud), "clearing completion exposes the programmed nominal rate");
                bus.WriteDoubleWord(NvicClearPending, irqMask);
            }
        }

        private static void CheckLinTimeout(IMachine machine, IBusController bus)
        {
            const ulong address = FirstInstance, clock = IPCBase + 4 * 27, lineStatus = 8;
            const ulong timerStatus = 0x18, outputCompare = 0x1c, timeoutControl = 0x20, identifier = 0x34;
            const ulong bitTime = 50_000;
            const uint ocf = 1 << 14, irqMask = 1u << 31;
            var uart = (YuntuLINFlexD)machine["sysbus.linFlexD0"];
            var gpioA = (YuntuGPIO)machine["sysbus.gpioa"];
            var route = Instances[0].Routes[0];
            gpioA.OnGPIO(2, true);
            bus.WriteDoubleWord(route.RxMux, route.Function);
            bus.WriteDoubleWord(route.TxMux, route.Function);
            bus.WriteDoubleWord(clock, ClockEnable);
            bus.WriteDoubleWord(address + LineControl, 0x391);
            bus.WriteDoubleWord(address + IntegerBaud, 375);
            bus.WriteDoubleWord(address + InterruptEnable, ocf);
            bus.WriteDoubleWord(address + Control, BufferUart);
            bus.WriteDoubleWord(address + LineControl, 0x390);
            Equal(1, bus.ReadDoubleWord(address + Control) & 1, "the timeout configuration starts in UART mode");

            // The ME0 LINTCSR note requires MODE=1 during UART-to-LIN reconfiguration.
            bus.WriteWord(address + timerStatus, 0x600);
            bus.WriteDoubleWord(address + LineControl, 0x391);
            bus.WriteDoubleWord(address + Control, 0);
            Equal(0, bus.ReadDoubleWord(address + Control) & 1, "UART is deselected in Initialization mode");
            Equal(0x600, bus.ReadWord(address + timerStatus), "selecting LIN preserves programmable compare mode");
            bus.WriteWord(address + outputCompare, 0x0302);
            Equal(0x0302, bus.ReadWord(address + outputCompare), "the programmable mode accepts comparison values");
            bus.WriteWord(address + outputCompare, 0xffff);
            bus.WriteWord(address + timerStatus, 0x200);
            Equal(0xffff, bus.ReadWord(address + outputCompare), "the protective LINOCR value survives switching to automatic LIN timing");

            bus.WriteDoubleWord(address + timeoutControl, 0xc77);
            Equal(0xc1c, bus.ReadDoubleWord(address + timeoutControl), "master has fixed HTO and configurable RTO");
            bus.WriteDoubleWord(address + outputCompare, 0);
            Equal(0xffff, bus.ReadDoubleWord(address + outputCompare), "automatic mode protects LINOCR from software");
            bus.WriteDoubleWord(address + LineControl, 0x390);

            SendHeader(bidr: 0x412);
            Equal(0x24ff, bus.ReadDoubleWord(address + outputCompare), "OC2 latches RTO × (DFL + 2) at the final PID stop");
            Equal(0, bus.ReadDoubleWord(address + LinErrorStatus) & ocf, "the first LIN header does not latch an early OCF");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "the first LIN header leaves the timeout IRQ low");
            bus.WriteByte(address + timerStatus, 0xff);
            Equal(0x300, bus.ReadDoubleWord(address + timerStatus), "TOCE enabled and CNT read-only at response start");
            RunFor(12 * bitTime);
            Equal(0x30c, bus.ReadDoubleWord(address + timerStatus), "CNT advances in complete bit periods");
            bus.WriteDoubleWord(clock, 0);
            RunFor(40 * bitTime);
            Equal(0x30c, bus.ReadDoubleWord(address + timerStatus), "IPC clock gate holds the LIN timeout counter");
            Equal(0, bus.ReadDoubleWord(address + LinErrorStatus), "clock-gated timeout has not fired");
            bus.WriteDoubleWord(clock, ClockEnable);
            RunFor(24 * bitTime - 1);
            Equal(0x323, bus.ReadDoubleWord(address + timerStatus), "CNT remains one bit below OC2 immediately before its deadline");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "no IRQ before response timeout");
            RunFor(1);
            CheckTimeout(expectedState: 0x2000);
            Equal(0x224, bus.ReadDoubleWord(address + timerStatus), "counter freezes at OC2 with TOCE cleared");
            ClearTimeout();

            SendHeader(bidr: 0x12);
            Equal(0x3cff, bus.ReadDoubleWord(address + outputCompare), "next OC2 adds its duration to the retained count");
            DriveLinReceiveSymbol(gpioA, 0x11, bitTime);
            RunFor(14 * bitTime - 1);
            Equal(0x9100, bus.ReadDoubleWord(address + lineStatus) & 0xf104, "incomplete response reaches Checksum with DRBNE and no DRF");
            RunFor(1);
            CheckTimeout(expectedState: 0x2000);
            Equal(0x100, bus.ReadDoubleWord(address + lineStatus) & 0x104, "partial data is available after timing out without DRF");
            Equal(0x11, bus.ReadByte(address + TxData), "timeout preserves the received data byte");
            ClearTimeout();
            bus.WriteWord(address + lineStatus, 0x100);

            bus.WriteWord(address + timerStatus, 0);
            SendHeader(bidr: 0x12);
            RunFor(24 * bitTime);
            CheckTimeout(expectedState: 0x7000);
            ClearTimeout();
            DriveLinReceiveSymbol(gpioA, 0x11, bitTime);
            DriveLinReceiveSymbol(gpioA, 0x5c, bitTime);
            Equal(4, bus.ReadDoubleWord(address + lineStatus) & 4, "IOT clear permits a late valid response");
            bus.WriteWord(address + lineStatus, 0x304);
            bus.WriteWord(address + timerStatus, 0x200);
            SendHeader(bidr: 0x12);
            DriveLinReceiveSymbol(gpioA, 0x11, bitTime);
            DriveLinReceiveSymbol(gpioA, 0x5c, bitTime);
            RunFor(24 * bitTime);
            Equal(0, bus.ReadDoubleWord(address + LinErrorStatus), "a valid master response cancels its timeout");

            bus.WriteDoubleWord(address + LineControl, 0x81);
            bus.WriteDoubleWord(address + timeoutControl, 0xe08);
            bus.WriteWord(address + timerStatus, 0x200);
            bus.WriteDoubleWord(address + LineControl, 0x80);
            gpioA.OnGPIO(2, false);
            RunFor(11 * bitTime - 1);
            Equal(0x200, bus.ReadDoubleWord(address + timerStatus), "slave header timer waits for break qualification");
            RunFor(1);
            Equal(0x300, bus.ReadDoubleWord(address + timerStatus), "slave header timer restarts at zero on a qualified break");
            Equal(8, bus.ReadByte(address + outputCompare), "slave OC1 is loaded from HTO");
            gpioA.OnGPIO(2, true);
            RunFor(8 * bitTime - 1);
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "slave header deadline has not fired before OC1");
            RunFor(1);
            CheckTimeout(expectedState: 0x2000);
            ClearTimeout();

            bus.WriteDoubleWord(address + timeoutControl, 0xe1d);
            DriveLinHeader(gpioA, 0x92, bitTime);
            Equal(0x317, bus.ReadDoubleWord(address + timerStatus), "complete slave header switches to response timing at PID end");
            RunFor(30 * bitTime);
            Equal(0, bus.ReadDoubleWord(address + LinErrorStatus), "finished slave header does not raise a late OC1 interrupt");
            Equal(0x335, bus.ReadDoubleWord(address + timerStatus), "the automatic response counter is active before Sleep");

            bus.WriteByte(address + LineControl, 0x82);
            Equal(0x200, bus.ReadDoubleWord(address + timerStatus), "Sleep clears CNT and disables automatic response timing");
            RunFor(8 * bitTime);
            Equal(0x200, bus.ReadDoubleWord(address + timerStatus), "automatic CNT remains in reset during Sleep");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "an interrupted response does not time out during Sleep");
            bus.WriteByte(address + LineControl, 0x80);
            Equal(0x200, bus.ReadDoubleWord(address + timerStatus), "software wakeup leaves automatic CNT at zero until the next frame");
            DriveLinHeader(gpioA, 0x92, bitTime);
            Equal(0x317, bus.ReadDoubleWord(address + timerStatus), "a new header restarts automatic timing after Sleep");

            bus.WriteDoubleWord(route.RxMux, 0);
            bus.WriteDoubleWord(route.TxMux, 0);
            bus.WriteDoubleWord(clock, ClockEnable | SoftwareReset);
            bus.WriteDoubleWord(clock, 0);
            bus.WriteDoubleWord(NvicClearPending, irqMask);

            void SendHeader(uint bidr)
            {
                bus.WriteDoubleWord(address + identifier, bidr);
                bus.WriteDoubleWord(address + BidirectionalControl, 0x6100);
                RunFor(34 * bitTime);
                Equal(0x7000, bus.ReadDoubleWord(address + lineStatus) & 0xf000, "master listens for response after PID stop");
            }

            void CheckTimeout(uint expectedState)
            {
                Equal(ocf, bus.ReadDoubleWord(address + LinErrorStatus), "timeout latches OCF");
                Equal(expectedState, bus.ReadDoubleWord(address + lineStatus) & 0xf000, "IOT selects the timeout state transition");
                Equal(1, uart.IRQ.IsSet ? 1u : 0u, "OCIE asserts on timeout");
                Equal(irqMask, bus.ReadDoubleWord(NvicSetPending) & irqMask, "LIN timeout reaches NVIC");
            }

            void ClearTimeout()
            {
                bus.WriteDoubleWord(address + LinErrorStatus, ocf);
                Equal(0, uart.IRQ.IsSet ? 1u : 0u, "OCF write-one-to-clear deasserts IRQ");
                bus.WriteDoubleWord(NvicClearPending, irqMask);
            }
        }

        private static void CheckLinSlaveResponseTimeout(IMachine machine, IBusController bus)
        {
            const ulong address = FirstInstance, clock = IPCBase + 4 * 27, lineStatus = 8, bitTime = 50_000;
            const ulong timerStatus = 0x18, outputCompare = 0x1c, timeoutControl = 0x20, identifier = 0x34;
            const ulong filterEnable = 0x40, firstFilter = 0x4c;
            const uint ocf = 1 << 14, irqMask = 1u << 31;
            var uart = (YuntuLINFlexD)machine["sysbus.linFlexD0"];
            var gpioA = (YuntuGPIO)machine["sysbus.gpioa"];
            var route = Instances[0].Routes[0];
            gpioA.OnGPIO(2, true);
            bus.WriteDoubleWord(route.RxMux, route.Function);
            bus.WriteDoubleWord(clock, ClockEnable);
            bus.WriteDoubleWord(address + LineControl, 0x81);
            bus.WriteDoubleWord(address + IntegerBaud, 375);
            bus.WriteDoubleWord(address + InterruptEnable, ocf);
            bus.WriteDoubleWord(address + timeoutControl, 0xb2c);
            bus.WriteDoubleWord(address + filterEnable, 1);
            bus.WriteDoubleWord(address + firstFilter, 0x812);
            bus.WriteDoubleWord(address + LineControl, 0x80);

            DriveLinHeader(gpioA, 0x92, bitTime);
            Equal(0x432c, bus.ReadDoubleWord(address + outputCompare), "filtered DFL loads OC2 with CNT plus 44 bits");
            RunFor(44 * bitTime - 1);
            Equal(0x342, bus.ReadDoubleWord(address + timerStatus), "filtered timeout remains armed at CNT one below OC2");
            CheckDeadline();

            StartBypass();
            RunFor(36 * bitTime - 1);
            CheckDeadline();

            StartBypass();
            bus.WriteDoubleWord(address + identifier, 0xc00);
            DriveLinReceiveSymbol(gpioA, 0x11, bitTime);
            Equal(0x4e2c, bus.ReadDoubleWord(address + outputCompare), "first byte reloads OC2 using the four-byte software DFL");
            Equal(0x321, bus.ReadDoubleWord(address + timerStatus), "reloading OC2 keeps the counter and stop-bit phase");
            RunFor(26 * bitTime);
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "extended timeout survives the original 36-bit boundary");
            RunFor(19 * bitTime - 1);
            CheckDeadline();

            StartBypass();
            bus.WriteDoubleWord(address + identifier, 0);
            RunFor(16 * bitTime);
            DriveLinReceiveSymbol(gpioA, 0x22, bitTime, beforeStopSample: () =>
                Equal(0, uart.IRQ.IsSet ? 1u : 0u, "still within 36-bit fallback before receiving the first byte"));
            Equal(0x3b2c, bus.ReadDoubleWord(address + outputCompare), "already-passed computed OC2 leaves fallback value untouched");
            Equal(0x230, bus.ReadDoubleWord(address + timerStatus), "late first byte freezes CNT at its stop sample");
            CheckExpired();
            Equal(0x22, bus.ReadByte(address + TxData), "late first byte remains available as partial data");

            StartBypass();
            bus.WriteDoubleWord(address + identifier, 0x400);
            DriveLinReceiveSymbol(gpioA, 0x12, bitTime);
            DriveLinReceiveSymbol(gpioA, 0x34, bitTime);
            DriveLinReceiveSymbol(gpioA, 0xc3, bitTime);
            RunFor(36 * bitTime);
            Equal(0x3412, bus.ReadWord(address + TxData), "software DFL accepts two bytes and checksums against the real bypassed PID");
            Equal(4, bus.ReadDoubleWord(address + lineStatus) & 7, "valid bypass response latches DRF");
            Equal(0, bus.ReadDoubleWord(address + LinErrorStatus), "valid bypass response cancels its deadline");

            bus.WriteDoubleWord(route.RxMux, 0);
            bus.WriteDoubleWord(clock, ClockEnable | SoftwareReset);
            bus.WriteDoubleWord(clock, 0);
            bus.WriteDoubleWord(NvicClearPending, irqMask);

            void StartBypass()
            {
                DriveLinHeader(gpioA, 0xf5, bitTime);
                Equal(0x3b2c, bus.ReadDoubleWord(address + outputCompare), "unmatched BF header opens a 36-bit response window");
                Equal(0x7001, bus.ReadDoubleWord(address + lineStatus) & 0xf001, "software filtering may handle the bypassed header");
                bus.WriteByte(address + lineStatus, 1);
            }

            void CheckDeadline()
            {
                Equal(0, uart.IRQ.IsSet ? 1u : 0u, "response timeout has not fired one ns before the comparison");
                RunFor(1);
                CheckExpired();
            }

            void CheckExpired()
            {
                Equal(ocf, bus.ReadDoubleWord(address + LinErrorStatus), "slave response timeout latches OCF");
                Equal(0x2000, bus.ReadDoubleWord(address + lineStatus) & 0xf004, "slave timeout returns to Idle without DRF");
                Equal(irqMask, bus.ReadDoubleWord(NvicSetPending) & irqMask, "slave response compare reaches NVIC");
                bus.WriteDoubleWord(address + LinErrorStatus, ocf);
                bus.WriteDoubleWord(NvicClearPending, irqMask);
            }
        }

        private static void CheckLinSlaveTransmitTimeout(IMachine machine, IBusController bus)
        {
            const ulong address = FirstInstance, clock = IPCBase + 4 * 27, lineStatus = 8, bitTime = 50_000;
            const ulong timerStatus = 0x18, outputCompare = 0x1c, timeoutControl = 0x20;
            const ulong identifier = 0x34, filterEnable = 0x40, firstFilter = 0x4c;
            const uint ocf = 1u << 14, irqMask = 1u << 31, dataRequest = 1u << 10;
            const uint idleOnTimeout = 1u << 9, headerReceived = 1;
            var uart = (YuntuLINFlexD)machine["sysbus.linFlexD0"];
            var gpioA = (YuntuGPIO)machine["sysbus.gpioa"];
            var route = Instances[0].Routes[0];
            gpioA.OnGPIO(2, true);
            bus.WriteDoubleWord(route.RxMux, route.Function);
            bus.WriteDoubleWord(route.TxMux, route.Function);
            bus.WriteDoubleWord(clock, ClockEnable);

            Configure(9, idleOnTimeout);
            DriveLinHeader(gpioA, 0x92, bitTime, RequestResponse);
            Equal(0x322c, bus.ReadDoubleWord(address + outputCompare), "TX filter sets OC2 to CNT plus 27 response bits");
            RunFor(12 * bitTime);
            bus.WriteDoubleWord(clock, 0);
            RunFor(30 * bitTime);
            Equal(0, bus.ReadDoubleWord(address + LinErrorStatus), "a gated LIN clock holds the active TX deadline");
            bus.WriteDoubleWord(clock, ClockEnable);
            RunFor(15 * bitTime - 1);
            Equal(0x331, bus.ReadDoubleWord(address + timerStatus), "TX compare is armed one ns before expiry");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "TX compare IRQ has not fired early");
            Equal(0, gpioA.IsDrivingHigh(3) ? 1u : 0u, "TX is driving the incomplete checksum");
            RunFor(1);
            Equal(0x232, bus.ReadDoubleWord(address + timerStatus), "TX counter stops on OC2");
            Equal(ocf, bus.ReadDoubleWord(address + LinErrorStatus), "TX compare latches OCF");
            Equal(irqMask, bus.ReadDoubleWord(NvicSetPending) & irqMask, "TX compare reaches the NVIC");
            Equal(0, bus.ReadDoubleWord(address + BidirectionalControl) & dataRequest, "IOT clears DTRQ");
            Equal(0x2000, bus.ReadDoubleWord(address + lineStatus) & 0xf003, "IOT returns to Idle with DTF clear");
            Equal(1, gpioA.IsDrivingHigh(3) ? 1u : 0u, "IOT releases the TX pin");
            RunFor(40 * bitTime);
            Equal(0, bus.ReadDoubleWord(address + lineStatus) & TxFlag, "the cancelled transmitter cannot set DTF later");
            bus.WriteDoubleWord(address + LinErrorStatus, ocf);
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "W1C clears the TX compare IRQ");
            bus.WriteDoubleWord(NvicClearPending, irqMask);

            bus.WriteDoubleWord(address + timeoutControl, 0xe2c);
            DriveLinHeader(gpioA, 0x92, bitTime);
            RequestResponse();
            RunFor(50 * bitTime);
            Equal(0, bus.ReadDoubleWord(address + LinErrorStatus), "an on-time response cancels its compare");
            Equal(TxFlag, bus.ReadDoubleWord(address + lineStatus) & TxFlag, "the next response completes without entering INIT");

            Configure(rto: 9, timeoutOptions: 0);
            DriveLinHeader(gpioA, 0x92, bitTime);
            RequestResponse();
            RunFor(27 * bitTime);
            Equal(ocf, bus.ReadDoubleWord(address + LinErrorStatus), "TX compare sets OCF with IOT disabled");
            Equal(0x9000, bus.ReadDoubleWord(address + lineStatus) & 0xf002, "IOT disabled preserves the checksum state");
            RunFor(3 * bitTime);
            Equal(TxFlag, bus.ReadDoubleWord(address + lineStatus) & TxFlag, "IOT disabled lets the transmission complete");

            Configure(14, idleOnTimeout, bypass: true);
            DriveLinHeader(gpioA, 0x92, bitTime);
            Equal(0x3b2c, bus.ReadDoubleWord(address + outputCompare), "bypassed TX starts with a 36-bit response window");
            RunFor(16 * bitTime);
            bus.WriteDoubleWord(address + identifier, 0x300); // One byte, publisher, classic checksum.
            RequestResponse();
            Equal(0x332c, bus.ReadDoubleWord(address + outputCompare), "bypassed TX recalculates OC2 from software DFL and the header end");
            RunFor(12 * bitTime - 1);
            Equal(0, bus.ReadDoubleWord(address + LinErrorStatus), "delayed one-byte response keeps its original deadline");
            RunFor(1);
            Equal(ocf, bus.ReadDoubleWord(address + LinErrorStatus), "the delayed response times out during transmission");
            Equal(0x2000, bus.ReadDoubleWord(address + lineStatus) & 0xf003, "bypassed timeout returns to Idle with DTF clear");

            bus.WriteDoubleWord(route.RxMux, 0);
            bus.WriteDoubleWord(route.TxMux, 0);
            bus.WriteDoubleWord(clock, ClockEnable | SoftwareReset);
            bus.WriteDoubleWord(clock, 0);
            bus.WriteDoubleWord(NvicClearPending, irqMask);

            void Configure(uint rto, uint timeoutOptions, bool bypass = false)
            {
                var mode = bypass ? 0x80u : 0;
                bus.WriteDoubleWord(address + LineControl, mode | 1);
                bus.WriteDoubleWord(address + IntegerBaud, 375);
                bus.WriteDoubleWord(address + timerStatus, timeoutOptions);
                bus.WriteDoubleWord(address + timeoutControl, (rto << 8) | 0x2c);
                bus.WriteDoubleWord(address + InterruptEnable, ocf);
                bus.WriteDoubleWord(address + filterEnable, bypass ? 0u : 1);
                bus.WriteDoubleWord(address + firstFilter, 0x712); // ID 0x12, two bytes, publisher, classic checksum.
                bus.WriteDoubleWord(address + LineControl, mode);
            }

            void RequestResponse()
            {
                bus.WriteDoubleWord(address + TxData, 0xff); // 0xff, 0x00 and a checksum of 0x00.
                bus.WriteDoubleWord(address + BidirectionalControl, dataRequest);
                bus.WriteByte(address + lineStatus, (byte)headerReceived);
            }
        }

        private static void CheckLinOutputCompare(IMachine machine, IBusController bus)
        {
            const ulong address = FirstInstance, clock = IPCBase + 4 * 27, lineStatus = 8;
            const ulong timerStatus = 0x18, outputCompare = 0x1c, bitTime = 50_000;
            const uint ocf = 1 << 14, irqMask = 1u << 31;
            var uart = (YuntuLINFlexD)machine["sysbus.linFlexD0"];
            var route = Instances[0].Routes[0];
            bus.WriteDoubleWord(clock, ClockEnable);
            bus.WriteDoubleWord(route.TxMux, route.Function);
            bus.WriteDoubleWord(address + LineControl, 0x81);
            bus.WriteDoubleWord(address + IntegerBaud, 375);
            bus.WriteDoubleWord(address + InterruptEnable, ocf);
            bus.WriteWord(address + timerStatus, 0x600);
            bus.WriteWord(address + outputCompare, 0x0703);
            RunFor(10 * bitTime);
            Equal(0x600, bus.ReadDoubleWord(address + timerStatus), "TOCE disables the programmable counter");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "disabled compares do not generate interrupts");

            bus.WriteWord(address + timerStatus, 0x700);
            RunFor(3 * bitTime - 1);
            Equal(0x702, bus.ReadDoubleWord(address + timerStatus), "slave CNT one ns before OC1 match");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "no interrupt before the first compare");
            RunFor(1);
            CheckCompare(LinErrorStatus);
            Equal(0x1000, bus.ReadDoubleWord(address + lineStatus) & 0xf000, "OC1 can trigger in Initialization mode");
            ClearCompare(LinErrorStatus);

            bus.WriteByte(address + LineControl, 0x82);
            RunFor(bitTime + bitTime / 4);
            bus.WriteWord(address + timerStatus, 0x600);
            RunFor(10 * bitTime);
            Equal(0x604, bus.ReadDoubleWord(address + timerStatus), "TOCE pauses the current counter without resetting CNT");
            bus.WriteWord(address + timerStatus, 0x700);
            bus.WriteDoubleWord(clock, 0);
            RunFor(50 * bitTime);
            Equal(0x704, bus.ReadDoubleWord(address + timerStatus), "IPC gating pauses programmable compare in Sleep");
            bus.WriteDoubleWord(clock, ClockEnable);
            RunFor(3 * bitTime - bitTime / 4 - 1);
            Equal(0x706, bus.ReadDoubleWord(address + timerStatus), "restoring the clock preserves the fractional bit phase");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "OC2 remains pending one ns before the deadline");
            RunFor(1);
            CheckCompare(LinErrorStatus);
            Equal(0, bus.ReadDoubleWord(address + lineStatus) & 0xf000, "OC2 can trigger in Sleep mode without applying IOT");
            bus.WriteByte(address + LineControl, 0x81);
            Equal(0x707, bus.ReadDoubleWord(address + timerStatus), "entering Initialization preserves the compare counter");
            CheckCompare(LinErrorStatus);

            bus.WriteByte(address + GlobalControl, 1);
            RunFor(10 * bitTime);
            Equal(0x700, bus.ReadDoubleWord(address + timerStatus), "GCR.SR resets and holds the compare counter");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "GCR.SR clears OCF");
            Equal(0x0703, bus.ReadDoubleWord(address + outputCompare), "GCR.SR retains compare configuration");
            bus.WriteDoubleWord(NvicClearPending, irqMask);
            bus.WriteByte(address + LineControl, 0x91);
            bus.WriteWord(address + outputCompare, 0x0302);
            bus.WriteByte(address + GlobalControl, 0);
            RunFor(3);
            bus.WriteByte(address + outputCompare + 1, 1);
            RunFor(bitTime - 4);
            Equal(0x700, bus.ReadDoubleWord(address + timerStatus), "rewritten OC2 is pending at 49,999 ns");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "rewriting OC2 does not raise IRQ before the match");
            RunFor(1);
            CheckCompare(LinErrorStatus);
            Equal(0x701, bus.ReadDoubleWord(address + timerStatus), "rewritten OC2 matches at the original 50,000 ns boundary");
            ClearCompare(LinErrorStatus);

            bus.WriteByte(address + GlobalControl, 1);
            bus.WriteWord(address + outputCompare, 0x0502);
            bus.WriteByte(address + GlobalControl, 0);
            bus.WriteByte(address + LineControl, 0x90);
            bus.WriteByte(address + BidirectionalControl + 1, 0x61);
            RunFor(2 * bitTime);
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "LIN master ignores OC1");
            RunFor(3 * bitTime);
            CheckCompare(LinErrorStatus);
            Equal(0x3000, bus.ReadDoubleWord(address + lineStatus) & 0xf000, "master OC2 leaves the break in progress even with IOT set");
            ClearCompare(LinErrorStatus);
            RunFor(251 * bitTime);
            Equal(0x700, bus.ReadDoubleWord(address + timerStatus), "programmable CNT wraps at 256 bit periods");
            RunFor(5 * bitTime);
            CheckCompare(LinErrorStatus);
            ClearCompare(LinErrorStatus);

            bus.WriteByte(address + LineControl, 0x91);
            bus.WriteByte(address + GlobalControl, 1);
            bus.WriteDoubleWord(address + Control, BufferUart);
            bus.WriteDoubleWord(address + IntegerBaud, 7);
            bus.WriteDoubleWord(address + FractionalBaud, 8);
            bus.WriteWord(address + outputCompare, 0x0401);
            bus.WriteByte(address + GlobalControl, 0);
            bus.WriteByte(address + LineControl, 0x90);
            bus.WriteByte(address + TxData, 0x41);
            RunFor(3999);
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "UART compare waits for the programmed OC2 at 1 Mbaud");
            RunFor(1);
            CheckCompare(Status);
            Equal(0, bus.ReadDoubleWord(address + LinErrorStatus) & ocf, "UART reports OCF through UARTSR");
            ClearCompare(Status);
            Equal(0x704, bus.ReadDoubleWord(address + timerStatus), "the comparison counter reached OC2 during UART TX");
            bus.WriteWord(address + timerStatus, 0x200);
            Equal(0x200, bus.ReadDoubleWord(address + timerStatus), "automatic LIN CNT resets with UART selected");
            Equal(0x0401, bus.ReadDoubleWord(address + outputCompare), "selecting automatic mode retains the compare registers");

            const uint uartTimeout = 1u << 3;
            bus.WriteDoubleWord(address + TimeoutPreset, 4);
            bus.WriteDoubleWord(address + InterruptEnable, ocf | uartTimeout);
            RunFor(3999);
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "UART timeout waits for UARTPTO independently of LIN CNT");
            RunFor(1);
            Equal(uartTimeout, bus.ReadDoubleWord(address + Status) & (ocf | uartTimeout), "UARTPTO latches TO while LIN CNT is reset");
            Equal(1, uart.IRQ.IsSet ? 1u : 0u, "UART TOIE asserts with automatic LIN timing inactive");
            Equal(0x200, bus.ReadDoubleWord(address + timerStatus), "UART timeout does not advance automatic LIN CNT");
            bus.WriteByte(address + Status, (byte)uartTimeout);
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "acknowledging UART TO releases the IRQ");
            RunFor(2000);
            Equal(TxFlag, bus.ReadDoubleWord(address + Status) & TxFlag, "UART data transfer continues through the compare");

            bus.WriteByte(address + LineControl, 0x91);
            bus.WriteByte(address + timerStatus + 1, 0x02);
            bus.WriteByte(address + LineControl, 0x90);
            bus.WriteByte(address + timerStatus + 1, 0x03);
            Equal(0x200, bus.ReadDoubleWord(address + timerStatus), "automatic TOCE is controlled by hardware in Normal mode");
            bus.WriteByte(address + LineControl, 0x91);
            Equal(0x200, bus.ReadDoubleWord(address + timerStatus), "a Normal-mode write to automatic TOCE leaves no stored value");
            bus.WriteByte(address + timerStatus + 1, 0x03);
            Equal(0x300, bus.ReadDoubleWord(address + timerStatus), "automatic TOCE remains writable in Initialization mode");

            bus.WriteDoubleWord(route.TxMux, 0);
            bus.WriteDoubleWord(clock, ClockEnable | SoftwareReset);
            bus.WriteDoubleWord(clock, 0);
            bus.WriteDoubleWord(NvicClearPending, irqMask);

            void CheckCompare(ulong status)
            {
                Equal(ocf, bus.ReadDoubleWord(address + status) & ocf, "compare latches OCF in the selected mode");
                Equal(1, uart.IRQ.IsSet ? 1u : 0u, "OCIE asserts IRQ");
                Equal(irqMask, bus.ReadDoubleWord(NvicSetPending) & irqMask, "programmable compare reaches the NVIC");
            }

            void ClearCompare(ulong status)
            {
                bus.WriteByte(address + status + 1, 0x40);
                Equal(0, uart.IRQ.IsSet ? 1u : 0u, "byte W1C clears OCF and IRQ");
                bus.WriteDoubleWord(NvicClearPending, irqMask);
            }
        }

        private static void CheckLinDataDiscard(IMachine machine, IBusController bus)
        {
            const ulong address = FirstInstance, clock = IPCBase + 4 * 27, lineStatus = 8, bitTime = 50_000;
            const ulong identifier = 0x34, filterEnable = 0x40, filterMatch = 0x44, firstFilter = 0x4c;
            const uint irqMask = 1u << 31, discard = 0x800, header = 0x100;
            var uart = (YuntuLINFlexD)machine["sysbus.linFlexD0"];
            var gpioA = (YuntuGPIO)machine["sysbus.gpioa"];
            var route = Instances[0].Routes[0];
            gpioA.OnGPIO(2, true);
            bus.WriteDoubleWord(route.RxMux, route.Function);
            bus.WriteDoubleWord(route.TxMux, route.Function);
            bus.WriteDoubleWord(clock, ClockEnable);
            bus.WriteDoubleWord(address + LineControl, 0x4081);
            bus.WriteDoubleWord(address + IntegerBaud, 375);
            bus.WriteDoubleWord(address + InterruptEnable, 0x4005);
            bus.WriteWord(address + filterEnable, 3);
            bus.WriteWord(address + firstFilter, 0x12);
            bus.WriteWord(address + firstFilter + 4, 0x235);
            bus.WriteDoubleWord(address + LineControl, 0x4080);
            RequestDiscard();
            Equal(0, bus.ReadDoubleWord(address + BidirectionalControl) & discard, "slave ignores DDRQ before HRF");

            DriveLinHeader(gpioA, 0xba, bitTime, atStopSample: () =>
            {
                Equal(0, bus.ReadDoubleWord(address + filterMatch), "unmatched bypass identifier is handled by software");
                Equal(1, uart.IRQ.IsSet ? 1u : 0u, "software-filtered header raises HRF IRQ");
                RequestDiscard();
                Equal(discard, bus.ReadDoubleWord(address + BidirectionalControl) & discard, "DDRQ remains pending during the PID stop bit");
            });
            CheckDiscardComplete();
            bus.WriteDoubleWord(NvicClearPending, irqMask);
            DriveLinReceiveSymbol(gpioA, 0xa5, bitTime);
            RunFor(40 * bitTime);
            Equal(0, bus.ReadByte(address + TxData), "discarded response is not written into DATA0");
            Equal(0, bus.ReadDoubleWord(address + LinErrorStatus), "discarded response does not cause a late timeout");
            Equal(0, bus.ReadDoubleWord(NvicSetPending) & irqMask, "discarded response does not reach the NVIC");

            DriveLinHeader(gpioA, 0x92, bitTime);
            RequestDiscard();
            Equal(0, bus.ReadDoubleWord(address + BidirectionalControl) & discard, "matched RX filter rejects DDRQ");
            DriveLinReceiveSymbol(gpioA, 0x5a, bitTime);
            Equal(4, bus.ReadDoubleWord(address + lineStatus) & 7, "matched frame still completes reception");
            Equal(0x5a, bus.ReadByte(address + TxData), "matched data reaches the buffer");
            bus.WriteWord(address + lineStatus, 0x304);
            bus.WriteDoubleWord(NvicClearPending, irqMask);

            DriveLinHeader(gpioA, 0xf5, bitTime);
            Equal(0x7001, bus.ReadDoubleWord(address + lineStatus) & 0xf007, "matched TX filter raises HRF");
            RequestDiscard();
            Equal(0, bus.ReadDoubleWord(address + BidirectionalControl) & discard, "matched TX filter rejects DDRQ even with HRF set");
            Equal(1, uart.IRQ.IsSet ? 1u : 0u, "rejected DDRQ leaves the pending HRF IRQ intact");

            bus.WriteDoubleWord(address + LineControl, 0x4391);
            bus.WriteDoubleWord(NvicClearPending, irqMask);
            bus.WriteDoubleWord(address + identifier, 0x12);
            bus.WriteDoubleWord(address + LineControl, 0x4390);
            RequestDiscard();
            Equal(discard, bus.ReadDoubleWord(address + BidirectionalControl) & discard, "master can stage DDRQ before HTRQ");
            bus.WriteDoubleWord(address + BidirectionalControl, bus.ReadDoubleWord(address + BidirectionalControl) | header);
            RunFor(14 * bitTime);
            CheckLinSymbol(bus, gpioA, 5, 0x55, bitTime);
            CheckLinSymbol(bus, gpioA, 6, 0x92, bitTime);
            CheckDiscardComplete();
            DriveLinReceiveSymbol(gpioA, 0x11, bitTime);
            RunFor(40 * bitTime);
            Equal(0x5a, bus.ReadByte(address + TxData), "master discard preserves the earlier buffer contents");
            Equal(0, bus.ReadDoubleWord(address + LinErrorStatus), "master discard never opens the response timeout");

            bus.WriteByte(address + BidirectionalControl + 1, 0x61);
            RunFor(34 * bitTime);
            Equal(0x7000, bus.ReadDoubleWord(address + lineStatus) & 0xf000, "master waits for a response before software discards it");
            RequestDiscard();
            CheckDiscardComplete();
            DriveLinReceiveSymbol(gpioA, 0x22, bitTime);
            RunFor(40 * bitTime);
            Equal(0x5a, bus.ReadByte(address + TxData), "discard after the master header preserves earlier data");
            Equal(0, bus.ReadDoubleWord(address + LinErrorStatus), "discard after the master header cancels the response timeout");

            bus.WriteByte(address + BidirectionalControl + 1, 0x61);
            RunFor(34 * bitTime);
            Equal(0x7000, bus.ReadDoubleWord(address + lineStatus) & 0xf000, "next master header waits for a response without DDRQ");
            DriveLinReceiveSymbol(gpioA, 0x33, bitTime);
            Equal(4, bus.ReadDoubleWord(address + lineStatus) & 4, "next master frame receives normally");
            Equal(0x33, bus.ReadByte(address + TxData), "next response updates DATA0");

            bus.WriteDoubleWord(route.RxMux, 0);
            bus.WriteDoubleWord(route.TxMux, 0);
            bus.WriteDoubleWord(clock, ClockEnable | SoftwareReset);
            bus.WriteDoubleWord(clock, 0);
            bus.WriteDoubleWord(NvicClearPending, irqMask);

            void RequestDiscard()
                => bus.WriteDoubleWord(address + BidirectionalControl, bus.ReadDoubleWord(address + BidirectionalControl) | discard);

            void CheckDiscardComplete()
            {
                Equal(0, bus.ReadDoubleWord(address + BidirectionalControl) & (discard | header), "hardware clears DDRQ at Idle");
                Equal(0x2000, bus.ReadDoubleWord(address + lineStatus) & 0xf307, "discard reaches Idle without HRF, DRF, RMB or DRBNE");
                Equal(0, uart.IRQ.IsSet ? 1u : 0u, "discard leaves no pending LIN peripheral interrupt");
            }
        }

        private static void CheckLinWakeupTransmit(IMachine machine, IBusController bus)
        {
            const ulong address = FirstInstance, clock = IPCBase + 4 * 27, lineStatus = 8, bitTime = 50_000;
            const uint wake = 0x1000, abort = 0x200;
            var uart = (YuntuLINFlexD)machine["sysbus.linFlexD0"];
            var gpioA = (YuntuGPIO)machine["sysbus.gpioa"];
            var route = Instances[0].Routes[0];
            bus.WriteDoubleWord(clock, ClockEnable);
            bus.WriteDoubleWord(route.TxMux, route.Function);
            bus.WriteDoubleWord(address + LineControl, 0x81);
            bus.WriteDoubleWord(address + IntegerBaud, 375);
            bus.WriteDoubleWord(address + InterruptEnable, TxFlag);
            bus.WriteByte(address + TxData, 0xf0);
            bus.WriteByte(address + LineControl, 0x82);
            RequestWakeup();
            Equal(0, bus.ReadDoubleWord(address + BidirectionalControl) & wake, "Sleep rejects WURQ");
            bus.WriteByte(address + LineControl, 0x80);

            RequestWakeup();
            Equal(wake, bus.ReadDoubleWord(address + BidirectionalControl) & wake, "awake LIN slave accepts WURQ");
            Equal(0, gpioA.IsDrivingHigh(3) ? 1u : 0u, "wakeup character begins with a dominant start bit");
            RunFor(bitTime + bitTime / 2);
            bus.WriteDoubleWord(clock, 0);
            RunFor(20 * bitTime);
            Equal(wake, bus.ReadDoubleWord(address + BidirectionalControl) & wake, "gated transmitter keeps WURQ pending");
            Equal(0, gpioA.IsDrivingHigh(3) ? 1u : 0u, "gating holds the dominant wakeup pulse");
            bus.WriteDoubleWord(clock, ClockEnable);
            RunFor(3 * bitTime + bitTime / 2 - 1);
            Equal(0, gpioA.IsDrivingHigh(3) ? 1u : 0u, "DATA0 0xf0 stays dominant until five bit periods");
            RunFor(1);
            Equal(1, gpioA.IsDrivingHigh(3) ? 1u : 0u, "DATA0 0xf0 releases TX after 250 microseconds of clock time");
            RunFor(5 * bitTime - 1);
            Equal(wake, bus.ReadDoubleWord(address + BidirectionalControl) & wake, "WURQ remains set during the full character");
            RunFor(1);
            Equal(0, bus.ReadDoubleWord(address + BidirectionalControl) & wake, "hardware clears WURQ after the stop bit");
            Equal(0x2000, bus.ReadDoubleWord(address + lineStatus) & 0xf002, "wakeup completion returns to Idle without a response DTF");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "wakeup completion does not assert DTIE");

            bus.WriteByte(address + LineControl, 0x91);
            bus.WriteByte(address + TxData, 0);
            bus.WriteByte(address + LineControl, 0x90);
            RequestWakeup();
            Equal(wake, bus.ReadDoubleWord(address + BidirectionalControl) & wake, "LIN master can generate wakeup");
            RunFor(bitTime + bitTime / 4);
            bus.WriteDoubleWord(address + BidirectionalControl, bus.ReadDoubleWord(address + BidirectionalControl) | abort);
            RunFor(3 * bitTime / 4 - 1);
            Equal(wake | abort, bus.ReadDoubleWord(address + BidirectionalControl) & (wake | abort), "ABRQ waits for the current wakeup bit");
            Equal(0, gpioA.IsDrivingHigh(3) ? 1u : 0u, "abort holds the current dominant bit");
            RunFor(1);
            Equal(0, bus.ReadDoubleWord(address + BidirectionalControl) & (wake | abort), "abort clears WURQ and ABRQ at the bit boundary");
            Equal(1, gpioA.IsDrivingHigh(3) ? 1u : 0u, "abort releases the wakeup signal");

            bus.WriteDoubleWord(route.TxMux, 0);
            bus.WriteDoubleWord(clock, ClockEnable | SoftwareReset);
            bus.WriteDoubleWord(clock, 0);

            void RequestWakeup()
                => bus.WriteDoubleWord(address + BidirectionalControl, bus.ReadDoubleWord(address + BidirectionalControl) | wake);
        }

        private static void CheckLinStuckAtZero(IMachine machine, IBusController bus)
        {
            const ulong address = FirstInstance, clock = IPCBase + 4 * 27, bitTime = 50_000;
            const uint szf = 1 << 15, irqMask = 1u << 31;
            var uart = (YuntuLINFlexD)machine["sysbus.linFlexD0"];
            var gpioA = (YuntuGPIO)machine["sysbus.gpioa"];
            var gpioB = (YuntuGPIO)machine["sysbus.gpiob"];
            var route = Instances[0].Routes[0];
            gpioA.OnGPIO(2, true);
            bus.WriteDoubleWord(route.RxMux, route.Function);
            bus.WriteDoubleWord(clock, ClockEnable);
            bus.WriteByte(address + LineControl, 0x91);
            bus.WriteDoubleWord(address + IntegerBaud, 375);
            bus.WriteByte(address + LineControl, 0x90);

            gpioB.OnGPIO(0, true);
            gpioB.OnGPIO(0, false);
            RunFor(110 * bitTime);
            Equal(0, bus.ReadDoubleWord(address + LinErrorStatus), "non-selected RX pad cannot trigger stuck-at-zero");

            gpioA.OnGPIO(2, false);
            RunFor(45 * bitTime + bitTime / 2);
            bus.WriteDoubleWord(clock, 0);
            RunFor(120 * bitTime);
            Equal(0, bus.ReadDoubleWord(address + LinErrorStatus), "IPC gate suspends stuck-at-zero timing");
            bus.WriteDoubleWord(clock, ClockEnable);
            RunFor(54 * bitTime + bitTime / 2 - 1);
            Equal(0, bus.ReadDoubleWord(address + LinErrorStatus), "SZF remains clear just before 100 active bit periods");
            RunFor(1);
            Equal(szf, bus.ReadDoubleWord(address + LinErrorStatus), "100 active dominant bit periods latch SZF");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "SZF latches with SZIE masked");
            bus.WriteDoubleWord(address + InterruptEnable, szf);
            CheckInterrupt();

            RunFor(5 * bitTime);
            ClearFlag();
            RunFor(82 * bitTime - 1);
            Equal(0, bus.ReadDoubleWord(address + LinErrorStatus), "second SZF waits 87 bits from the first detection");
            RunFor(1);
            CheckInterrupt();
            gpioA.OnGPIO(2, true);
            Equal(szf, bus.ReadDoubleWord(address + LinErrorStatus), "rising edge stops counting but preserves the sticky flag");
            ClearFlag();
            RunFor(100 * bitTime);
            Equal(0, bus.ReadDoubleWord(address + LinErrorStatus), "recessive RX does not reassert SZF");

            gpioA.OnGPIO(2, false);
            RunFor(100 * bitTime - 1);
            Equal(0, bus.ReadDoubleWord(address + LinErrorStatus), "new low interval restarts the full 100-bit detection window");
            gpioA.OnGPIO(2, true);
            RunFor(1);
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "release before the deadline cancels detection");
            Equal(0, bus.ReadDoubleWord(NvicSetPending) & irqMask, "canceled detection leaves no pending NVIC IRQ");

            bus.WriteDoubleWord(route.RxMux, 0);
            bus.WriteDoubleWord(clock, ClockEnable | SoftwareReset);
            bus.WriteDoubleWord(clock, 0);

            void CheckInterrupt()
            {
                Equal(szf, bus.ReadDoubleWord(address + LinErrorStatus), "LINESR.SZF latches on the dominant threshold");
                Equal(1, uart.IRQ.IsSet ? 1u : 0u, "SZIE enables the stuck-at-zero IRQ");
                Equal(irqMask, bus.ReadDoubleWord(NvicSetPending) & irqMask, "stuck-at-zero reaches the NVIC");
            }

            void ClearFlag()
            {
                bus.WriteByte(address + LinErrorStatus + 1, 0x80);
                Equal(0, uart.IRQ.IsSet ? 1u : 0u, "byte W1C clears the stuck-at-zero IRQ");
                bus.WriteDoubleWord(NvicClearPending, irqMask);
            }
        }

        private static void CheckUartStuckAtZero(IMachine machine, IBusController bus)
        {
            const int index = 5;
            const ulong address = FirstInstance + 0x1000 * index, clock = IPCBase + 4 * (27 + index), bitTime = 1_000;
            const uint szf = 1 << 15;
            var uart = (YuntuLINFlexD)machine["sysbus.linFlexD5"];
            var gpio = (YuntuGPIO)machine["sysbus.gpioa"];
            var route = Instances[index].Routes[0];
            var irq = Instances[index].IRQ;
            var irqOffset = (ulong)(4 * (irq / 32));
            var irqMask = 1u << (irq % 32);
            bus.WriteDoubleWord(clock, ClockEnable);
            bus.WriteDoubleWord(route.RxMux, route.Function);
            Configure(bus, address, BufferUart);

            gpio.OnGPIO(0, false);
            RunFor(45 * bitTime + 501);
            bus.WriteDoubleWord(clock, 0);
            RunFor(120 * bitTime);
            CheckStatus(0, "gated clock pauses detection of an initially dominant input");
            bus.WriteDoubleWord(clock, ClockEnable);
            RunFor(55 * bitTime - 502);
            CheckStatus(0, "one ns before 100 active UART bit periods");
            RunFor(1);
            CheckStatus(szf, "100 active UART bit periods latch SZF");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "UART SZF latches with SZIE masked");
            bus.WriteDoubleWord(address + InterruptEnable, szf);
            Equal(1, uart.IRQ.IsSet ? 1u : 0u, "unmasking UART SZF raises IRQ");
            Equal(irqMask, bus.ReadDoubleWord(NvicSetPending + irqOffset) & irqMask, "UART SZF reaches the NVIC");
            bus.WriteByte(address + Status + 1, 0x80);
            CheckStatus(0, "UARTSR W1C clears both SZF views");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "UARTSR W1C releases the IRQ");
            bus.WriteDoubleWord(NvicClearPending + irqOffset, irqMask);

            RunFor(87 * bitTime - 1);
            CheckStatus(0, "repeat detection waits 87 bit periods");
            RunFor(1);
            CheckStatus(szf, "sustained dominant input reasserts SZF");
            gpio.OnGPIO(0, true);
            CheckStatus(szf, "rising RX stops detection and retains SZF");
            bus.WriteByte(address + LinErrorStatus + 1, 0x80);
            CheckStatus(0, "LINESR W1C clears both SZF views");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, "LINESR W1C releases the IRQ");
            bus.WriteDoubleWord(NvicClearPending + irqOffset, irqMask);

            bus.WriteByte(address + LineControl, 0x82);
            gpio.OnGPIO(0, false);
            RunFor(110 * bitTime);
            CheckStatus(0, "UART Sleep keeps the stuck-at-zero detector stopped");
            bus.WriteByte(address + LineControl, 0x80);
            RunFor(100 * bitTime - 1);
            CheckStatus(0, "leaving Sleep restarts the 100-bit window while RX remains low");
            RunFor(1);
            CheckStatus(szf, "the low input reaches the deadline after UART leaves Sleep");

            bus.WriteByte(address + LineControl, 0x81);
            bus.WriteByte(address + GlobalControl, 1);
            bus.WriteByte(address + LineControl, 0x80);
            RunFor(110 * bitTime);
            CheckStatus(0, "held UART software reset clears and stops the detector");

            gpio.OnGPIO(0, true);
            bus.WriteDoubleWord(route.RxMux, 0);
            bus.WriteDoubleWord(clock, ClockEnable | SoftwareReset);
            bus.WriteDoubleWord(clock, 0);
            bus.WriteDoubleWord(NvicClearPending + irqOffset, irqMask);

            void CheckStatus(uint expected, string checkpoint)
            {
                Equal(expected, bus.ReadDoubleWord(address + Status) & szf, $"{checkpoint} in UARTSR");
                Equal(expected, bus.ReadDoubleWord(address + LinErrorStatus) & szf, $"{checkpoint} in LINESR");
            }
        }

        private static void DriveLinReceiveSymbol(YuntuGPIO gpio, byte value, ulong bitTime, bool stop = true,
            Action beforeStopSample = null, Action atStopSample = null)
        {
            gpio.OnGPIO(2, false);
            RunFor(bitTime);
            for(var bit = 0; bit < 8; bit++)
            {
                gpio.OnGPIO(2, (value & (1 << bit)) != 0);
                RunFor(bitTime);
            }
            gpio.OnGPIO(2, stop);
            var stopSample = 9 * bitTime / 16;
            RunFor(stopSample - 1);
            beforeStopSample?.Invoke();
            RunFor(1);
            atStopSample?.Invoke();
            RunFor(bitTime - stopSample);
        }

        private static void CheckInstance(IMachine machine, IBusController bus, int index)
        {
            var instance = Instances[index];
            var uart = (YuntuLINFlexD)machine[$"sysbus.{instance.Name}"];
            var name = $"LINFlexD{index}";
            var address = FirstInstance + 0x1000 * (ulong)index;
            var clock = IPCBase + 4 * (ulong)(27 + index);
            var irqOffset = 4 * (ulong)(instance.IRQ / 32);
            var irqMask = 1u << (instance.IRQ % 32);
            var rxMask = 1u << (2 * index);
            var txMask = 1u << (2 * index + 1);
            var transmitted = new List<byte>();
            uart.CharReceived += transmitted.Add;

            CheckResetRegisters(bus, address, uart, name);
            bus.WriteDoubleWord(clock, ClockEnable);
            Configure(bus, address, FifoUart);
            Equal(Baud, uart.BaudRate, $"{name} programmed baud rate");
            Equal(txMask, bus.ReadDoubleWord(DmaRequests), $"{name} TX DMA source");
            foreach(var route in instance.Routes)
            {
                CheckRoute(bus, address, uart, route, transmitted, rxMask, txMask, name);
            }

            bus.WriteDoubleWord(clock, 0);
            Equal(0, uart.BaudRate, $"{name} baud rate with IPC gate closed");
            Equal(0, bus.ReadDoubleWord(DmaRequests), $"{name} DMA with IPC gate closed");
            bus.WriteDoubleWord(clock, ClockEnable);
            Equal(Baud, uart.BaudRate, $"{name} divisor retained after reopening IPC gate");
            Equal(txMask, bus.ReadDoubleWord(DmaRequests), $"{name} DMA restored after reopening IPC gate");

            Configure(bus, address, BufferUart);
            var txPad = instance.Routes[0];
            bus.WriteDoubleWord(txPad.TxMux, txPad.Function);
            bus.WriteDoubleWord(address + InterruptEnable, TxFlag);
            bus.WriteByte(address + TxData, 0x69);
            Equal(0, bus.ReadDoubleWord(NvicSetPending + irqOffset) & irqMask, $"{name} NVIC before TX completes");
            RunFrame();
            Equal(1, uart.IRQ.IsSet ? 1u : 0u, $"{name} TX completion IRQ");
            Equal(irqMask, bus.ReadDoubleWord(NvicSetPending + irqOffset) & irqMask, $"{name} NVIC routing");

            bus.WriteDoubleWord(clock, ClockEnable | SoftwareReset);
            bus.WriteDoubleWord(clock, ClockEnable);
            CheckResetRegisters(bus, address, uart, name);
            Equal(0, bus.ReadDoubleWord(DmaRequests), $"{name} DMA after software reset");
            bus.WriteDoubleWord(NvicClearPending + irqOffset, irqMask);
            bus.WriteDoubleWord(txPad.TxMux, 0);
            bus.WriteDoubleWord(clock, 0);
            uart.CharReceived -= transmitted.Add;
        }

        private static void CheckUARTControlWrites(IMachine machine, IBusController bus)
        {
            const int index = 4;
            var uart = (YuntuLINFlexD)machine["sysbus.socUart"];
            var address = FirstInstance + 0x1000 * index;
            var clock = IPCBase + 4 * (27 + index);
            var route = Instances[index].Routes[0];
            var sent = new List<byte>();
            uart.CharReceived += sent.Add;
            bus.WriteDoubleWord(clock, ClockEnable);
            bus.WriteDoubleWord(route.RxMux, route.Function);
            bus.WriteDoubleWord(route.TxMux, route.Function);

            bus.WriteDoubleWord(address + Control, BufferUart);
            Equal(0, bus.ReadDoubleWord(address + Control), "UART mode cannot be selected from sleep");
            bus.WriteByte(address + LineControl, 0x81);
            bus.WriteWord(address + IntegerBaud, 7);
            bus.WriteByte(address + FractionalBaud, 8);
            const uint bufferConfiguration = 0x88182433;
            const uint reservedLengthBits = (1 << 12) | (1 << 15);
            bus.WriteDoubleWord(address + Control, bufferConfiguration | reservedLengthBits);
            Equal(bufferConfiguration, bus.ReadDoubleWord(address + Control), "two-byte UART buffer configuration");
            bus.WriteByte(address + LineControl, 0x80);

            bus.WriteDoubleWord(address + Control, 0);
            Equal(bufferConfiguration & ~0x30u, bus.ReadDoubleWord(address + Control),
                "runtime UARTCR write updates TXEN and RXEN only");
            bus.WriteByte(address + TxData, 0xa2);
            uart.WriteChar(0xe2);
            RunFrame();
            Equal(0, (uint)sent.Count, "disabled UART transmitter");
            Equal(0, bus.ReadDoubleWord(address + Status) & 6, "disabled UART receiver");
            bus.WriteByte(address + Control, 0x30);
            Equal(bufferConfiguration, bus.ReadDoubleWord(address + Control),
                "byte write re-enables the existing UART configuration");
            bus.WriteWord(address + TxData, 0x4443);
            uart.WriteChar(0x61);
            uart.WriteChar(0x62);
            RunFrame();
            Equal(1, (uint)sent.Count, "first byte of the retained TX buffer length");
            Equal(0, bus.ReadDoubleWord(address + Status) & 6, "second byte still required for both directions");
            RunFrame();
            Equal(2, (uint)sent.Count, "both TX bytes sent");
            Equal(0x44, sent[1], "second TX byte");
            Equal(0x6261, bus.ReadWord(address + RxData), "both RX bytes received");
            Equal(6, bus.ReadDoubleWord(address + Status) & 6, "buffer completion flags");

            const uint fifoOccupancy = (7u << 10) | (7u << 13);
            bus.WriteByte(address + LineControl, 0x81);
            bus.WriteDoubleWord(address + Control, FifoUart | fifoOccupancy);
            Equal(FifoUart, bus.ReadDoubleWord(address + Control), "FIFO counts read as empty in Initialization mode");
            bus.WriteByte(address + LineControl, 0x80);
            bus.WriteByte(address + TxData, 0x45);
            bus.WriteByte(address + TxData, 0x46);
            uart.WriteChar(0x63);
            bus.WriteWord(address + Control, (ushort)(FifoUart | fifoOccupancy));
            Equal(1u << 13, bus.ReadDoubleWord(address + Control) & fifoOccupancy, "TX count follows queued data");
            RunFrame();
            bus.WriteWord(address + Control, (ushort)(FifoUart | fifoOccupancy));
            Equal(1u << 10, bus.ReadDoubleWord(address + Control) & fifoOccupancy, "RX count follows received data");
            Equal(0x63, bus.ReadByte(address + RxData), "FIFO data remains intact");

            bus.WriteDoubleWord(clock, ClockEnable | SoftwareReset);
            bus.WriteDoubleWord(clock, 0);
            bus.WriteDoubleWord(route.RxMux, 0);
            bus.WriteDoubleWord(route.TxMux, 0);
            uart.CharReceived -= sent.Add;
        }

        private static void CheckRoute(IBusController bus, ulong address, YuntuLINFlexD uart,
            (ulong RxMux, ulong TxMux, uint Function) route, List<byte> transmitted, uint rxMask, uint txMask, string name)
        {
            var routeName = $"{name} PCTRL at 0x{route.TxMux:x}";
            transmitted.Clear();
            bus.WriteDoubleWord(route.TxMux, route.Function);
            bus.WriteByte(address + TxData, 0xa6);
            uart.WriteChar(0x3c);
            RunFrame();
            Equal(1, (uint)transmitted.Count, $"{routeName} transmits with TX mux selected");
            Equal(0xa6, transmitted[0], $"{routeName} transmitted byte");
            Equal(txMask, bus.ReadDoubleWord(DmaRequests), $"{routeName} RX rejected with RX mux unselected");

            bus.WriteDoubleWord(route.TxMux, 0);
            if(route.RxMux != 0)
            {
                bus.WriteDoubleWord(route.RxMux, route.Function);
            }
            bus.WriteByte(address + TxData, 0x61);
            uart.WriteChar(0x53);
            RunFrame();
            Equal(1, (uint)transmitted.Count, $"{routeName} TX suppressed with TX mux unselected");
            if(route.RxMux == 0)
            {
                Equal(txMask, bus.ReadDoubleWord(DmaRequests), $"{routeName} RX with no bonded pad");
                return;
            }
            Equal(rxMask | txMask, bus.ReadDoubleWord(DmaRequests), $"{routeName} RX DMA source");
            Equal(0x53, bus.ReadByte(address + RxData), $"{routeName} received byte");
            Equal(txMask, bus.ReadDoubleWord(DmaRequests), $"{routeName} RX DMA clears after FIFO read");
            bus.WriteDoubleWord(route.RxMux, 0);
        }

        private static void Configure(IBusController bus, ulong address, uint uartControl)
        {
            bus.WriteDoubleWord(address + LineControl, 0x81);
            bus.WriteWord(address + IntegerBaud, 7);
            bus.WriteByte(address + FractionalBaud, 8);
            bus.WriteDoubleWord(address + Control, uartControl);
            bus.WriteByte(address + TxDmaEnable, 1);
            bus.WriteByte(address + RxDmaEnable, 1);
            bus.WriteDoubleWord(address + LineControl, 0x80);
        }

        private static void CheckResetRegisters(IBusController bus, ulong address, YuntuLINFlexD uart, string name)
        {
            Equal(0x82, bus.ReadDoubleWord(address + LineControl), $"{name} line control at reset");
            Equal(0, bus.ReadDoubleWord(address + Control), $"{name} UART control at reset");
            Equal(0, bus.ReadDoubleWord(address + Status), $"{name} UART status at reset");
            Equal(0, bus.ReadDoubleWord(address + IntegerBaud), $"{name} integer divisor at reset");
            Equal(0, bus.ReadDoubleWord(address + FractionalBaud), $"{name} fractional divisor at reset");
            Equal(0, uart.BaudRate, $"{name} baud rate at reset");
            Equal(0, uart.IRQ.IsSet ? 1u : 0u, $"{name} IRQ output at reset");
        }

        private static void CheckUartLineState(IBusController bus, ulong address, uint expected, string description)
        {
            const ulong lineStatus = 0x08;
            const uint stateAndBusy = 0xf080;
            Equal(expected, bus.ReadDoubleWord(address + lineStatus) & stateAndBusy, description);
        }

        private static void RunFrame()
            => RunFor(10_001);

        private static void RunFor(ulong nanoseconds)
            => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(nanoseconds));

        private static (ulong RxMux, ulong TxMux, uint Function) Pad(int port, int rx, int tx, uint function)
        {
            var portBase = PinControlBase + 0x1000 * (ulong)port;
            return (rx < 0 ? 0 : portBase + 4 * (ulong)rx, portBase + 4 * (ulong)tx, function << 8);
        }

        private static void Equal(uint expected, uint actual, string description)
        {
            if(expected != actual)
            {
                throw new RecoverableException($"{description}: expected 0x{expected:x}, got 0x{actual:x}");
            }
        }

        private const ulong FirstInstance = 0x4001b000, IPCBase = 0x4007d000, ScuBase = 0x4007c000;
        private const int SoCUartIndex = 4;
        private const ulong SoCUartAddress = FirstInstance + 0x1000 * SoCUartIndex;
        private const ulong PinControlBase = 0x40012000;
        private const ulong DmaMux = 0x40008040, DmaRequests = 0x4000801c;
        private const ulong NvicSetPending = 0xe000e200, NvicClearPending = 0xe000e280;
        private const ulong LineControl = 0, InterruptEnable = 4, Control = 0x10, Status = 0x14;
        private const ulong LinErrorStatus = 0xc, GlobalControl = 0x8c;
        private const ulong FractionalBaud = 0x24, IntegerBaud = 0x28, TxData = 0x38, RxData = 0x3c;
        private const ulong BidirectionalControl = 0x30, TimeoutPreset = 0x90, TimeoutCounter = 0x94;
        private const ulong TxDmaEnable = 0x98, RxDmaEnable = 0x9c;
        private const uint ClockEnable = 1, SoftwareReset = 2, TxFlag = 2, RxFlag = 4;
        private const uint TimeoutFlag = 1 << 3, OverrunFlag = 1 << 7, FrameErrorFlag = 1 << 8;
        private const uint Baud = 1_000_000, BufferUart = 0x33, FifoUart = 0x333;
        private static readonly (string Name, int IRQ, byte RxRequest, byte TxRequest,
            (ulong RxMux, ulong TxMux, uint Function)[] Routes)[] Instances =
        {
            ("linFlexD0", 31, 2, 3, new[] { Pad(0, 2, 3, 6), Pad(1, 0, 1, 2), Pad(2, 2, 3, 4) }),
            ("debugUart", 33, 4, 5, new[] { Pad(2, 8, 9, 2) }),
            ("linFlexD2", 35, 6, 7, new[] { Pad(3, -1, 7, 2) }),
            ("linFlexD3", 163, 10, 11, new[] { Pad(4, 10, 11, 5) }),
            ("socUart", 164, 12, 13, new[] { Pad(2, 14, 15, 5) }),
            ("linFlexD5", 165, 72, 73, new[] { Pad(0, 0, 1, 3) }),
        };
    }
}
