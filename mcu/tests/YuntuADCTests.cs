using System;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Threading;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Analog;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.DMA;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Peripherals.IRQControllers;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuADCTests
    {
        public static void CheckYuntuADCRegisterAccess(this IMachine machine)
        {
            CheckRegisters(machine);
            CheckFifoHalfwordAccess(machine);
            Console.WriteLine("ADC register and FIFO access checks passed");
        }

        public static void CheckYuntuADCFIFOSharedWithDMA(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var adc = (YuntuADC)machine["sysbus.adc0"];
            var dma = (YuntuDMA)machine["sysbus.dma"];
            const uint dmaRegisters = 0x40008000, descriptor = dmaRegisters + 0x400;
            const uint dmaRequests = dmaRegisters + 0x1c, destination = 0x20000500;
            const uint untouched = 0xaaaaaaaa;
            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            bus.WriteDoubleWord(DMAClockControl, 1);
            bus.WriteDoubleWord(Timing, 12);
            bus.WriteDoubleWord(InterruptEnable, EndOfConversion);
            bus.WriteDoubleWord(Config, 0x02000011); // Three channels, request above one queued result.
            bus.WriteDoubleWord(ChannelSelect, 0x0a0703);
            adc.SetSample(3, 0x1a9);
            adc.SetSample(7, 0x8e2);
            adc.SetSample(10, 0x456);
            bus.WriteDoubleWord(destination, untouched);
            bus.WriteDoubleWord(destination + 4, untouched);
            bus.WriteDoubleWord(destination + 8, untouched);
            bus.WriteDoubleWord(dmaRegisters + 0x40, 42);
            bus.WriteDoubleWord(descriptor, ResultFifo);
            bus.WriteDoubleWord(descriptor + 4, 0x02020000); // Word reads from a fixed FIFO address.
            bus.WriteDoubleWord(descriptor + 8, 8);
            bus.WriteDoubleWord(descriptor + 0x10, destination);
            bus.WriteDoubleWord(descriptor + 0x14, 0x10004);
            bus.WriteDoubleWord(descriptor + 0x1c, 0x18008);
            bus.WriteDoubleWord(dmaRegisters + 0x18, 1);
            bus.WriteDoubleWord(Control, 5);

            RunFor(2333);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, Empty, "first conversion is pending at 2333 ns");
            RunFor(1);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, EndOfConversion, "first result raises EOC at 2334 ns");
            Equal(adc.IRQ.IsSet ? 1u : 0u, 1, "EOC raises the ADC interrupt");
            Equal(bus.ReadDoubleWord(dmaRequests) & 1, 0, "one queued result remains below the DMA request threshold");
            Equal(bus.ReadDoubleWord(ResultFifo), 0x301a9, "debugger bus read consumes the first tagged result");
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, Empty, "debugger pop clears EOC and empties FIFO");
            Equal(adc.IRQ.IsSet ? 1u : 0u, 0, "debugger pop lowers the ADC interrupt");

            RunFor(1332);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, Empty, "second conversion is pending at 3666 ns");
            RunFor(1);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, EndOfConversion, "second result is queued at 3667 ns");
            Equal(bus.ReadDoubleWord(dmaRequests) & 1, 0, "DMA still needs one more result after the debugger pop");
            RunFor(1332);
            Equal(bus.ReadDoubleWord(destination), untouched, "DMA cannot transfer before the third result");
            RunFor(1);
            Equal(bus.ReadDoubleWord(destination), 0x708e2, "word DMA starts at the second channel after the debugger pop");
            Equal(bus.ReadDoubleWord(destination + 4), 0xa0456, "word DMA preserves the third channel ID and data");
            Equal(bus.ReadDoubleWord(destination + 8), untouched, "DMA writes only its two configured words");
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, Empty | EndOfSequence, "DMA drains FIFO and leaves EOSEQ set");
            Equal(adc.IRQ.IsSet ? 1u : 0u, 0, "DMA reads lower the EOC IRQ");
            Equal(dma.Connections[0].IsSet ? 1u : 0u, 1, "DMA major completion raises its independent interrupt");
            Equal(bus.ReadDoubleWord(dmaRequests) & 1, 0, "DMA request is low after both results are popped");
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            machine.Reset();
            CheckGuestDMAWatermark(machine, cpu);
            Console.WriteLine("ADC shared FIFO and word DMA checks passed");
        }

        private static void CheckGuestDMAWatermark(IMachine machine, YuntuCortexM cpu)
        {
            const uint vectors = 0x20000000, entry = 0x20000100, observations = 0x20001000, destination = observations + 8;
            const uint dmaRegisters = 0x40008000, descriptor = dmaRegisters + 0x400, systemClock = 0x4007c000;
            const uint dmaEnable = 1, watermarkOne = 1 << 4, disableRequest = 1 << 3, bandwidthFourCycles = 2 << 4;
            const uint taggedSample = 0x301a9, canary = 0xaaaaaaaa;
            const ulong expectedReadDelay = 2_400, expectedTransferDelay = 4_000;
            var bus = machine.SystemBus;
            var adc = (YuntuADC)machine["sysbus.adc0"];
            var sram = (IBusPeripheral)machine["sysbus.sram"];

            cpu.IsHalted = true;
            bus.WriteDoubleWord(systemClock, 3); // 12 MHz SIRC.
            bus.WriteDoubleWord(systemClock + 4, 0x000b0300); // DMA core clock at 1 MHz.
            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            bus.WriteDoubleWord(DMAClockControl, 1);
            bus.WriteDoubleWord(Timing, 12);
            bus.WriteDoubleWord(Config, dmaEnable | watermarkOne);
            bus.WriteByte(ChannelSelect, 3);
            adc.SetSample(3, taggedSample & 0xfff);
            bus.WriteDoubleWord(destination, canary);
            bus.WriteDoubleWord(descriptor, ResultFifo);
            bus.WriteDoubleWord(descriptor + 4, 0x02020000);
            bus.WriteDoubleWord(descriptor + 8, 4);
            bus.WriteDoubleWord(descriptor + 0x10, destination);
            bus.WriteDoubleWord(descriptor + 0x14, 1 << 16);
            bus.WriteDoubleWord(descriptor + 0x1c, (1 << 16) | disableRequest | bandwidthFourCycles);
            bus.WriteByte(dmaRegisters + 0x40, 42);
            bus.WriteDoubleWord(dmaRegisters + 0x18, 1);
            bus.WriteDoubleWord(Control, 5);
            RunFor(3000);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, EndOfSequence | EndOfConversion, "the ADC queues one result");
            Equal(bus.ReadDoubleWord(dmaRegisters + 0x1c) & 1, 0, "one result equals the original watermark");

            bus.WriteDoubleWord(vectors, 0x20003000);
            bus.WriteDoubleWord(vectors + 4, entry | 1);
            bus.WriteDoubleWord(observations, uint.MaxValue);
            bus.WriteDoubleWord(observations + 4, uint.MaxValue);
            cpu.VectorTableOffset = vectors;
            cpu.PerformanceInMips = 10;
            cpu.AssembleBlock(entry, $@"
cpsid i
movw r0, #{Config & 0xffff}
movt r0, #{Config >> 16}
movw r1, #{observations & 0xffff}
movt r1, #{observations >> 16}
movs r2, #{dmaEnable}
.rept 18
nop
.endr
str r2, [r0]
.rept 29
nop
.endr
ldr r3, [r1, #8]
str r3, [r1]
.rept 18
nop
.endr
ldr r3, [r1, #8]
str r3, [r1, #4]
wfi
b .");

            ulong? entryTime = null;
            var reads = new List<(uint Value, ulong Time)>();
            var writes = new List<(uint Value, ulong Time)>();
            cpu.AddHook(entry, RecordEntry);
            bus.SetHookAfterPeripheralRead<uint>(adc, RecordRead);
            bus.SetHookBeforePeripheralWrite<uint>(sram, RecordWrite);
            try
            {
                cpu.IsHalted = false;
                cpu.TimeHandle.Enabled = true;
                RunFor(20_000);
            }
            finally
            {
                cpu.IsHalted = true;
                bus.SetHookBeforePeripheralWrite<uint>(sram, null);
                bus.SetHookAfterPeripheralRead<uint>(adc, null);
                cpu.RemoveHook(entry, RecordEntry);
            }

            Equal((uint)reads.Count, 1, "lowering WM dispatches one FIFO read");
            Equal(reads[0].Value, taggedSample, "the DMA reads the queued tagged sample");
            var readDelay = reads[0].Time - entryTime;
            if(readDelay != expectedReadDelay)
            {
                throw new RecoverableException($"ADC0 DMA read expected at the guest CFG0 write ({expectedReadDelay} ns), got {readDelay} ns");
            }
            Equal((uint)writes.Count, 1, "the DMA writes one word to SRAM");
            Equal(writes[0].Value, taggedSample, "the DMA writes the tagged sample");
            if(writes[0].Time - reads[0].Time != expectedTransferDelay)
            {
                throw new RecoverableException("The ADC0 DMA destination write should follow the FIFO read by four core cycles");
            }
            Equal(bus.ReadDoubleWord(observations), canary, "the in-flight DMA write leaves the first guest observation unchanged");
            Equal(bus.ReadDoubleWord(observations + 4), taggedSample, "the delayed ADC0 DMA write precedes the second guest observation");
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, EndOfSequence | Empty, "the DMA drains the FIFO once");
            Equal(bus.ReadDoubleWord(dmaRegisters + 0x24), 1, "the DMA completes the one-word descriptor");

            void RecordEntry(ICpuSupportingGdb _, ulong __)
            {
                cpu.SyncTime();
                entryTime ??= machine.ClockSource.CurrentValue.Ticks;
            }

            uint RecordRead(uint value, long offset)
            {
                if(offset == ResultFifo - ADC0)
                {
                    reads.Add((value, machine.ClockSource.CurrentValue.Ticks));
                }
                return value;
            }

            uint RecordWrite(uint value, long offset)
            {
                if(offset == destination - 0x1fff0000L)
                {
                    writes.Add((value, machine.ClockSource.CurrentValue.Ticks));
                }
                return value;
            }
        }

        public static void CheckYuntuADCContinuousDMASequences(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var adc = (YuntuADC)machine["sysbus.adc0"];
            var dma = (YuntuDMA)machine["sysbus.dma"];
            const uint dmaRegisters = 0x40008000, descriptor = dmaRegisters + 0x400;
            const uint dmaComplete = dmaRegisters + 4, dmaErrors = dmaRegisters + 0xc;
            const uint dmaRequestEnable = dmaRegisters + 0x18, dmaRequests = dmaRegisters + 0x1c;
            const uint destination = 0x20000500, canary = 0xaaaa;
            const uint channels = 8, groupsPerMajor = 2, groupBytes = channels * sizeof(ushort);
            const uint bufferBytes = groupBytes * groupsPerMajor;
            const uint continuous = 1 << 20, dmaEnable = 1, enableAndStart = 5, stop = 8;
            const uint fircEnabled = 0x101, adcDivideByTwo = 1 << 8, startupTicks = 96, sampleTicks = 10;
            const uint doneInterrupt = 1 << 15;
            const ulong startupNanoseconds = 2_000, groupNanoseconds = 4_000;

            uint Sample(uint group, uint channel) => (group << 8) | channel;

            void CheckGroup(uint address, uint expectedGroup, string description)
            {
                for(var channel = 0u; channel < channels; channel++)
                {
                    var expected = expectedGroup == 0 ? canary : Sample(expectedGroup, channel);
                    Equal(bus.ReadWord(address + channel * sizeof(ushort)), expected, $"{description}, channel {channel}");
                }
            }

            // The ME05 demo runs continuous ADC sequences at 48 MHz with one DMA request per eight results.
            bus.WriteDoubleWord(ClockControl, fircEnabled);
            bus.WriteDoubleWord(DMAClockControl, 1);
            bus.WriteDoubleWord(Timing, adcDivideByTwo | startupTicks);
            bus.WriteDoubleWord(Sampling, sampleTicks);
            bus.WriteDoubleWord(Config, ((channels - 1) << 24) | continuous | ((channels - 1) << 4) | dmaEnable);
            for(var channel = 0u; channel < channels; channel++)
            {
                bus.WriteByte(ChannelSelect + channel, (byte)channel);
            }
            for(var offset = 0u; offset < bufferBytes; offset += sizeof(ushort))
            {
                bus.WriteWord(destination + offset, (ushort)canary);
            }
            bus.WriteWord(destination - sizeof(ushort), (ushort)canary);
            bus.WriteWord(destination + bufferBytes, (ushort)canary);

            bus.WriteByte(dmaRegisters + 0x40, 42); // ADC0 DMA source.
            bus.WriteDoubleWord(descriptor, ResultFifo);
            bus.WriteDoubleWord(descriptor + 4, 0x01010000); // Fixed FIFO address and 16-bit transfers.
            bus.WriteDoubleWord(descriptor + 8, groupBytes);
            bus.WriteDoubleWord(descriptor + 0x10, destination);
            bus.WriteDoubleWord(descriptor + 0x14, (groupsPerMajor << 16) | sizeof(ushort));
            bus.WriteDoubleWord(descriptor + 0x18, unchecked(0u - bufferBytes));
            bus.WriteDoubleWord(descriptor + 0x1c, (groupsPerMajor << 16) | doneInterrupt);
            bus.WriteDoubleWord(dmaRequestEnable, 1);
            bus.WriteDoubleWord(Control, enableAndStart);
            RunFor(startupNanoseconds - 1);
            Equal(bus.ReadDoubleWord(Status), Empty, "ADC waits for the configured startup interval");
            RunFor(1);
            Equal(bus.ReadDoubleWord(Status), Ready | Empty, "ADC begins sampling after 96 cycles at 48 MHz");

            for(var group = 1u; group <= 2 * groupsPerMajor; group++)
            {
                var completesMajor = group % groupsPerMajor == 0;
                var target = completesMajor ? destination + groupBytes : destination;
                for(var channel = 0u; channel < channels; channel++)
                {
                    adc.SetSample((int)channel, Sample(group, channel));
                }

                RunFor(groupNanoseconds - 1);
                Equal(bus.ReadDoubleWord(Status) & EndOfConversion, EndOfConversion, $"group {group} has pending results");
                Equal(bus.ReadDoubleWord(dmaRequests) & 1, 0, $"group {group} has not reached the eighth result");
                CheckGroup(target, group > groupsPerMajor ? group - groupsPerMajor : 0, $"group {group} preserves RAM below the watermark");
                Equal(dma.Connections[0].IsSet ? 1u : 0u, 0, $"DMA IRQ before group {group} transfers");

                RunFor(1);
                CheckGroup(target, group, $"group {group} transfers eight halfwords in order");
                Equal(bus.ReadDoubleWord(Status) & (ResultFlags | Overrun), Empty | EndOfSequence, $"group {group} drains the FIFO");
                Equal(bus.ReadDoubleWord(dmaErrors), 0, $"group {group} completes without DMA errors");
                Equal(bus.ReadDoubleWord(dmaRequests) & 1, 0, $"group {group} releases the DMA request");
                Equal(bus.ReadDoubleWord(dmaRequestEnable) & 1, 1, $"group {group} keeps DMA enabled");
                Equal(bus.ReadDoubleWord(descriptor + 0x10), completesMajor ? destination : destination + groupBytes,
                    $"DMA destination after group {group}");
                Equal(dma.Connections[0].IsSet ? 1u : 0u, completesMajor ? 1u : 0u, $"DMA major IRQ after group {group}");
                if(completesMajor)
                {
                    bus.WriteDoubleWord(dmaComplete, 1);
                    Equal(dma.Connections[0].IsSet ? 1u : 0u, 0, $"acknowledging the major IRQ after group {group}");
                }
            }

            Equal(bus.ReadDoubleWord(Control), enableAndStart, "one ADSTART runs both DMA major loops");
            bus.WriteDoubleWord(Control, stop);
            CheckGroup(destination, 3, "the second major loop rewrites the first group");
            CheckGroup(destination + groupBytes, 4, "the second major loop rewrites the second group");
            Equal(bus.ReadWord(destination - sizeof(ushort)), canary, "leading RAM canary remains intact");
            Equal(bus.ReadWord(destination + bufferBytes), canary, "trailing RAM canary remains intact");
            Console.WriteLine("ADC continuous DMA sequence checks passed");
        }

        public static void CheckYuntuADCDualDMABuffers(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var dma = (YuntuDMA)machine["sysbus.dma"];
            const uint dmaRegisters = 0x40008000, descriptorBase = dmaRegisters + 0x400, descriptorStride = 0x20;
            const uint dmaComplete = dmaRegisters + 4, dmaErrors = dmaRegisters + 0xc;
            const uint dmaRequestEnable = dmaRegisters + 0x18, dmaRequests = dmaRegisters + 0x1c;
            const uint adc1Offset = 0x1000, destination0 = 0x20000500, destination1 = 0x20000600;
            const uint channels = 8, groupBytes = channels * sizeof(ushort), canary = 0xaaaa;
            const uint continuous = 1 << 20, dmaEnable = 1, enableAndStart = 5, stop = 8;
            const uint fircEnabled = 0x101, adcDivideByTwo = 1 << 8, startupTicks = 96, sampleTicks = 10;
            const uint doneInterrupt = 1 << 15;
            var adc0Samples = new ushort[] { 0x120, 0x231, 0x342, 0x453, 0x564, 0x675, 0x786, 0x897 };
            var adc1Samples = new ushort[] { 0xacf, 0xbc4, 0xcd2, 0xde1, 0x1e0, 0x2d3, 0x3c5, 0x4b6 };

            void Configure(uint index, byte request, uint destination, ushort[] samples)
            {
                var adc = (YuntuADC)machine[$"sysbus.adc{index}"];
                var offset = index * adc1Offset;
                var descriptor = descriptorBase + index * descriptorStride;
                bus.WriteDoubleWord(ClockControl + index * sizeof(uint), fircEnabled);
                bus.WriteDoubleWord(Timing + offset, adcDivideByTwo | startupTicks);
                bus.WriteDoubleWord(Sampling + offset, sampleTicks);
                bus.WriteDoubleWord(Config + offset, ((channels - 1) << 24) | continuous | ((channels - 1) << 4) | dmaEnable);
                for(var slot = 0u; slot < channels; slot++)
                {
                    var channel = index == 0 ? slot : channels - slot - 1;
                    bus.WriteByte(ChannelSelect + offset + slot, (byte)channel);
                    adc.SetSample((int)channel, samples[slot]);
                    bus.WriteWord(destination + slot * sizeof(ushort), (ushort)canary);
                }
                bus.WriteWord(destination - sizeof(ushort), (ushort)canary);
                bus.WriteWord(destination + groupBytes, (ushort)canary);

                bus.WriteByte(dmaRegisters + 0x40 + index, request);
                bus.WriteDoubleWord(descriptor, ResultFifo + offset);
                bus.WriteDoubleWord(descriptor + 4, 0x01010000); // Fixed FIFO address and 16-bit transfers.
                bus.WriteDoubleWord(descriptor + 8, groupBytes);
                bus.WriteDoubleWord(descriptor + 0x10, destination);
                bus.WriteDoubleWord(descriptor + 0x14, (1u << 16) | sizeof(ushort));
                bus.WriteDoubleWord(descriptor + 0x18, unchecked(0u - groupBytes));
                bus.WriteDoubleWord(descriptor + 0x1c, (1u << 16) | doneInterrupt);
            }

            void CheckBuffer(uint destination, ushort[] samples, string description)
            {
                for(var slot = 0u; slot < channels; slot++)
                {
                    var expected = samples == null ? canary : samples[slot];
                    Equal(bus.ReadWord(destination + slot * sizeof(ushort)), expected, $"{description}, slot {slot}");
                }
                Equal(bus.ReadWord(destination - sizeof(ushort)), canary, $"{description}, leading canary");
                Equal(bus.ReadWord(destination + groupBytes), canary, $"{description}, trailing canary");
            }

            bus.WriteDoubleWord(DMAClockControl, 1);
            Configure(0, 42, destination0, adc0Samples);
            Configure(1, 43, destination1, adc1Samples);
            bus.WriteDoubleWord(Control, enableAndStart);
            bus.WriteDoubleWord(Control + adc1Offset, enableAndStart);
            RunFor(5999);
            Equal(bus.ReadDoubleWord(dmaRequests) & 3, 0, "both converters have yet to reach the watermark");
            RunFor(1);
            Equal(bus.ReadDoubleWord(dmaRequests) & 3, 3, "both converters raise their own DMA request");
            CheckBuffer(destination0, null, "ADC0 DMA channel is still masked");
            CheckBuffer(destination1, null, "ADC1 DMA channel is still masked");

            bus.WriteDoubleWord(dmaRequestEnable, 1);
            RunFor(100);
            CheckBuffer(destination0, adc0Samples, "ADC0 fills its own buffer in slot order");
            CheckBuffer(destination1, null, "ADC0 DMA leaves ADC1 RAM untouched");
            Equal(bus.ReadDoubleWord(dmaRequests) & 3, 2, "ADC1 still holds its own request");
            Equal(bus.ReadDoubleWord(dmaComplete) & 3, 1, "only the ADC0 DMA channel completes");
            Equal(dma.Connections[0].IsSet ? 1u : 0u, 1, "ADC0 DMA raises channel 0 IRQ");
            Equal(dma.Connections[1].IsSet ? 1u : 0u, 0, "ADC1 DMA channel IRQ waits for its transfer");

            bus.WriteDoubleWord(dmaRequestEnable, 3);
            RunFor(100);
            CheckBuffer(destination0, adc0Samples, "ADC1 DMA leaves the ADC0 buffer intact");
            CheckBuffer(destination1, adc1Samples, "ADC1 fills its own buffer in slot order");
            Equal(bus.ReadDoubleWord(dmaRequests) & 3, 0, "neither DMA request stays set after draining both FIFOs");
            Equal(bus.ReadDoubleWord(dmaComplete) & 3, 3, "both DMA channels complete independently");
            Equal(dma.Connections[1].IsSet ? 1u : 0u, 1, "ADC1 DMA raises channel 1 IRQ");
            Equal(bus.ReadDoubleWord(dmaErrors), 0, "both peripherals transfer without DMA errors");
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, EndOfSequence | Empty, "ADC0 FIFO is drained");
            Equal(bus.ReadDoubleWord(Status + adc1Offset) & ResultFlags, EndOfSequence | Empty, "ADC1 FIFO is drained");
            bus.WriteDoubleWord(Control, stop);
            bus.WriteDoubleWord(Control + adc1Offset, stop);
            Console.WriteLine("ADC dual DMA buffer checks passed");
        }

        public static void CheckYuntuADCPadSampling(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var adc0 = (YuntuADC)machine["sysbus.adc0"];
            var adc1 = (YuntuADC)machine["sysbus.adc1"];
            const uint adc1Offset = 0x1000;
            const uint pc1Mux = 0x40014004, pd2Mux = 0x40015008, gpioFunction = 1 << 8;
            adc0.SetPadSample(9, 0x789);
            adc1.SetPadSample(2, 0x456);
            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            bus.WriteDoubleWord(ClockControl + 4, SIRCEnabled);
            bus.WriteDoubleWord(Timing, 12);
            bus.WriteDoubleWord(Timing + adc1Offset, 12);
            bus.WriteDoubleWord(Sampling, 1);
            bus.WriteDoubleWord(Sampling + adc1Offset, 1);
            bus.WriteDoubleWord(Config, 0);
            bus.WriteDoubleWord(Config + adc1Offset, 0);
            bus.WriteByte(ChannelSelect, 9);
            bus.WriteByte(ChannelSelect + adc1Offset, 2);
            bus.WriteDoubleWord(Control, 5);
            bus.WriteDoubleWord(Control + adc1Offset, 5);

            RunFor(1249);
            Equal(bus.ReadDoubleWord(Status) & EndOfSampling, 0, "ADC0 has not yet latched its input");
            Equal(bus.ReadDoubleWord(Status + adc1Offset) & EndOfSampling, 0, "ADC1 has not yet latched its input");
            bus.WriteDoubleWord(pc1Mux, gpioFunction);
            RunFor(1);
            Equal(bus.ReadDoubleWord(Status) & EndOfSampling, EndOfSampling, "ADC0 samples after the PC1 remux");
            Equal(bus.ReadDoubleWord(Status + adc1Offset) & EndOfSampling, EndOfSampling, "ADC1 samples PD2 in ALT0");
            bus.WriteDoubleWord(pc1Mux, 0);
            bus.WriteDoubleWord(pd2Mux, gpioFunction);
            RunFor(999);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, Empty, "ADC0 conversion is pending at 2249 ns");
            Equal(bus.ReadDoubleWord(Status + adc1Offset) & ResultFlags, Empty, "ADC1 conversion is pending at 2249 ns");
            RunFor(1);
            Equal(bus.ReadDoubleWord(ResultFifo), 0x90000, "the disconnected virtual pad retained its channel tag");
            Equal(bus.ReadDoubleWord(ResultFifo + adc1Offset), 0x20456, "a remux after sampling leaves the held value intact");

            bus.WriteDoubleWord(Control, 4);
            bus.WriteDoubleWord(Control + adc1Offset, 4);
            RunFor(1250);
            Equal(bus.ReadDoubleWord(ResultFifo), 0x90789, "reselecting ALT0 restores the stored pad stimulus");
            Equal(bus.ReadDoubleWord(ResultFifo + adc1Offset), 0x20000, "ADC1 follows its own independent pin mux");

            adc1.SetSample(2, 0x456);
            bus.WriteDoubleWord(Control + adc1Offset, 4);
            RunFor(1250);
            Equal(bus.ReadDoubleWord(ResultFifo + adc1Offset), 0x20456, "raw injection remains independent of the pad routing");
            Console.WriteLine("ADC pin mux and held sampling checks passed");
        }

        public static void CheckYuntuADCBoardSocket(this IMachine machine, string path)
        {
            var boardInputs = (YuntuBoardInputs)machine["sysbus.boardInputs"];
            var adc0 = (YuntuADC)machine["sysbus.adc0"];
            var adc1 = (YuntuADC)machine["sysbus.adc1"];
            var bus = machine.SystemBus;
            const uint pc1Mux = 0x40014004, gpioFunction = 1 << 8;
            const uint pb4Mux = 0x40013010, pb5Mux = 0x40013014, portBInput = 0x40011110;
            const uint pb4 = 1 << 4, pb5 = 1 << 5, pullUp = 3;
            try
            {
                boardInputs.OpenHostInput(path);
            }
            catch(SocketException exception) when(exception.SocketErrorCode == SocketError.AccessDenied)
            {
                throw new RecoverableException("ADC board input test cannot bind its Unix datagram socket: permission denied");
            }

            using(var client = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified))
            {
                var endpoint = new UnixDomainSocketEndPoint(path);
                client.SendTo(new byte[] { 8, 1, 9, 0xFF, 0x0F }, endpoint);
                client.SendTo(new byte[] { 8, 0, 9, 0x89, 0x07 }, endpoint);
                WaitForValue(() => adc0.GetSample(9), 0x789, "the board received the pad datagram");
                Equal(adc1.GetSample(9), 0, "the unbonded ADC1 pad datagram has no effect");

                bus.WriteDoubleWord(ClockControl, SIRCEnabled);
                bus.WriteDoubleWord(Timing, 12);
                bus.WriteDoubleWord(Sampling, 1);
                bus.WriteDoubleWord(Config, 0);
                bus.WriteByte(ChannelSelect, 9);
                bus.WriteDoubleWord(pc1Mux, gpioFunction);
                bus.WriteDoubleWord(Control, 5);
                RunFor(2250);
                Equal(bus.ReadDoubleWord(ResultFifo), 0x90000, "pad stimulus is absent when PC1 is in ALT1");

                bus.WriteDoubleWord(pc1Mux, 0);
                bus.WriteDoubleWord(Control, 4);
                RunFor(1250);
                Equal(bus.ReadDoubleWord(ResultFifo), 0x90789, "ALT0 restores the pad stimulus from the socket");

                client.SendTo(new byte[] { 6, 0, 9, 0x54, 0x06 }, endpoint);
                WaitForValue(() => adc0.GetSample(9), 0x654, "the board received the raw datagram");
                bus.WriteDoubleWord(pc1Mux, gpioFunction);
                bus.WriteDoubleWord(Control, 4);
                RunFor(1250);
                Equal(bus.ReadDoubleWord(ResultFifo), 0x90654, "raw socket input remains visible in ALT1");

                bus.WriteDoubleWord(pb4Mux, gpioFunction);
                bus.WriteDoubleWord(pb5Mux, gpioFunction | pullUp);
                Equal(ReadPortBInputs(), pb5, "undriven PB5 follows its pull-up");
                client.SendTo(new byte[] { 1, 4, 1 }, endpoint);
                client.SendTo(new byte[] { 1, 5, 0 }, endpoint);
                WaitForValue(ReadPortBInputs, pb4, "the external low overrides the PB5 pull-up");
                client.SendTo(new byte[] { 1, 5, 2 }, endpoint);
                WaitForValue(ReadPortBInputs, pb4 | pb5, "releasing PB5 restores its pull-up and leaves PB4 high");
            }
            Console.WriteLine("ADC socket pad and raw stimulus checks passed");

            uint ReadPortBInputs() => bus.ReadDoubleWord(portBInput) & (pb4 | pb5);
        }

        public static void CheckYuntuBoardPowerSocket(this IMachine machine, string path)
        {
            const uint dr0 = 0x40061000, sram = 0x20000500, pattern = 0x3156af42;
            const byte power = 9, vdd = 10, por = 0, lvd = 1;
            var bus = machine.SystemBus;
            var rcu = (YuntuResetController)machine["sysbus.rcu"];
            var pcu = (YuntuPowerController)machine["sysbus.pcu"];
            var adc = (YuntuADC)machine["sysbus.adc0"];
            ((YuntuBoardInputs)machine["sysbus.boardInputs"]).OpenHostInput(path);
            using var client = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
            var endpoint = new UnixDomainSocketEndPoint(path);
            var resets = 0u;
            byte queueMarker = 0;
            machine.MachineReset += CountReset;
            try
            {
                Equal(pcu.VDDMillivolts, 5000, "VDD starts at 5 V");
                client.SendTo(new byte[] { power, por, 0 }, endpoint);
                client.SendTo(new byte[] { power, lvd, 0 }, endpoint);
                client.SendTo(new byte[] { power, por, 2 }, endpoint);
                client.SendTo(new byte[] { power, lvd, 0xff }, endpoint);
                client.SendTo(new byte[] { power, 2, 1 }, endpoint);
                client.SendTo(new byte[] { power, lvd, 1, 0 }, endpoint);
                client.SendTo(new byte[] { vdd, 0, 0 }, endpoint);
                client.SendTo(new byte[] { vdd, 0, 0, 0, 0 }, endpoint);
                client.SendTo(new byte[] { vdd, 1, 0, 0 }, endpoint);
                client.SendTo(new byte[] { vdd, 0, 0x7d, 0x15 }, endpoint); // 5501 mV
                CheckQueue(0);
                Equal(pcu.VDDMillivolts, 5000, "invalid VDD datagrams leave the supply unchanged");
                client.SendTo(new byte[] { vdd, 1, 0, 0, 1, 0, 0 }, endpoint);
                client.SendTo(new byte[] { vdd, 1, 0, 0, 1, 0, 0, 0, 0 }, endpoint);
                client.SendTo(new byte[] { vdd, 2, 0, 0, 1, 0, 0, 0 }, endpoint);
                client.SendTo(new byte[] { vdd, 1, 0, 0, 0, 0, 0, 0 }, endpoint);
                client.SendTo(new byte[] { vdd, 1, 0x7d, 0x15, 1, 0, 0, 0 }, endpoint);
                CheckQueue(0);
                Equal(pcu.VDDMillivolts, 5000, "invalid VDD ramps leave the supply unchanged");
                CheckReset(lvd, 1);
                CheckReset(por, 2);
                SetVDD(5500);
                SetVDD(2801);
                SetVDD(2820);
                Equal(resets, 2, "VDD above 2800 mV does not trigger LVD");
                CheckReset(lvd, 3, 2800);
                CheckReset(lvd, 4, 1701);
                CheckReset(por, 5, 1700);
                CheckReset(por, 6, 0);
                CheckReset(por, 7, 0, ramp: true);
            }
            finally
            {
                machine.MachineReset -= CountReset;
            }
            Console.WriteLine("Board input datagrams distinguish LVD and POR retention and ignore invalid power events");

            void CountReset(IMachine _) => resets++;

            void SetVDD(ushort millivolts)
            {
                var sample = adc.GetSample(9);
                client.SendTo(new byte[] { vdd, 0, (byte)millivolts, (byte)(millivolts >> 8) }, endpoint);
                WaitForValue(() => pcu.VDDMillivolts, millivolts, $"VDD reaches {millivolts} mV");
                RunFor(1000);
                Equal(adc.GetSample(9), sample, "VDD leaves the external ADC0:9 sample unchanged");
            }

            void CheckReset(byte source, byte expected, ushort? minimumVDD = null, bool ramp = false)
            {
                rcu.WriteDoubleWord(0, 1);
                bus.WriteDoubleWord(dr0, pattern);
                bus.WriteDoubleWord(sram, pattern);
                Equal(bus.ReadDoubleWord(sram), pattern, "SRAM holds the marker before reset");
                if(minimumVDD is ushort minimum)
                {
                    SetVDD(2800);
                    if(minimum < 2800) SetVDD(minimum);
                    var sample = adc.GetSample(9);
                    if(ramp)
                    {
                        // 5000 mV over 5000 us. Synchronize once, then advance at 1 mV/us.
                        client.SendTo(new byte[] { vdd, 1, 0x88, 0x13, 0x88, 0x13, 0, 0 }, endpoint);
                        WaitForValue(() => pcu.VDDMillivolts, 1, "VDD starts rising from zero");
                        RunFor(2_499_000);
                        Equal(pcu.VDDMillivolts, 2500, "VDD reaches the midpoint of the ramp");
                        Equal(adc.GetSample(9), sample, "the VDD ramp leaves ADC0:9 independent");
                        RunFor(320_000);
                        Equal(pcu.VDDMillivolts, 2820, "the ramp crosses the LVD recovery threshold");
                    }
                    else
                    {
                        SetVDD(2819);
                        Equal(resets, expected - 1u, "VDD below 2820 mV holds the pending reset");
                        SetVDD(2820);
                    }
                    if(source == por)
                    {
                        // SetVDD can advance up to 2 us while observing the socket delivery.
                        var deliveryMargin = ramp ? 0u : 2_000u;
                        RunFor(349_000u - deliveryMargin);
                        Equal(resets, expected - 1u, "POR holds reset during the 350 us startup interval");
                        RunFor(2_000u + deliveryMargin);
                    }
                    Equal(resets, expected, "the MCU resets on LVD recovery or after POR startup");
                    if(ramp)
                    {
                        Equal(pcu.VDDMillivolts, 3171, "the external VDD ramp continues through POR");
                        RunFor(1_829_000);
                        Equal(pcu.VDDMillivolts, 5000, "VDD reaches the target after 5000 us");
                        Equal(adc.GetSample(9), sample, "the completed ramp preserves ADC0:9");
                    }
                }
                else
                {
                    client.SendTo(new byte[] { power, source, 1 }, endpoint);
                    WaitForValue(() => resets, expected, $"power input {source} requests a reset");
                }
                CheckQueue(expected);
                Equal(rcu.ReadDoubleWord(0), 1, "RSSR reports POR_LVD");
                Equal(rcu.WasPowerOnReset ? 1u : 0u, source == por ? 1u : 0u, "RCU distinguishes POR from LVD");
                Equal(bus.ReadDoubleWord(dr0), source == por ? 0u : pattern, "only POR clears REGFILE.DR0");
                Equal(bus.ReadDoubleWord(sram), 0, "both power events clear SRAM");
            }

            void CheckQueue(byte expected)
            {
                // A raw ADC sample on the same socket follows every preceding datagram.
                var marker = queueMarker++;
                client.SendTo(new byte[] { 6, 0, 9, marker, 6 }, endpoint);
                WaitForValue(() => adc.GetSample(9), 0x600u + marker, "the board processed the queued inputs");
                RunFor(1000); // Let any queued RCU request reach the next synchronization point.
                Equal(resets, expected, "each power event or supply recovery triggers exactly one reset");
            }
        }

        private static void WaitForValue(Func<uint> read, uint expected, string description)
        {
            SpinWait.SpinUntil(() =>
            {
                RunFor(1000);
                return read() == expected;
            }, TimeSpan.FromSeconds(2));
            Equal(read(), expected, description);
        }

        public static void CheckYuntuADCPanelInputs(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var adc = (YuntuADC)machine["sysbus.adc0"];
            const uint pb2Mux = 0x40013008, pb3Mux = 0x4001300c, pc1Mux = 0x40014004;
            const uint analogFunction = 0, gpioFunction = 1 << 8;
            const uint threeChannels = 2 << 24, boardChannels = 0x090706;

            void ConfigureADC()
            {
                bus.WriteDoubleWord(ClockControl, SIRCEnabled);
                bus.WriteDoubleWord(Timing, 12);
                bus.WriteDoubleWord(Config, threeChannels);
                bus.WriteDoubleWord(ChannelSelect, boardChannels);
            }

            void SelectPads(uint function)
            {
                bus.WriteDoubleWord(pb2Mux, function);
                bus.WriteDoubleWord(pb3Mux, function);
                bus.WriteDoubleWord(pc1Mux, function);
            }

            void CheckSequence(uint reference, uint thermistor, uint supply, string condition)
            {
                bus.WriteDoubleWord(Control, 5);
                RunFor(6000);
                Equal(bus.ReadDoubleWord(ResultFifo), 0x60000 | reference, $"PB2 thermistor reference {condition}");
                Equal(bus.ReadDoubleWord(ResultFifo), 0x70000 | thermistor, $"PB3 thermistor input {condition}");
                Equal(bus.ReadDoubleWord(ResultFifo), 0x90000 | supply, $"PC1 supply monitor {condition}");
            }

            ConfigureADC();
            SelectPads(analogFunction);
            CheckSequence(0xc00, 0x600, 0x900, "in ALT0");
            SelectPads(gpioFunction);
            CheckSequence(0, 0, 0, "after switching to GPIO");
            SelectPads(analogFunction);
            CheckSequence(0xc00, 0x600, 0x900, "after returning to ALT0");

            SelectPads(gpioFunction);
            adc.SetSample(7, 0x120);
            CheckSequence(0, 0x120, 0, "with a raw override on channel 7");
            machine.Reset();
            ((CortexM)machine["sysbus.cpu"]).IsHalted = true;
            ConfigureADC();
            SelectPads(analogFunction);
            CheckSequence(0xc00, 0x120, 0x900, "after reset");
            Console.WriteLine("Panel ADC pad routing checks passed");
        }

        public static void CheckYuntuADCFIFOFromCPU(this IMachine machine)
        {
            CheckFifoFromCPU(machine, startFromReady: true);
            machine.Reset();
            CheckFifoFromCPU(machine, startFromReady: false);
            Console.WriteLine("ADC guest FIFO checks passed");
        }

        public static void CheckYuntuADCGuestReadyTiming(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint vectors = 0x20000000, entry = 0x20000100, progress = 0x20000500;
            const uint enable = 1, startupCycles = 12;
            var bus = machine.SystemBus;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            var adc = (YuntuADC)machine["sysbus.adc0"];
            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            bus.WriteDoubleWord(Timing, startupCycles);
            bus.WriteDoubleWord(InterruptEnable, Ready);
            bus.WriteDoubleWord(vectors, 0x20003000);
            bus.WriteDoubleWord(vectors + 4, entry | 1);
            bus.WriteDoubleWord(progress, 0);
            cpu.VectorTableOffset = vectors;
            cpu.PerformanceInMips = 10;
            // ADEN at 1000 ns starts twelve SIRC cycles at 12 MHz. SRAM stores bracket ADRDY by one instruction.
            cpu.AssembleBlock(entry, $@"
cpsid i
movw r0, #{Control & 0xffff}
movt r0, #{Control >> 16}
movw r1, #{progress & 0xffff}
movt r1, #{progress >> 16}
movs r2, #{enable}
movs r3, #2
.rept 3
nop
.endr
str.n r2, [r0]
.rept 8
nop
.endr
str.n r2, [r1]
nop
str.n r3, [r1]
wfi
b .");
            var edges = new List<(ulong Time, bool High, uint Progress)>();
            var start = machine.ClockSource.CurrentValue.Ticks;
            void RecordIRQ(bool high) => edges.Add((machine.ClockSource.CurrentValue.Ticks - start, high, bus.ReadDoubleWord(progress)));
            adc.IRQ.AddStateChangedHook(RecordIRQ);
            try
            {
                cpu.IsHalted = false;
                RunFor(4_000);
            }
            finally
            {
                cpu.IsHalted = true;
                adc.IRQ.RemoveStateChangedHook(RecordIRQ);
            }
            if(edges.Count != 1 || edges[0] != (2_000UL, true, 1u))
            {
                throw new RecoverableException($"Expected ADC0 ADRDY at 2000 ns between SRAM stores, got {string.Join(", ", edges)}");
            }
            Equal(bus.ReadDoubleWord(progress), 2, "the guest completes the second SRAM store after ADRDY");
            Equal(bus.ReadDoubleWord(Control), enable, "ADEN stays set without ADSTART");
            Equal(bus.ReadDoubleWord(Status), Ready | Empty, "ADC startup leaves the FIFO empty without converting");
            Console.WriteLine("ADC0 guest ADEN raises ADRDY twelve SIRC cycles after the store");
            Environment.ExitCode = 0;
        }

        public static void CheckYuntuADCGuestStartDeadline(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint vectors = 0x20000000, entry = 0x20000100, observation = 0x20000500;
            const uint fircDividedByFour = 0x00030101, sixBitResolution = 3 << 8;
            const uint enable = 1, start = 4;
            const ulong expectedIrqDelay = 670 + 417; // STR at instruction 67, then ten ADC cycles at 24 MHz.
            var bus = machine.SystemBus;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            var adc = (YuntuADC)machine["sysbus.adc0"];

            RunTrial(split: true);
            machine.Reset();
            RunTrial(split: false);
            Console.WriteLine("ADC guest ADSTART schedules EOSEQ at the write deadline");
            Environment.ExitCode = 0;

            void RunTrial(bool split)
            {
                cpu.IsHalted = true;
                bus.WriteDoubleWord(ClockControl, fircDividedByFour);
                bus.WriteDoubleWord(Timing, 12);
                bus.WriteDoubleWord(Sampling, 2);
                bus.WriteDoubleWord(Config, sixBitResolution);
                bus.WriteDoubleWord(InterruptEnable, EndOfSequence);
                bus.WriteByte(ChannelSelect, 7);
                adc.SetSample(7, 0xace);
                bus.WriteDoubleWord(Control, enable);
                RunFor(600);
                Equal(bus.ReadDoubleWord(Status), Ready | Empty, "ADC is ready before the guest starts a conversion");

                bus.WriteDoubleWord(vectors, 0x20003000);
                bus.WriteDoubleWord(vectors + 4, entry | 1);
                bus.WriteDoubleWord(observation, 0);
                cpu.VectorTableOffset = vectors;
                cpu.PerformanceInMips = 100;
                var beforeStart = split ? "b.n start_conversion" : "nop";
                var afterStart = split ? "b.n record_progress" : "nop";
                cpu.AssembleBlock(entry, $@"
cpsid i
movw r0, #{ADC0 & 0xffff}
movt r0, #{ADC0 >> 16}
movw r1, #{observation & 0xffff}
movt r1, #{observation >> 16}
movs r2, #{start}
.rept 60
nop
.endr
{beforeStart}
start_conversion:
str r2, [r0, #8]
{afterStart}
record_progress:
.rept 60
nop
.endr
str r2, [r1]
wfi
b .");

                ulong? entryTime = null, irqTime = null;
                uint? progressAtIrq = null;
                cpu.AddHook(entry, RecordEntry);
                adc.IRQ.AddStateChangedHook(RecordIrq);
                try
                {
                    cpu.IsHalted = false;
                    cpu.TimeHandle.Enabled = true;
                    RunFor(20_000);

                    var delay = irqTime - entryTime;
                    if(delay != expectedIrqDelay)
                    {
                        throw new RecoverableException($"ADC0 EOSEQ IRQ expected at {expectedIrqDelay} ns after entry, got {delay} ns, split={split}");
                    }
                    Equal(progressAtIrq ?? uint.MaxValue, 0, $"ADC IRQ precedes the later guest SRAM store, split={split}");
                    Equal(bus.ReadDoubleWord(observation), start, "the guest completes the SRAM store after the ADC IRQ");
                    Equal(bus.ReadDoubleWord(ResultFifo), 0x7002b, "the ADC IRQ accompanies the expected conversion result");
                    Equal(bus.ReadDoubleWord(Status) & ResultFlags, EndOfSequence | Empty, "the guest starts exactly one ADC conversion");
                }
                finally
                {
                    cpu.IsHalted = true;
                    adc.IRQ.RemoveStateChangedHook(RecordIrq);
                    cpu.RemoveHook(entry, RecordEntry);
                }

                void RecordEntry(ICpuSupportingGdb _, ulong __)
                {
                    cpu.SyncTime();
                    entryTime ??= machine.ClockSource.CurrentValue.Ticks;
                }

                void RecordIrq(bool asserted)
                {
                    if(asserted && !irqTime.HasValue)
                    {
                        irqTime = machine.ClockSource.CurrentValue.Ticks;
                        progressAtIrq = bus.ReadDoubleWord(observation);
                    }
                }
            }
        }

        public static void CheckYuntuADCGuestFIFOResume(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint vectors = 0x20000000, entry = 0x20000100, observation = 0x20000500;
            const uint fircDividedByFour = 0x00030101, sequenceOfThree = 2 << 24, sixBitResolution = 3 << 8;
            const uint continuous = 1 << 20, wait = 1 << 21, enableAndStart = 5, fifoDepth = 16;
            const int instructionsBeforeRead = 65;
            const ulong readDelay = instructionsBeforeRead * 10, conversionDelay = 917;
            var bus = machine.SystemBus;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            var adc = (YuntuADC)machine["sysbus.adc0"];
            var words = new[] { 0x70001u, 0x80002u, 0x90003u };

            RunTrial(multiple: false);
            machine.Reset();
            RunTrial(multiple: true);
            Console.WriteLine("ADC guest FIFO read resumes the suspended sequence once");
            Environment.ExitCode = 0;

            void RunTrial(bool multiple)
            {
                cpu.IsHalted = true;
                bus.WriteDoubleWord(ClockControl, fircDividedByFour);
                bus.WriteDoubleWord(Timing, 12);
                bus.WriteDoubleWord(Sampling, 2);
                bus.WriteDoubleWord(Config, wait | continuous | sequenceOfThree | sixBitResolution);
                for(var index = 0; index < words.Length; index++)
                {
                    bus.WriteByte(ChannelSelect + (uint)index, (byte)(7 + index));
                    adc.SetSample(7 + index, (uint)(index + 1) << 6);
                }

                bus.WriteDoubleWord(InterruptEnable, EndOfConversion);
                bus.WriteDoubleWord(Control, enableAndStart);
                RunFor(9_000);
                Equal(bus.ReadDoubleWord(Status) & (Full | Overrun | EndOfConversion), Full | EndOfConversion,
                    "a full FIFO suspends the continuous sequence");
                Equal(adc.IRQ.IsSet ? 1u : 0u, 1, "the FIFO begins with EOC asserted");
                adc.SetSample(8, 7 << 6);

                var address = multiple ? ResultFifo - 3 * sizeof(uint) : ResultFifo;
                var boundary = multiple ? "nop" : "b.n read_fifo";
                var read = multiple ? "ldmia.w r0!, {r2-r5}" : "ldr.n r5, [r0]";
                var afterRead = multiple ? "nop" : "b.n record_fifo";
                bus.WriteDoubleWord(vectors, 0x20003000);
                bus.WriteDoubleWord(vectors + 4, entry | 1);
                bus.WriteDoubleWord(observation, 0);
                bus.WriteDoubleWord(observation + 4, 0);
                cpu.VectorTableOffset = vectors;
                cpu.PerformanceInMips = 100;
                cpu.AssembleBlock(entry, $@"
cpsid i
movw r0, #{address & 0xffff}
movt r0, #{address >> 16}
movw r1, #{observation & 0xffff}
movt r1, #{observation >> 16}
.rept {instructionsBeforeRead - 6}
nop
.endr
{boundary}
read_fifo:
{read}
{afterRead}
record_fifo:
.rept 109
nop
.endr
str r5, [r1]
str r0, [r1, #4]
wfi
b .");

                ulong? entryTime = null, popped = null, refilled = null;
                uint? resultAtRefill = null;
                var offsets = new List<long>();
                cpu.AddHook(entry, RecordEntry);
                adc.IRQ.AddStateChangedHook(RecordInterrupt);
                bus.SetHookAfterPeripheralRead<uint>(adc, RecordRead);
                try
                {
                    cpu.IsHalted = false;
                    cpu.TimeHandle.Enabled = true;
                    RunFor(20_000);
                }
                finally
                {
                    cpu.IsHalted = true;
                    bus.SetHookAfterPeripheralRead<uint>(adc, null);
                    adc.IRQ.RemoveStateChangedHook(RecordInterrupt);
                    cpu.RemoveHook(entry, RecordEntry);
                }

                Equal((uint)offsets.Count, multiple ? 4u : 1u, "each ADC read in the instruction reaches the model exactly once");
                for(var index = 0; index < offsets.Count; index++)
                {
                    Equal((uint)offsets[index], address - ADC0 + (uint)(4 * index), "ADC reads occur in increasing address order");
                }
                if(popped - entryTime != readDelay || refilled - popped != conversionDelay)
                {
                    throw new RecoverableException($"ADC FIFO pop expected {readDelay} ns from entry and EOC {conversionDelay} ns after pop, got {popped - entryTime} and {refilled - popped} ns, multiple={multiple}, entry={entryTime}, pop={popped}, EOC={refilled}, STS={bus.ReadDoubleWord(Status):x}, result={bus.ReadDoubleWord(observation):x}, PC={cpu.PC}");
                }
                Equal(resultAtRefill ?? uint.MaxValue, 0, "EOC rises before the later SRAM write");
                Equal(bus.ReadDoubleWord(observation), words[0], "the instruction returns the oldest FIFO word");
                Equal(bus.ReadDoubleWord(observation + 4), multiple ? address + 16 : address, "the base register advances only for LDMIA");
                Equal(bus.ReadDoubleWord(Status) & (Full | Overrun), Full, "the resumed conversion refills the slot without overrunning");
                bus.WriteDoubleWord(Control, 1 | 8); // Stop while the full FIFO blocks the next conversion.
                for(var index = 1; index < fifoDepth; index++)
                {
                    Equal(bus.ReadDoubleWord(ResultFifo), words[index % words.Length], "earlier samples retain their FIFO order");
                }
                Equal(bus.ReadDoubleWord(ResultFifo), 0x80007, "the resumed sequence converts the next channel into the tail");
                Equal(bus.ReadDoubleWord(Status) & Empty, Empty, "only one new sample refills the slot");

                void RecordEntry(ICpuSupportingGdb _, ulong __)
                {
                    cpu.SyncTime();
                    entryTime ??= machine.ClockSource.CurrentValue.Ticks;
                }

                uint RecordRead(uint value, long offset)
                {
                    offsets.Add(offset);
                    return value;
                }

                void RecordInterrupt(bool asserted)
                {
                    if(!asserted)
                    {
                        popped ??= machine.ClockSource.CurrentValue.Ticks;
                    }
                    else if(!refilled.HasValue)
                    {
                        refilled = machine.ClockSource.CurrentValue.Ticks;
                        resultAtRefill = bus.ReadDoubleWord(observation);
                    }
                }
            }
        }

        public static void CheckYuntuADCGuestFIFOInterruptTiming(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint vectors = 0x20000000, entry = 0x20000100, adc1Offset = 0x1000;
            const uint twoChannels = 1u << 24, cimTrigger = 63;
            var bus = machine.SystemBus;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            var adc0 = (YuntuADC)machine["sysbus.adc0"];
            var adc1 = (YuntuADC)machine["sysbus.adc1"];
            cpu.IsHalted = true;
            bus.WriteDoubleWord(TMUClockControl, 1);
            bus.WriteDoubleWord(CIMControl, 0x90001); // Bus sync on ADC0, functional sync on ADC1.
            adc0.SetSample(3, 0x1a9);
            adc0.SetSample(7, 0x8e2);
            adc1.SetSample(2, 0x456);
            adc1.SetSample(5, 0x789);
            Configure(0, 0x0703);
            Configure(1, 0x0502);
            RunFor(2_000);
            bus.WriteDoubleWord(Control, 4);
            bus.WriteDoubleWord(Control + adc1Offset, 4);
            bus.WriteDoubleWord(CIMSoftwareTrigger, 1);
            RunFor(4_000);

            bus.WriteDoubleWord(vectors, 0x20003000);
            bus.WriteDoubleWord(vectors + 4, entry | 1);
            cpu.VectorTableOffset = vectors;
            cpu.PerformanceInMips = 10;
            // WAIT is clear. Each narrow FIFO read consumes one word and clears the latched EOC.
            cpu.AssembleBlock(entry, $@"
cpsid i
movw r0, #{ADC0 & 0xffff}
movt r0, #{ADC0 >> 16}
movw r1, #{(ADC0 + adc1Offset) & 0xffff}
movt r1, #{(ADC0 + adc1Offset) >> 16}
movs r2, #{EndOfConversion}
.rept 4
nop
.endr
str.n r2, [r0, #{InterruptEnable - ADC0}]
.rept 4
nop
.endr
str.n r2, [r1, #{InterruptEnable - ADC0}]
.rept 4
nop
.endr
ldrh.w r3, [r0, #{ResultFifo - ADC0}]
.rept 4
nop
.endr
ldrb.w r4, [r1, #{ResultFifo - ADC0 + 2}]
wfi
b .");
            var edges = new List<(ulong Time, int Converter, bool High)>();
            var start = machine.ClockSource.CurrentValue.Ticks;
            void RecordADC0(bool high) => edges.Add((machine.ClockSource.CurrentValue.Ticks - start, 0, high));
            void RecordADC1(bool high) => edges.Add((machine.ClockSource.CurrentValue.Ticks - start, 1, high));
            adc0.IRQ.AddStateChangedHook(RecordADC0);
            adc1.IRQ.AddStateChangedHook(RecordADC1);
            try
            {
                cpu.IsHalted = false;
                RunFor(4_000);
            }
            finally
            {
                cpu.IsHalted = true;
                adc0.IRQ.RemoveStateChangedHook(RecordADC0);
                adc1.IRQ.RemoveStateChangedHook(RecordADC1);
            }
            if(edges.Count != 4 || edges[0] != (1_000UL, 0, true) || edges[1] != (1_500UL, 1, true)
                || edges[2] != (2_000UL, 0, false) || edges[3] != (2_500UL, 1, false))
            {
                throw new RecoverableException($"Expected ADC0/1 IRQs at 1000/1500 ns and clears at 2000/2500 ns, got {string.Join(", ", edges)}");
            }
            Equal((uint)cpu.GetRegister(3).RawValue, 0x1a9, "LDRH returns the first ADC0 sample");
            Equal((uint)cpu.GetRegister(4).RawValue, 2, "LDRB returns the first ADC1 channel tag");
            CheckRemaining(0, 0x708e2);
            CheckRemaining(adc1Offset, 0x50789);
            Console.WriteLine("ADC0 and ADC1 EOC interrupts follow guest INTE writes and narrow FIFO reads");
            Environment.ExitCode = 0;

            void Configure(uint index, uint channels)
            {
                var offset = index * adc1Offset;
                bus.WriteDoubleWord(TMUADC0TriggerSource + index * 4, cimTrigger);
                bus.WriteDoubleWord(ClockControl + index * 4, SIRCEnabled);
                bus.WriteDoubleWord(Timing + offset, 12);
                bus.WriteDoubleWord(Config + offset, HardwareTrigger | twoChannels);
                bus.WriteDoubleWord(ChannelSelect + offset, channels);
                bus.WriteDoubleWord(Control + offset, 1);
            }

            void CheckRemaining(uint offset, uint second)
            {
                Equal(bus.ReadDoubleWord(Status + offset) & ResultFlags, EndOfSequence, "the guest clears only EOC");
                Equal(bus.ReadDoubleWord(ResultFifo + offset), second, "one guest read leaves the second result queued");
                Equal(bus.ReadDoubleWord(Status + offset) & ResultFlags, EndOfSequence | Empty, "the FIFO is now empty");
            }
        }

        public static void CheckYuntuADCGuestTimingStoreMultiple(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint vectors = 0x20000000, entry = 0x20000100, observation = 0x20000500;
            const uint configValue = 0x02000300, timingValue = 0x20c;
            var bus = machine.SystemBus;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            var adc = (YuntuADC)machine["sysbus.adc0"];

            cpu.IsHalted = true;
            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            Equal(bus.ReadDoubleWord(Control), 0, "the ADC starts disabled");
            bus.WriteDoubleWord(vectors, 0x20003000);
            bus.WriteDoubleWord(vectors + 4, entry | 1);
            bus.WriteDoubleWord(observation, 0);
            cpu.VectorTableOffset = vectors;
            cpu.PerformanceInMips = 100;
            cpu.AssembleBlock(entry, $@"
cpsid i
movw r0, #{Config & 0xffff}
movt r0, #{Config >> 16}
movw r1, #{configValue & 0xffff}
movt r1, #{configValue >> 16}
movw r2, #{timingValue}
movw r3, #{observation & 0xffff}
movt r3, #{observation >> 16}
.rept 60
nop
.endr
stmia.w r0!, {{r1-r2}}
str r0, [r3]
wfi
b .");

            var writes = new List<(long Offset, uint Value)>();
            bus.SetHookBeforePeripheralWrite<uint>(adc, RecordWrite);
            try
            {
                cpu.IsHalted = false;
                cpu.TimeHandle.Enabled = true;
                RunFor(10_000);
            }
            finally
            {
                cpu.IsHalted = true;
                bus.SetHookBeforePeripheralWrite<uint>(adc, null);
            }

            if(writes.Count != 2 || writes[0] != (0xcL, configValue) || writes[1] != (0x10L, timingValue))
            {
                throw new RecoverableException($"ADC0 must receive one CFG0 write followed by one CFG1 write, got {string.Join(", ", writes)}");
            }
            Equal(bus.ReadDoubleWord(observation), Config + 8, "the guest records the updated base after both writes");
            Equal(bus.ReadDoubleWord(Config), configValue, "CFG0 stores the sequence and resolution fields");
            Equal(bus.ReadDoubleWord(Timing), timingValue, "CFG1 stores the updated startup count");
            Console.WriteLine("ADC guest writes CFG0 and CFG1 once each in register order");
            Environment.ExitCode = 0;

            uint RecordWrite(uint value, long offset)
            {
                writes.Add((offset, value));
                return value;
            }
        }

        public static void CheckYuntuADCGuestGateFault(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var adc = (YuntuADC)machine["sysbus.adc0"];
            var cpu = (CortexM)machine["sysbus.cpu"];
            const uint vectors = 0x20000000, entry = 0x20001000, handler = 0x20001100, results = 0x20002000;
            const uint faultStatus = 0xe000ed28, unread = 0xa5;
            const byte originalChannel = 3, changedChannel = 7;
            const uint sample = 0x123, taggedSample = ((uint)originalChannel << 16) | sample;
            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            bus.WriteDoubleWord(Timing, 12);
            bus.WriteDoubleWord(Config, 0);
            bus.WriteByte(ChannelSelect, originalChannel);
            adc.SetSample(originalChannel, sample);
            bus.WriteDoubleWord(Control, 5);
            RunFor(3000);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, EndOfSequence | EndOfConversion, "ADC has a queued result before closing its bus clock gate");
            bus.WriteDoubleWord(ClockControl, 0);

            bus.WriteDoubleWord(vectors, 0x20003000);
            bus.WriteDoubleWord(vectors + 4, entry | 1);
            bus.WriteDoubleWord(vectors + 12, handler | 1);
            bus.WriteDoubleWord(results, 0);
            cpu.AssembleBlock(entry, $@"
ldr r0, ={ResultFifo}
ldr r2, ={results}
ldr r3, ={ChannelSelect}
movs r1, #{unread}
ldr.n r1, [r0]
str r1, [r2, #4]
movs r1, #{changedChannel}
strb.n r1, [r3]
ldr r4, ={ClockControl}
movs r1, #1
str r1, [r4]
ldrb r1, [r3]
str r1, [r2, #8]
ldr r1, [r0]
str r1, [r2, #12]
movs r1, #{changedChannel}
strb r1, [r3]
ldrb r1, [r3]
str r1, [r2, #48]
wfi
b .");
            // Each faulting access is a 16-bit instruction. Record its fault before returning past it.
            cpu.AssembleBlock(handler, $@"
ldr r0, ={results}
ldr r1, [r0]
adds r1, #1
str r1, [r0]
lsls r1, r1, #4
adds r0, r0, r1
mrs r1, ipsr
str r1, [r0]
ldr r2, ={faultStatus}
ldr r1, [r2, #16]
str r1, [r0, #8]
ldr r1, [r2]
str r1, [r0, #4]
str r1, [r2]
ldr r1, [sp, #24]
adds r1, #2
str r1, [sp, #24]
bx lr");
            cpu.VectorTableOffset = vectors;
            cpu.PerformanceInMips = 10;
            cpu.IsHalted = false;
            cpu.TimeHandle.Enabled = true;
            try
            {
                RunFor(1_000_000);
            }
            finally
            {
                cpu.IsHalted = true;
            }

            void CheckFault(uint record, uint address, string access)
            {
                Equal(bus.ReadDoubleWord(record), 3, $"{access} raises HardFault");
                Equal(bus.ReadDoubleWord(record + 4) & 0xff00, 0x8200, $"{access} records a precise bus fault");
                Equal(bus.ReadDoubleWord(record + 8), address, $"{access} records the accessed address in BFAR");
            }

            Equal(bus.ReadDoubleWord(results), 2, "the closed-gate FIFO read and CHSEL write each fault");
            CheckFault(results + 16, ResultFifo, "FIFO read");
            CheckFault(results + 32, ChannelSelect, "CHSEL write");
            Equal(bus.ReadDoubleWord(results + 4), unread, "the faulting read preserves its destination register");
            Equal(bus.ReadDoubleWord(ClockControl), 1, "the guest reopens the bus clock gate with no functional clock selected");
            Equal(bus.ReadDoubleWord(results + 8), originalChannel, "the faulting write preserves the original channel selector");
            Equal(bus.ReadDoubleWord(results + 12), taggedSample, "the faulting read preserves the queued result until the gate opens");
            Equal(bus.ReadDoubleWord(results + 48), changedChannel, "the repeated write succeeds with only the bus clock enabled");
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, EndOfSequence | Empty, "the successful FIFO read drains the result");
            Console.WriteLine("ADC guest clock gate checks passed");
        }

        public static void CheckYuntuADCShutdownFromCPU(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            var adc = (YuntuADC)machine["sysbus.adc0"];
            const uint vectors = 0x20000000, code = 0x20000100, observations = 0x20000500;
            const uint dmaMux = 0x40008040, dmaRequests = 0x4000801c;
            const uint oneMegahertzWithTwelveStartupCycles = 0xb0c, dmaEnable = 1, adcDisable = 2;
            const ulong expectedIrqDelay = 710 + 1000; // STR at instruction 71, then one ADC tick at 1 MHz.
            cpu.IsHalted = true;
            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            bus.WriteDoubleWord(DMAClockControl, 1);
            bus.WriteByte(dmaMux, 42);
            bus.WriteDoubleWord(Timing, oneMegahertzWithTwelveStartupCycles);
            bus.WriteDoubleWord(Config, dmaEnable);
            bus.WriteDoubleWord(InterruptEnable, Ready);
            bus.WriteDoubleWord(Control, 5);
            RunFor(30_000);
            Equal(bus.ReadDoubleWord(dmaRequests) & 1, 1, "the ADC holds a DMA request for the unread result");
            Equal(adc.IRQ.IsSet ? 1u : 0u, 1, "ADRDY is visible on the ADC IRQ before the guest disables the converter");

            cpu.PerformanceInMips = 100;
            // HRS observes the shutdown without reading registers that synchronize the ADC clock.
            cpu.AssembleBlock(code, $@"
cpsid i
movw r0, #0x0008
movt r0, #0x4004
movw r1, #0x0500
movt r1, #0x2000
movw r2, #0x801c
movt r2, #0x4000
.rept 60
nop
.endr
ldr r3, [r2]
str r3, [r1]
movs r3, #{adcDisable}
nop
str r3, [r0]
ldr r3, [r2]
str r3, [r1, #4]
.rept 130
nop
.endr
ldr r3, [r2]
str r3, [r1, #8]
b .
");
            bus.WriteDoubleWord(observations, uint.MaxValue);
            bus.WriteDoubleWord(observations + 4, uint.MaxValue);
            bus.WriteDoubleWord(observations + 8, uint.MaxValue);
            bus.WriteDoubleWord(vectors, 0x20003000);
            bus.WriteDoubleWord(vectors + 4, code | 1);
            cpu.VectorTableOffset = vectors;
            ulong? entryTime = null, irqTime = null;
            uint? beforeIrq = null, afterIrq = null;
            cpu.AddHook(code, RecordEntry);
            adc.IRQ.AddStateChangedHook(RecordIrq);
            cpu.IsHalted = false;
            try
            {
                cpu.TimeHandle.Enabled = true;
                RunFor(1_000_000);
            }
            finally
            {
                cpu.IsHalted = true;
                adc.IRQ.RemoveStateChangedHook(RecordIrq);
                cpu.RemoveHook(code, RecordEntry);
            }

            var irqDelay = irqTime - entryTime;
            if(irqDelay != expectedIrqDelay)
            {
                throw new RecoverableException($"ADC0 ADDIS IRQ falling edge expected at {expectedIrqDelay} ns after entry, got {irqDelay} ns");
            }
            Equal(beforeIrq ?? 0, 1, "the first guest DMA request observation precedes IRQ deassertion");
            Equal(afterIrq ?? 0, uint.MaxValue, "the second guest DMA request observation follows IRQ deassertion");
            Equal(bus.ReadDoubleWord(observations), 1, $"the guest sees the initial DMA request (final PC 0x{cpu.PC.RawValue:x})");
            Equal(bus.ReadDoubleWord(observations + 4), 1, "the request stays high before the shutdown handshake");
            Equal(bus.ReadDoubleWord(observations + 8), 0, "the shutdown clears the DMA request after one ADC clock without polling");
            Equal(bus.ReadDoubleWord(Control), 0, "the shutdown clears ADDIS and ADEN together");

            const uint autoOff = 1u << 22;
            bus.WriteDoubleWord(Config, dmaEnable | autoOff);
            bus.WriteDoubleWord(Control, 5);
            RunFor(30_000);
            Equal(bus.ReadDoubleWord(dmaRequests) & 1, 1, "auto-off leaves a DMA request while the result is queued");
            bus.WriteDoubleWord(Control, adcDisable);
            Equal(bus.ReadDoubleWord(dmaRequests) & 1, 0, "disabling the auto-off converter releases DMA when its FIFO is cleared");
            Equal(bus.ReadDoubleWord(Status) & Empty, Empty, "the converter has no queued results after disable");
            Console.WriteLine("ADC guest shutdown checks passed");

            void RecordEntry(ICpuSupportingGdb _, ulong __)
            {
                cpu.SyncTime();
                entryTime ??= machine.ClockSource.CurrentValue.Ticks;
            }

            void RecordIrq(bool asserted)
            {
                if(!asserted && !irqTime.HasValue)
                {
                    irqTime = machine.ClockSource.CurrentValue.Ticks;
                    beforeIrq = bus.ReadDoubleWord(observations + 4);
                    afterIrq = bus.ReadDoubleWord(observations + 8);
                }
            }
        }

        public static void CheckYuntuADCAutoOffFromCPU(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            const uint vectors = 0x20000000, code = 0x20000100, observations = 0x20000500;
            const uint autoOff = 1 << 22, adc0Interrupt = 1 << (39 - 32), pending = 0xe000e204;
            cpu.IsHalted = true;
            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            bus.WriteDoubleWord(Timing, 12);
            bus.WriteDoubleWord(Config, autoOff);
            bus.WriteDoubleWord(InterruptEnable, Ready);
            bus.WriteDoubleWord(Control, 1);
            RunFor(5_000);
            Equal(bus.ReadDoubleWord(Status) & Ready, 0, "the converter remains powered down while auto-off is set");
            Equal(bus.ReadDoubleWord(pending) & adc0Interrupt, 0, "auto-off keeps ADRDY from interrupting the guest");

            cpu.PerformanceInMips = 100;
            // Observe the NVIC so neither read synchronizes time through the ADC status register.
            cpu.AssembleBlock(code, @"
movw r0, #0x000c
movt r0, #0x4004
movw r1, #0x0500
movt r1, #0x2000
movw r2, #0xe204
movt r2, #0xe000
movs r3, #0
.rept 60
nop
.endr
str r3, [r0]
ldr r3, [r2]
str r3, [r1]
.rept 130
nop
.endr
ldr r3, [r2]
str r3, [r1, #4]
b .
");
            bus.WriteDoubleWord(observations, uint.MaxValue);
            bus.WriteDoubleWord(observations + 4, uint.MaxValue);
            bus.WriteDoubleWord(vectors, 0x20003000);
            bus.WriteDoubleWord(vectors + 4, code | 1);
            cpu.VectorTableOffset = vectors;
            cpu.IsHalted = false;
            try
            {
                RunFor(1_000_000);
            }
            finally
            {
                cpu.IsHalted = true;
            }

            Equal(bus.ReadDoubleWord(observations), 0, "clearing auto-off waits for stabilization before raising ADRDY");
            Equal(bus.ReadDoubleWord(observations + 4), adc0Interrupt, "ADRDY reaches the NVIC after startup without polling the ADC");
            Equal(bus.ReadDoubleWord(Status) & (Ready | ResultFlags), Ready | Empty, "normal readiness does not start a conversion");
            Console.WriteLine("ADC guest auto-off checks passed");
        }

        public static void CheckYuntuADCWaitFromCPU(this IMachine machine)
        {
            CheckWaitFromCPU(machine, readInstruction: "ldr", expectedResult: 0x7002b);
            machine.Reset();
            CheckWaitFromCPU(machine, readInstruction: "ldrh", expectedResult: 0x2b);
            machine.Reset();
            CheckDisableWaitFromCPU(machine);
            Console.WriteLine("ADC guest WAIT checks passed");
        }

        private static void CheckDisableWaitFromCPU(IMachine machine)
        {
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            const uint vectors = 0x20000000, code = 0x20000100, observations = 0x20000500;
            const uint fircDividedByFour = 0x00030101, sixBitResolution = 3 << 8;
            const uint continuous = 1 << 20, waitForFIFO = 1 << 21;
            const uint nvicPendingADC0 = 0xe000e204, adc0Interrupt = 1 << (39 - 32);
            cpu.IsHalted = true;
            bus.WriteDoubleWord(ClockControl, fircDividedByFour);
            bus.WriteDoubleWord(Timing, 12);
            bus.WriteDoubleWord(InterruptEnable, Overrun);
            bus.WriteDoubleWord(Config, waitForFIFO | continuous | sixBitResolution);
            bus.WriteDoubleWord(Control, 5);
            RunFor(9_000);
            Equal(bus.ReadDoubleWord(Status) & (Full | Overrun), Full, "ADC pauses without overrun while WAIT is set");

            cpu.PerformanceInMips = 100;
            // Read the NVIC latch rather than ADC_STS, which synchronizes the guest clock on every read.
            // The restarted conversion takes 22 cycles at 24 MHz, between the two delays.
            cpu.AssembleBlock(code, $@"
movw r0, #0
movt r0, #0x4004
movw r1, #0x0500
movt r1, #0x2000
ldr r2, ={nvicPendingADC0}
ldr r3, ={continuous | sixBitResolution}
.rept 60
nop
.endr
str r3, [r0, #0xc]
.rept 50
nop
.endr
ldr r3, [r2]
str r3, [r1]
.rept 60
nop
.endr
ldr r3, [r2]
str r3, [r1, #4]
b .
");
            bus.WriteDoubleWord(observations, uint.MaxValue);
            bus.WriteDoubleWord(observations + 4, uint.MaxValue);
            bus.WriteDoubleWord(vectors, 0x20003000);
            bus.WriteDoubleWord(vectors + 4, code | 1);
            cpu.VectorTableOffset = vectors;
            cpu.IsHalted = false;
            try
            {
                RunFor(1_000_000);
            }
            finally
            {
                cpu.IsHalted = true;
            }
            Equal(bus.ReadDoubleWord(observations), 0, "the ADC overrun interrupt is pending only after conversion");
            Equal(bus.ReadDoubleWord(observations + 4), adc0Interrupt,
                "clearing WAIT makes the overrun interrupt visible after the guest delay");
        }

        private static void CheckWaitFromCPU(IMachine machine, string readInstruction, uint expectedResult)
        {
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var adc = (YuntuADC)machine["sysbus.adc0"];
            const uint vectors = 0x20000000, code = 0x20000100, observations = 0x20000500;
            const uint fircDividedByFour = 0x00030101, sixBitResolution = 3 << 8;
            const uint continuous = 1 << 20, waitForFIFO = 1 << 21;
            const uint flags = Full | Overrun | EndOfConversion;
            cpu.IsHalted = true;
            bus.WriteDoubleWord(ClockControl, fircDividedByFour);
            bus.WriteDoubleWord(Timing, 12);
            bus.WriteDoubleWord(Config, waitForFIFO | continuous | sixBitResolution);
            bus.WriteByte(ChannelSelect, 7);
            adc.SetSample(7, 0xace);
            bus.WriteDoubleWord(Control, 5);
            RunFor(9_000);
            Equal(bus.ReadDoubleWord(Status) & flags, Full | EndOfConversion, "ADC waits for space in a full FIFO");

            cpu.PerformanceInMips = 100;
            // The conversion has no pending timer until a guest read frees a FIFO entry.
            cpu.AssembleBlock(code, $@"
movw r0, #0
movt r0, #0x4004
movw r1, #0x0500
movt r1, #0x2000
.rept 60
nop
.endr
{readInstruction} r2, [r0, #0x4c]
str r2, [r1]
.rept 50
nop
.endr
ldr r2, [r0]
str r2, [r1, #4]
.rept 55
nop
.endr
ldr r2, [r0]
str r2, [r1, #8]
b .
");
            bus.WriteDoubleWord(observations, uint.MaxValue);
            bus.WriteDoubleWord(observations + 4, uint.MaxValue);
            bus.WriteDoubleWord(observations + 8, uint.MaxValue);
            bus.WriteDoubleWord(vectors, 0x20003000);
            bus.WriteDoubleWord(vectors + 4, code | 1);
            cpu.VectorTableOffset = vectors;
            cpu.IsHalted = false;
            try
            {
                RunFor(1_000_000);
            }
            finally
            {
                cpu.IsHalted = true;
            }

            Equal(bus.ReadDoubleWord(observations), expectedResult, "the guest frees one FIFO entry");
            Equal(bus.ReadDoubleWord(observations + 4) & flags, 0, "the resumed conversion is pending after the short guest delay");
            Equal(bus.ReadDoubleWord(observations + 8) & flags, Full | EndOfConversion,
                "the resumed conversion refills the FIFO after the longer guest delay");
        }

        private static void CheckFifoFromCPU(IMachine machine, bool startFromReady)
        {
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var adc = (YuntuADC)machine["sysbus.adc0"];
            const uint vectors = 0x20000000, code = 0x20000100, observations = 0x20000500;
            const uint fircDividedByFour = 0x00030101, sixBitResolution = 3 << 8;
            bus.WriteDoubleWord(ClockControl, fircDividedByFour);
            bus.WriteDoubleWord(Timing, 12);
            bus.WriteDoubleWord(Config, sixBitResolution);
            bus.WriteByte(ChannelSelect, 7);
            adc.SetSample(7, 0xace);
            cpu.IsHalted = true;
            if(startFromReady)
            {
                bus.WriteDoubleWord(Control, 1);
                RunFor(600);
                Equal(bus.ReadDoubleWord(Status), Ready | Empty, "ADC is ready before the guest starts a conversion");
            }

            cpu.PerformanceInMips = 100;
            var command = startFromReady ? 4 : 5;
            var waitInstructions = startFromReady ? 45 : 95;
            // A branch-free delay exposes deadlines that the ADC control write did not publish to the scheduler.
            cpu.AssembleBlock(code, $@"
movw r0, #0
movt r0, #0x4004
movw r1, #0x0500
movt r1, #0x2000
movs r2, #{command}
str r2, [r0, #8]
ldr r2, [r0, #0x4c]
str r2, [r1]
.rept {waitInstructions}
nop
.endr
ldr r2, [r0, #0x4c]
str r2, [r1, #4]
ldr r2, [r0]
str r2, [r1, #8]
b .
");
            bus.WriteDoubleWord(observations, uint.MaxValue);
            bus.WriteDoubleWord(observations + 4, uint.MaxValue);
            bus.WriteDoubleWord(observations + 8, uint.MaxValue);
            bus.WriteDoubleWord(vectors, 0x20003000);
            bus.WriteDoubleWord(vectors + 4, code | 1);
            cpu.VectorTableOffset = vectors;
            cpu.IsHalted = false;
            try
            {
                RunFor(1_000_000);
            }
            finally
            {
                cpu.IsHalted = true;
            }

            Equal(bus.ReadDoubleWord(observations), 0, "an immediate guest FIFO read finds no result");
            Equal(bus.ReadDoubleWord(observations + 4), 0x7002b, "the guest reads the completed result without polling STS");
            Equal(bus.ReadDoubleWord(observations + 8) & ResultFlags, EndOfSequence | Empty,
                "the guest FIFO read clears EOC and leaves EOSEQ latched");
        }

        public static void CheckYuntuADCFlagClearFromCPU(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            const uint vectors = 0x20000000, code = 0x20000100, observations = 0x20000500;
            const uint flags = EndOfSequence | EndOfSampling;
            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            bus.WriteDoubleWord(Timing, 12);
            bus.WriteDoubleWord(Config, 0);
            bus.WriteDoubleWord(Control, 5);
            RunFor(3000);
            Equal(bus.ReadDoubleWord(Status) & flags, flags, "one completed sample latches EOSMP and EOSEQ");
            bus.ReadDoubleWord(ResultFifo);

            cpu.PerformanceInMips = 100;
            cpu.AssembleBlock(code, @"
movw r0, #0
movt r0, #0x4004
movw r1, #0x0500
movt r1, #0x2000
movs r2, #8
movs r3, #2
str r2, [r0]
.rept 20
nop
.endr
str r3, [r0]
.rept 20
nop
.endr
ldr r2, [r0]
str r2, [r1]
.rept 15
nop
.endr
ldr r2, [r0]
str r2, [r1, #4]
.rept 20
nop
.endr
ldr r2, [r0]
str r2, [r1, #8]
b .
");
            bus.WriteDoubleWord(vectors, 0x20003000);
            bus.WriteDoubleWord(vectors + 4, code | 1);
            cpu.VectorTableOffset = vectors;
            cpu.IsHalted = false;
            try
            {
                RunFor(1_000_000);
            }
            finally
            {
                cpu.IsHalted = true;
            }

            Equal(bus.ReadDoubleWord(observations) & flags, flags, "both flags remain visible before six active cycles");
            Equal(bus.ReadDoubleWord(observations + 4) & flags, EndOfSampling, "EOSEQ clears before the later EOSMP write takes effect");
            Equal(bus.ReadDoubleWord(observations + 8) & flags, 0, "EOSMP clears six cycles after its own write");
            Console.WriteLine("ADC guest status acknowledgements retain independent deadlines");
        }

        public static void CheckYuntuADCGuestStatusClearDeadline(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint vectors = 0x20000000, entry = 0x20000100, observations = 0x20000500;
            const uint flags = EndOfSequence | EndOfSampling;
            const ulong expectedIrqDelay = 670 + 500; // STR at instruction 67, then six clocks at 12 MHz.
            var bus = machine.SystemBus;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            var adc = (YuntuADC)machine["sysbus.adc0"];

            RunTrial(split: true);
            machine.Reset();
            RunTrial(split: false);
            Console.WriteLine("ADC guest clears both status flags at the W1C deadline");
            Environment.ExitCode = 0;

            void RunTrial(bool split)
            {
                cpu.IsHalted = true;
                bus.WriteDoubleWord(ClockControl, SIRCEnabled);
                bus.WriteDoubleWord(Timing, 12);
                bus.WriteDoubleWord(Config, 0);
                bus.WriteDoubleWord(InterruptEnable, flags);
                bus.WriteDoubleWord(Control, 5);
                RunFor(3000);
                Equal(bus.ReadDoubleWord(Status) & flags, flags, "the finished sequence latches both flags");
                Equal(adc.IRQ.IsSet ? 1u : 0u, 1, "the ADC IRQ is initially asserted");

                bus.WriteDoubleWord(vectors, 0x20003000);
                bus.WriteDoubleWord(vectors + 4, entry | 1);
                bus.WriteDoubleWord(observations, 0);
                bus.WriteDoubleWord(observations + 4, 0);
                cpu.VectorTableOffset = vectors;
                cpu.PerformanceInMips = 100;
                var beforeAcknowledge = split ? "b.n acknowledge" : "nop";
                var afterAcknowledge = split ? "b.n observe_progress" : "nop";
                cpu.AssembleBlock(entry, $@"
cpsid i
movw r0, #{Status & 0xffff}
movt r0, #{Status >> 16}
movw r1, #{observations & 0xffff}
movt r1, #{observations >> 16}
movs r2, #{flags}
.rept 60
nop
.endr
{beforeAcknowledge}
acknowledge:
str r2, [r0]
{afterAcknowledge}
observe_progress:
.rept 24
nop
.endr
str r2, [r1]
.rept 49
nop
.endr
str r2, [r1, #4]
wfi
b .");

                ulong? entryTime = null, irqTime = null;
                uint? beforeIrq = null, afterIrq = null;
                cpu.AddHook(entry, RecordEntry);
                adc.IRQ.AddStateChangedHook(RecordIrq);
                try
                {
                    cpu.IsHalted = false;
                    cpu.TimeHandle.Enabled = true;
                    RunFor(20_000);

                    var delay = irqTime - entryTime;
                    if(delay != expectedIrqDelay)
                    {
                        throw new RecoverableException($"ADC0 W1C IRQ falling edge expected at {expectedIrqDelay} ns after entry, got {delay} ns, split={split}");
                    }
                    Equal(beforeIrq ?? uint.MaxValue, flags, $"the first guest SRAM write precedes IRQ deassertion, split={split}");
                    Equal(afterIrq ?? uint.MaxValue, 0, $"the second guest SRAM write follows IRQ deassertion, split={split}");
                    Equal(bus.ReadDoubleWord(observations + 4), flags, "the guest completes the second write");
                    Equal(bus.ReadDoubleWord(Status) & (flags | EndOfConversion), EndOfConversion,
                        "ADC_STS clears the selected flags and preserves the queued result");
                }
                finally
                {
                    cpu.IsHalted = true;
                    adc.IRQ.RemoveStateChangedHook(RecordIrq);
                    cpu.RemoveHook(entry, RecordEntry);
                }

                void RecordEntry(ICpuSupportingGdb _, ulong __)
                {
                    cpu.SyncTime();
                    entryTime ??= machine.ClockSource.CurrentValue.Ticks;
                }

                void RecordIrq(bool asserted)
                {
                    if(!asserted && !irqTime.HasValue)
                    {
                        irqTime = machine.ClockSource.CurrentValue.Ticks;
                        beforeIrq = bus.ReadDoubleWord(observations);
                        afterIrq = bus.ReadDoubleWord(observations + 4);
                    }
                }
            }
        }

        public static void CheckYuntuADCStatusClearAndCIMPulse(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var adc = (YuntuADC)machine["sysbus.adc0"];
            var cim = (YuntuChipIntegration)machine["sysbus.cim"];
            const uint sequenceFlags = EndOfSequence | EndOfSampling;
            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            bus.WriteDoubleWord(Timing, 12);
            bus.WriteDoubleWord(InterruptEnable, EndOfSequence);
            bus.WriteDoubleWord(Config, 0);
            adc.SetSample(3, 0x1a9);
            adc.SetSample(7, 0x800);
            bus.WriteByte(ChannelSelect, 3);
            bus.WriteDoubleWord(Control, 5);
            RunFor(3000);
            Equal(bus.ReadDoubleWord(Status) & EndOfSequence, EndOfSequence, "first sequence completed");
            Equal(bus.ReadDoubleWord(ResultFifo), 0x301a9, "first result consumed");

            bus.WriteByte(ChannelSelect, 7);
            bus.WriteDoubleWord(Status, EndOfSequence);
            bus.WriteDoubleWord(Control, 4);
            RunFor(499);
            Equal(bus.ReadDoubleWord(Status) & (Empty | EndOfSequence), Empty | EndOfSequence,
                "old EOSEQ remains visible before six functional cycles");
            Equal(adc.IRQ.IsSet ? 1u : 0u, 1, "old IRQ remains asserted before the flag clear");
            Equal(bus.ReadDoubleWord(ResultFifo), 0x301a9, "old FIFO value remains visible before the flag clear");
            RunFor(1);
            Equal(bus.ReadDoubleWord(Status) & (Empty | EndOfSequence), Empty, "EOSEQ clears at six functional cycles");
            Equal(adc.IRQ.IsSet ? 1u : 0u, 0, "IRQ clears with EOSEQ");
            Equal(bus.ReadDoubleWord(ResultFifo), 0, "empty FIFO stops returning the previous sample");
            RunFor(1000);
            Equal(bus.ReadDoubleWord(Status) & EndOfSequence, EndOfSequence, "next sequence completed");
            Equal(bus.ReadDoubleWord(ResultFifo), 0x70800, "new result contains the new channel and data");

            bus.WriteDoubleWord(Status, EndOfSequence);
            RunFor(250);
            bus.WriteDoubleWord(Status, EndOfSampling);
            bus.WriteDoubleWord(Status, EndOfSequence);
            bus.WriteDoubleWord(ClockControl, 0);
            RunFor(1000);
            Equal(bus.ReadDoubleWord(Status) & sequenceFlags, sequenceFlags, "IPC gate pauses both flag clears");
            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            RunFor(249);
            Equal(bus.ReadDoubleWord(Status) & sequenceFlags, sequenceFlags, "both flags remain one ns before the first deadline");
            RunFor(1);
            Equal(bus.ReadDoubleWord(Status) & sequenceFlags, EndOfSampling, "the duplicate EOSEQ acknowledgement leaves its original deadline");
            RunFor(249);
            Equal(bus.ReadDoubleWord(Status) & sequenceFlags, EndOfSampling, "EOSMP remains one ns before its own deadline");
            RunFor(1);
            Equal(bus.ReadDoubleWord(Status) & sequenceFlags, 0, "EOSMP clears at its own deadline");

            RouteCIMSoftwareTriggerToADC0(bus);
            bus.WriteDoubleWord(Config, HardwareTrigger);
            bus.WriteDoubleWord(Control, 4);
            bus.WriteDoubleWord(CIMSoftwareTrigger, 1);
            Equal(bus.ReadDoubleWord(CIMSoftwareTrigger), 1, "zero-count CIM trigger is visible");
            Equal(cim.SoftwareTrigger.IsSet ? 1u : 0u, 1, "zero-count CIM trigger asserts its output");
            RunFor(2000);
            Equal(bus.ReadDoubleWord(CIMSoftwareTrigger), 0, "CIM trigger returns low");
            Equal(bus.ReadDoubleWord(Status) & EndOfSequence, EndOfSequence, "hardware trigger completed the ADC sequence");
            Equal(bus.ReadDoubleWord(ResultFifo), 0x70800, "minimum CIM pulse supplies the expected sample");

            const uint autoOff = 1u << 22;
            bus.WriteDoubleWord(Config, autoOff);
            bus.WriteByte(ChannelSelect, 3);
            bus.WriteDoubleWord(Status, EndOfSequence);
            bus.WriteDoubleWord(Control, 4);
            RunFor(499);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, Empty | EndOfSequence, "startup still exposes the old completion flag");
            Equal(bus.ReadDoubleWord(ResultFifo), 0x70800, "auto-off startup still exposes the old FIFO word");
            RunFor(1);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, Empty, "the old completion clears during stabilization");
            Equal(bus.ReadDoubleWord(ResultFifo), 0, "the stale FIFO word disappears when the flag clears");
            RunFor(2000);
            Equal(bus.ReadDoubleWord(ResultFifo), 0x301a9, "auto-off startup is followed by the new sample");
            Console.WriteLine("ADC timing checks passed");
        }

        public static void CheckYuntuADCTriggerClockInDeepSleep(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var adc0 = (YuntuADC)machine["sysbus.adc0"];
            var adc1 = (YuntuADC)machine["sysbus.adc1"];
            var tmu = (YuntuTriggerMux)machine["sysbus.tmu"];
            var power = (YuntuPowerController)machine["sysbus.pcu"];
            var clock = (YuntuSystemClock)machine["sysbus.scu"];
            const uint adc1Offset = 0x1000, adc1TMUTriggerSource = 0x40048010, sircControl = 0x4007c014;
            const int tmuSource = 63;
            bus.WriteDoubleWord(sircControl, 1 << 1);
            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            bus.WriteDoubleWord(ClockControl + 4, SIRCEnabled);
            bus.WriteDoubleWord(TMUClockControl, 1);
            bus.WriteDoubleWord(CIMControl, 0x90001); // ADC0: bus sync. ADC1: functional sync.
            bus.WriteDoubleWord(TMUADC0TriggerSource, tmuSource);
            bus.WriteDoubleWord(adc1TMUTriggerSource, tmuSource);

            void Configure(uint offset, byte channel)
            {
                bus.WriteDoubleWord(Timing + offset, 12);
                bus.WriteDoubleWord(Config + offset, HardwareTrigger);
                bus.WriteByte(ChannelSelect + offset, channel);
                bus.WriteDoubleWord(Control + offset, 1);
            }

            adc0.SetSample(3, 0x123);
            adc1.SetSample(2, 0x456);
            Configure(0, 3);
            Configure(adc1Offset, 2);
            RunFor(2000);
            bus.WriteDoubleWord(Control, 4);
            bus.WriteDoubleWord(Control + adc1Offset, 4);
            tmu.OnGPIO(tmuSource, true);
            RunFor(10);
            tmu.OnGPIO(tmuSource, false);
            power.OnGPIO(0, true);
            Equal((uint)clock.FastBusFrequency, 0, "DeepSleep stops the bus clock");
            Equal((uint)clock.SourceFrequency(2), 12_000_000, "SIRC remains available in DeepSleep");

            RunFor(1406);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, Empty, "bus-synchronized ADC0 remains suspended");
            Equal(bus.ReadDoubleWord(Status + adc1Offset) & ResultFlags, Empty, "ADC1 conversion remains pending at 1416 ns");
            RunFor(1);
            Equal(bus.ReadDoubleWord(Status + adc1Offset) & ResultFlags, EndOfSequence | EndOfConversion,
                "functional synchronization and conversion finish at 1417 ns in DeepSleep");
            Equal(bus.ReadDoubleWord(ResultFifo + adc1Offset), 0x20456, "ADC1 result retains its channel and data");
            Equal(bus.ReadDoubleWord(Status) & ConversionFlags, Empty, "ADC0 has yet to start sampling");

            power.OnGPIO(0, false);
            RunFor(2000);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, EndOfSequence | EndOfConversion,
                "restoring the bus lets ADC0 finish its queued trigger");
            Equal(bus.ReadDoubleWord(ResultFifo), 0x30123, "ADC0 delivers the original triggered result");
            Equal(bus.ReadDoubleWord(Status + adc1Offset) & ResultFlags, Empty | EndOfSequence,
                "bus wake does not replay ADC1's completed trigger");
            Console.WriteLine("ADC DeepSleep trigger clock checks passed");
        }

        public static void CheckYuntuADCIRQWakeFromDeepSleep(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var cpu = (CortexM)machine["sysbus.cpu"];
            var nvic = (YuntuNVIC)machine["sysbus.nvic"];
            var pcu = (YuntuPowerController)machine["sysbus.pcu"];
            var scu = (YuntuSystemClock)machine["sysbus.scu"];
            var gpio = (YuntuGPIO)machine["sysbus.gpiob"];
            var tmu = (YuntuTriggerMux)machine["sysbus.tmu"];
            var adc = (YuntuADC)machine["sysbus.adc0"];
            const uint vectors = 0x20000000, entry = 0x20001000, handler = 0x20001100, results = 0x20002000;
            const uint powerControl = 0x4007e00c, wakeModuleEnable = 0x40062028, nvicEnable = 0xe000e104;
            const uint sircControl = 0x4007c014, retainSircInDeepSleep = 1u << 1;
            const uint pctrlPB5 = 0x40013014, pb5TMUInput = 6u << 8, tmuInput0 = 2;
            const uint functionalTrigger = 0x00020001, adcIRQ = 39, adcException = 16 + adcIRQ;
            const uint sample = 0x523;
            const byte sampleChannel = 3;
            const int triggerPin = 5, tmuADC0Output = 12;

            cpu.IsHalted = true;
            gpio.OnGPIO(triggerPin, false);
            bus.WriteDoubleWord(powerControl, 0);
            bus.WriteDoubleWord(wakeModuleEnable, 0);
            bus.WriteDoubleWord(sircControl, retainSircInDeepSleep);
            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            bus.WriteDoubleWord(TMUClockControl, 1);
            bus.WriteDoubleWord(pctrlPB5, pb5TMUInput);
            bus.WriteDoubleWord(TMUADC0TriggerSource, tmuInput0);
            bus.WriteDoubleWord(CIMControl, functionalTrigger);
            bus.WriteDoubleWord(Timing, 12);
            bus.WriteDoubleWord(Config, HardwareTrigger);
            bus.WriteByte(ChannelSelect, sampleChannel);
            bus.WriteDoubleWord(InterruptEnable, EndOfSequence);
            adc.SetSample(sampleChannel, sample);
            bus.WriteDoubleWord(Control, 5);
            RunFor(2000);

            bus.WriteDoubleWord(vectors, 0x20003000);
            bus.WriteDoubleWord(vectors + 4, entry | 1);
            bus.WriteDoubleWord(vectors + adcException * sizeof(uint), handler | 1);
            for(var offset = 0u; offset < 16; offset += sizeof(uint))
            {
                bus.WriteDoubleWord(results + offset, 0);
            }
            // Portable TLib treats a branch to itself as another WFI.
            cpu.AssembleBlock(entry, $@"
ldr r0, =0xe000ed10
movs r1, #4
str r1, [r0]
dsb sy
isb sy
wfi
ldr r0, ={results}
movs r1, #1
str r1, [r0]
awake:
nop
b.n awake");
            // Mask EOSEQ before returning because its W1C acknowledgement is asynchronous.
            cpu.AssembleBlock(handler, $@"
ldr r0, ={ADC0}
ldr r2, ={results}
ldr r1, [r0]
str r1, [r2, #4]
mrs r1, ipsr
str r1, [r2, #8]
ldr r1, [r0, #0x4c]
str r1, [r2, #12]
movs r1, #0
str r1, [r0, #4]
movs r1, #{EndOfSequence}
str r1, [r0]
bx lr");
            bus.WriteDoubleWord(nvicEnable, 1u << (int)(adcIRQ - 32));
            cpu.VectorTableOffset = vectors;
            cpu.PerformanceInMips = 10;

            var resets = 0;
            void CountReset(IMachine _) => resets++;
            machine.MachineReset += CountReset;
            try
            {
                machine.ScheduleAction(TimeInterval.FromMicroseconds(20u), _ => { });
                cpu.IsHalted = false;
                cpu.TimeHandle.Enabled = true;
                RunFor(100_000);
                Equal(nvic.InDeepSleep.IsSet && !pcu.IsPowerDown && scu.SlowBusFrequency == 0 ? 1u : 0u, 1,
                    "the guest reaches DeepSleep before the ADC trigger");
                Equal((uint)scu.SourceFrequency(2), 12_000_000, "SIRC still clocks ADC0 in DeepSleep");
                Equal(tmu.Connections[tmuADC0Output].IsSet ? 1u : 0u, 0, "the PB5 route is low before the trigger");
                Equal(bus.ReadDoubleWord(Status) & ResultFlags, Empty, "ADC0 has no result before the DeepSleep trigger");
                Equal(bus.ReadDoubleWord(results), 0, "the guest has yet to resume after WFI");

                gpio.OnGPIO(triggerPin, true);
                Equal(tmu.Connections[tmuADC0Output].IsSet ? 1u : 0u, 1, "PB5 reaches the ADC0 trigger through TMU in DeepSleep");
                RunFor(20_000);
                gpio.OnGPIO(triggerPin, false);

                Equal((uint)resets, 0, "ADC0 wakes the guest without reset");
                Equal(bus.ReadDoubleWord(wakeModuleEnable), 0, "the ADC interrupt wakes independently of WKU");
                Equal(bus.ReadDoubleWord(results + 4) & ResultFlags, EndOfSequence | EndOfConversion,
                    "the guest handler sees EOSEQ and a queued result");
                Equal(bus.ReadDoubleWord(results + 8), adcException, "the guest handles ADC0 IRQ39");
                Equal(bus.ReadDoubleWord(results + 12), ((uint)sampleChannel << 16) | sample, "the handler reads the tagged ADC sample");
                Equal(bus.ReadDoubleWord(results), 1, "guest execution continues after WFI");
                Equal(bus.ReadDoubleWord(Status) & ResultFlags, Empty, "the handler drains FIFO and acknowledges EOSEQ");
                Equal(adc.IRQ.IsSet ? 1u : 0u, 0, "the ADC IRQ is deasserted after service");
                Equal(nvic.InDeepSleep.IsSet || scu.SlowBusFrequency == 0 ? 1u : 0u, 0, "the CPU stays awake with the bus running after ADC0 service");
            }
            finally
            {
                cpu.IsHalted = true;
                machine.MachineReset -= CountReset;
            }
            Console.WriteLine("ADC0 IRQ39 resumes the guest from DeepSleep");
        }

        public static void CheckYuntuADCTriggerInStandby(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var adc = (YuntuADC)machine["sysbus.adc0"];
            var portB = (YuntuGPIO)machine["sysbus.gpiob"];
            var tmu = (YuntuTriggerMux)machine["sysbus.tmu"];
            var power = (YuntuPowerController)machine["sysbus.pcu"];
            var clock = (YuntuSystemClock)machine["sysbus.scu"];
            const uint fircControl = 0x4007c010, sircControl = 0x4007c014, powerControl = 0x4007e00c;
            const uint retainFircInDeepSleep = 1u << 1;
            const uint retainSirc = (1u << 1) | (1u << 2), standby = 3;
            const uint functionalTrigger = 0x20001, armed = 5;
            const uint pinControlB = 0x40013000, tmuInputFunction = 6u << 8, tmuInput0 = 2;
            const int pin = 5, adc0Trigger = 12;

            void TriggerConversion()
            {
                portB.OnGPIO(pin, true);
                RunFor(100);
                portB.OnGPIO(pin, false);
                RunFor(2000);
            }

            var activeBusFrequency = (uint)clock.FastBusFrequency;
            portB.OnGPIO(pin, false);
            bus.WriteDoubleWord(pinControlB + 4 * pin, tmuInputFunction);
            bus.WriteDoubleWord(TMUClockControl, 1);
            bus.WriteDoubleWord(TMUADC0TriggerSource, tmuInput0);
            bus.WriteDoubleWord(fircControl, retainFircInDeepSleep);
            bus.WriteDoubleWord(sircControl, retainSirc);
            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            bus.WriteDoubleWord(CIMControl, functionalTrigger);
            bus.WriteDoubleWord(Timing, 12);
            bus.WriteDoubleWord(Config, HardwareTrigger);
            bus.WriteByte(ChannelSelect, 3);
            adc.SetSample(3, 0x123);
            bus.WriteDoubleWord(Control, armed);
            RunFor(2000);

            power.OnGPIO(0, true);
            Equal((uint)clock.FastBusFrequency, 0, "the fast bus has stopped before the DeepSleep trigger");
            Equal((uint)clock.SourceFrequency(1), 96_000_000, "DeepSleep retains FIRC");
            Equal((uint)clock.SourceFrequency(2), 12_000_000, "SIRC is running in DeepSleep");
            TriggerConversion();
            Equal(bus.ReadDoubleWord(Status) & ConversionFlags, EndOfSampling | EndOfSequence | EndOfConversion,
                "a new functional trigger completes sampling and conversion in DeepSleep");
            Equal(bus.ReadDoubleWord(ResultFifo), 0x30123, "DeepSleep supplies the triggered sample");
            power.OnGPIO(0, false);

            bus.WriteDoubleWord(Status, EndOfSampling | EndOfSequence);
            RunFor(600);
            Equal(bus.ReadDoubleWord(Status) & ConversionFlags, Empty, "only an empty FIFO remains after acknowledgement");
            bus.WriteDoubleWord(Control, armed);
            bus.WriteDoubleWord(powerControl, standby);
            power.OnGPIO(0, true);
            Equal((uint)clock.FastBusFrequency, 0, "the fast bus has stopped before the Standby trigger");
            Equal((uint)clock.SourceFrequency(1), 0, "Standby stops FIRC");
            Equal((uint)clock.SourceFrequency(2), 12_000_000, "SIRC is still running in Standby");
            portB.OnGPIO(pin, true);
            Equal(tmu.Connections[adc0Trigger].IsSet ? 1u : 0, 1, "TMU routes the new PB5 edge in Standby");
            RunFor(2000);
            Equal(bus.ReadDoubleWord(Status) & ConversionFlags, Empty, "the Standby trigger leaves the FIFO and flags untouched");

            power.OnGPIO(0, false);
            Equal((uint)clock.FastBusFrequency, activeBusFrequency, "the fast bus resumes after Standby");
            RunFor(2000);
            Equal(bus.ReadDoubleWord(Status) & ConversionFlags, Empty, "waking from Standby does not replay the held trigger");
            portB.OnGPIO(pin, false);
            adc.SetSample(3, 0x456);
            TriggerConversion();
            Equal(bus.ReadDoubleWord(Status) & ConversionFlags, EndOfSampling | EndOfSequence | EndOfConversion,
                "a fresh trigger after Standby completes normally");
            Equal(bus.ReadDoubleWord(ResultFifo), 0x30456, "the FIFO contains the fresh sample");

            bus.WriteDoubleWord(Status, EndOfSequence);
            RunFor(250);
            power.OnGPIO(0, true);
            RunFor(2000);
            Equal(bus.ReadDoubleWord(Status) & EndOfSequence, EndOfSequence, "Standby freezes the pending status acknowledgement");
            power.OnGPIO(0, false);
            RunFor(249);
            Equal(bus.ReadDoubleWord(Status) & EndOfSequence, EndOfSequence, "one ns remains before the resumed acknowledgement");
            RunFor(1);
            Equal(bus.ReadDoubleWord(Status) & EndOfSequence, 0, "six active SIRC cycles complete the acknowledgement");
            CheckStandbyAtConversionDeadline(machine);
            CheckStandbyCompletionTrigger(machine);
            Console.WriteLine("ADC Standby trigger checks passed");
        }

        private static void CheckStandbyAtConversionDeadline(IMachine machine)
        {
            machine.Reset();
            ((CortexM)machine["sysbus.cpu"]).IsHalted = true;
            var bus = machine.SystemBus;
            var power = (YuntuPowerController)machine["sysbus.pcu"];
            var adc0 = (YuntuADC)machine["sysbus.adc0"];
            var adc1 = (YuntuADC)machine["sysbus.adc1"];
            const uint sircControl = 0x4007c014, powerControl = 0x4007e00c, standby = 3, retainSirc = 1u << 2;
            const uint stride = 0x1000, oneMHz = 0xb0c, enableAndStart = 5;
            uint completions = 0;
            bus.WriteDoubleWord(sircControl, retainSirc);
            bus.WriteDoubleWord(powerControl, standby);
            adc0.SetSample(3, 0x123);
            adc1.SetSample(3, 0x456);
            for(uint index = 0; index < 2; index++)
            {
                bus.WriteDoubleWord(ClockControl + index * 4, SIRCEnabled);
                bus.WriteDoubleWord(Timing + index * stride, oneMHz);
                bus.WriteDoubleWord(Config + index * stride, 0);
                bus.WriteByte(ChannelSelect + index * stride, 3);
                bus.WriteDoubleWord(Control + index * stride, enableAndStart);
            }
            adc0.ConversionComplete.AddStateChangedHook(OnCompletion);
            adc1.ConversionComplete.AddStateChangedHook(OnCompletion);
            try
            {
                RunFor(28_000);
                Equal(completions, 1, "only the first result is published before Standby");
                Equal((bus.ReadDoubleWord(Status) ^ bus.ReadDoubleWord(Status + stride)) & ResultFlags,
                    EndOfSequence | EndOfConversion | Empty, "exactly one FIFO has a completed sample");
                adc0.SetSample(3, 0);
                adc1.SetSample(3, 0);
                RunFor(20_000);
                Equal(completions, 1, "the queued completion cannot signal COCO during Standby");
                power.OnGPIO(0, false);
                Equal(completions, 2, "wake publishes the held result without repeating the conversion");
                Equal(bus.ReadDoubleWord(ResultFifo), 0x30123, "ADC0 preserves the pre-Standby sample");
                Equal(bus.ReadDoubleWord(ResultFifo + stride), 0x30456, "ADC1 preserves the pre-Standby sample");
                RunFor(12_000);
                Equal(completions, 2, "wake does not restart a full SAR interval");
            }
            finally
            {
                adc0.ConversionComplete.RemoveStateChangedHook(OnCompletion);
                adc1.ConversionComplete.RemoveStateChangedHook(OnCompletion);
            }

            void OnCompletion(bool asserted)
            {
                // Both timers have expired. Enter Standby before the other ADC receives its callback.
                if(asserted && ++completions == 1) power.OnGPIO(0, true);
            }
        }

        private static void CheckStandbyCompletionTrigger(IMachine machine)
        {
            machine.Reset();
            ((CortexM)machine["sysbus.cpu"]).IsHalted = true;
            var bus = machine.SystemBus;
            var power = (YuntuPowerController)machine["sysbus.pcu"];
            var clock = (YuntuSystemClock)machine["sysbus.scu"];
            const uint sircControl = 0x4007c014, powerControl = 0x4007e00c, standby = 3, retainSirc = 1u << 2;
            const uint adc1Offset = 0x1000, adc1TMUTriggerSource = 0x40048010, adc0COCO = 30;
            const uint adc1FunctionalTrigger = 0x80001, oneMHz = 0xb0c, enableAndStart = 5;
            const uint descriptor = 0x40008400, dmaStart = 0x40008020, source = 0x20000400, destination = 0x20000500;
            const uint wordTransfers = 0x02020004, fourCycleWait = 2u << 4;
            bus.WriteDoubleWord(sircControl, retainSirc);
            bus.WriteDoubleWord(powerControl, standby);
            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            bus.WriteDoubleWord(ClockControl + 4, SIRCEnabled);
            bus.WriteDoubleWord(TMUClockControl, 1);
            bus.WriteDoubleWord(adc1TMUTriggerSource, adc0COCO);
            bus.WriteDoubleWord(CIMControl, adc1FunctionalTrigger);
            bus.WriteDoubleWord(Timing, oneMHz);
            bus.WriteDoubleWord(Timing + adc1Offset, 12);
            bus.WriteDoubleWord(Config, 0);
            bus.WriteDoubleWord(Config + adc1Offset, HardwareTrigger);
            bus.WriteByte(ChannelSelect + adc1Offset, 3);
            ((YuntuADC)machine["sysbus.adc1"]).SetSample(3, 0x456);
            bus.WriteDoubleWord(Control + adc1Offset, enableAndStart);
            bus.WriteDoubleWord(Control, enableAndStart);

            // Two DMA waits at 48 MHz postpone the PCU acknowledgement to ADC0's 28 us deadline.
            bus.WriteDoubleWord(DMAClockControl, 1);
            bus.WriteDoubleWord(descriptor, source);
            bus.WriteDoubleWord(descriptor + 4, wordTransfers);
            bus.WriteDoubleWord(descriptor + 8, 4);
            bus.WriteDoubleWord(descriptor + 0x10, destination);
            bus.WriteDoubleWord(descriptor + 0x14, 0x00010004);
            bus.WriteDoubleWord(descriptor + 0x1c, 0x00010000 | fourCycleWait);
            RunFor(28_000 - 167);
            bus.WriteDoubleWord(dmaStart, 1);
            power.OnGPIO(0, true);
            RunFor(166);
            Equal(clock.FastBusFrequency != 0 ? 1u : 0u, 1, "the DMA still holds off Standby");
            RunFor(1);
            Equal((uint)clock.FastBusFrequency, 0, "DMA completion admits Standby at ADC0's deadline");
            RunFor(2_000);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, Empty, "ADC0 retains its completion in Standby");
            power.OnGPIO(0, false);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, EndOfConversion | EndOfSequence, "ADC0 publishes COCO on wake");
            RunFor(1_416);
            Equal(bus.ReadDoubleWord(Status + adc1Offset) & ResultFlags, Empty, "ADC1 still needs its last SIRC tick");
            RunFor(1);
            Equal(bus.ReadDoubleWord(ResultFifo + adc1Offset), 0x30456, "ADC0 COCO reaches ADC1 through the TMU on wake");
        }

        public static void CheckYuntuADCBusTriggerClock(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var adc = (YuntuADC)machine["sysbus.adc0"];
            var tmu = (YuntuTriggerMux)machine["sysbus.tmu"];
            const uint clockDividers = 0x4007c004, coreAndBusDividedBySix = 0x00050501;
            const int triggerSource = 63;
            bus.WriteDoubleWord(clockDividers, coreAndBusDividedBySix);
            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            RouteCIMSoftwareTriggerToADC0(bus);
            bus.WriteDoubleWord(Timing, 12);
            bus.WriteDoubleWord(Sampling, 1);
            bus.WriteDoubleWord(Config, HardwareTrigger);
            bus.WriteByte(ChannelSelect, 3);
            adc.SetSample(3, 0x523);
            bus.WriteDoubleWord(Control, 5);
            RunFor(2000);

            // FIRC / 6 / 6 takes 375 ns per bus cycle. The ADC runs from 12 MHz SIRC.
            tmu.OnGPIO(triggerSource, true);
            tmu.OnGPIO(triggerSource, false);
            RunFor(125);
            bus.WriteDoubleWord(ClockControl, SIRCEnabled & ~1u);
            bus.WriteDoubleWord(Timing, 0x10c); // Double the ADC prescaler during bus synchronization.
            RunFor(5000);
            Equal(bus.ReadDoubleWord(Status) & ConversionFlags, Empty, "ADC gate holds the pending bus trigger");
            bus.WriteDoubleWord(ClockControl, SIRCEnabled);

            // The bus needs another 250 ns, followed by 500 ns of sampling at SIRC / 2.
            RunFor(749);
            Equal(bus.ReadDoubleWord(Status) & ConversionFlags, Empty, "sampling is pending one ns before the exact deadline");
            RunFor(1);
            Equal(bus.ReadDoubleWord(Status) & ConversionFlags, Empty | EndOfSampling,
                "the bus divider and gate preserve the exact sampling deadline");
            RunFor(1999);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, Empty, "the functional clock still governs conversion time");
            RunFor(1);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, EndOfConversion | EndOfSequence, "ADC completes at the functional clock deadline");
            Equal(bus.ReadDoubleWord(ResultFifo), 0x30523, "the pending trigger completes its original conversion once");
            Console.WriteLine("ADC exact bus trigger clock checks passed");
        }

        public static void CheckYuntuADCSynchronizedTriggerAtConversionEnd(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var adc = (YuntuADC)machine["sysbus.adc0"];
            const uint clockDividers = 0x4007c004, coreAndBusDividedBySix = 0x00050501;
            const uint twoChannels = 1 << 24, discontinuous = 1 << 23;
            bus.WriteDoubleWord(clockDividers, coreAndBusDividedBySix);
            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            RouteCIMSoftwareTriggerToADC0(bus);
            bus.WriteDoubleWord(Timing, 12);
            bus.WriteDoubleWord(Sampling, 0);
            bus.WriteDoubleWord(Config, twoChannels | discontinuous | HardwareTrigger);
            bus.WriteDoubleWord(ChannelSelect, 0x0703);
            adc.SetSample(3, 0x345);
            adc.SetSample(7, 0x678);
            bus.WriteDoubleWord(Control, 5);
            RunFor(2000);

            // The one-cycle CIM pulse falls just as the bus synchronizer is due.
            RearmAtTriggerDeadline(replacePulse: false);
            RunFor(2_000);
            Equal(bus.ReadDoubleWord(Status) & ConversionFlags, Empty, "ADSTOP cancels the queued trigger even after ADSTART");

            RearmAtTriggerDeadline(replacePulse: true);
            RunFor(541);
            Equal(bus.ReadDoubleWord(Status) & ConversionFlags, Empty, "the replacement pulse needs its own synchronization cycle");
            RunFor(1);
            Equal(bus.ReadDoubleWord(Status) & ConversionFlags, Empty | EndOfSampling,
                "the replacement pulse finishes sampling after 375 ns of synchronization and two SIRC cycles");
            RunFor(58);
            bus.WriteDoubleWord(CIMSoftwareTrigger, 1);
            RunFor(800);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, Empty, "the first slot is still converting when the third raw pulse arrives");
            bus.WriteDoubleWord(CIMSoftwareTrigger, 1);

            // The 375 ns bus synchronizer delivers these three pulses at 375, 975 and 1775 ns.
            // The 12 MHz converter finishes the first slot at 1542 ns, so only the first and third pulses can start a slot.
            RunFor(200);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, EndOfConversion, "the first slot completes before the last pulse reaches the ADC");
            Equal(bus.ReadDoubleWord(ResultFifo), 0x30345, "the first trigger converts channel 3");
            RunFor(1200);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, Empty, "the pulse synchronized while busy did not queue a conversion");
            RunFor(300);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, EndOfConversion | EndOfSequence,
                "a pulse synchronized after the first conversion completes can start channel 7");
            Equal(bus.ReadDoubleWord(ResultFifo), 0x70678, "the late synchronized trigger converts channel 7");
            RunFor(1500);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, Empty | EndOfSequence, "the pulse synchronized while busy adds no result");
            Console.WriteLine("ADC synchronized trigger at conversion end checks passed");

            void RearmAtTriggerDeadline(bool replacePulse)
            {
                const uint stop = 8, start = 4;
                var source = ((YuntuChipIntegration)machine["sysbus.cim"]).SoftwareTrigger;
                var rearmed = false;
                source.AddStateChangedHook(Rearm);
                try
                {
                    bus.WriteDoubleWord(CIMSoftwareTrigger, 1);
                    RunFor(375);
                    Equal(rearmed ? 1u : 0u, 1, "the falling edge rearms ADC0 at the original synchronization deadline");
                }
                finally
                {
                    source.RemoveStateChangedHook(Rearm);
                }

                void Rearm(bool high)
                {
                    if(high) return;
                    rearmed = true;
                    bus.WriteDoubleWord(Control, stop);
                    bus.WriteDoubleWord(Control, start);
                    if(replacePulse) bus.WriteDoubleWord(CIMSoftwareTrigger, 1);
                }
            }
        }

        public static void CheckYuntuADCConversionCompleteFeedback(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var adc = (YuntuADC)machine["sysbus.adc0"];
            const uint adc0ConversionCompleteSource = 30, cimSoftwareTriggerSource = 63;
            const uint functionalTrigger = 0x20001, twoChannels = 1 << 24, discontinuous = 1 << 23;
            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            RouteCIMSoftwareTriggerToADC0(bus);
            bus.WriteDoubleWord(CIMControl, functionalTrigger);
            bus.WriteDoubleWord(TMUADC0TriggerSource, cimSoftwareTriggerSource | (adc0ConversionCompleteSource << 8));
            bus.WriteDoubleWord(Timing, 12);
            bus.WriteDoubleWord(Sampling, 0);
            bus.WriteDoubleWord(Config, twoChannels | discontinuous | HardwareTrigger);
            bus.WriteDoubleWord(ChannelSelect, 0x0703);
            adc.SetSample(3, 0x345);
            adc.SetSample(7, 0x678);
            bus.WriteDoubleWord(Control, 5);
            RunFor(2000);

            bus.WriteDoubleWord(CIMSoftwareTrigger, 1);
            RunFor(1250);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, EndOfConversion, "CIM converts the first discontinuous slot");
            Equal(bus.ReadDoubleWord(ResultFifo), 0x30345, "the first result belongs to channel 3");
            RunFor(100);
            bus.WriteDoubleWord(TMUADC0TriggerSource, cimSoftwareTriggerSource);
            RunFor(1149);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, Empty, "the feedback result is pending at 2499 ns");
            RunFor(1);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, EndOfConversion | EndOfSequence,
                "COCO feedback reaches ADC0 through the functional synchronizer and completes the second slot");
            Equal(bus.ReadDoubleWord(ResultFifo), 0x70678, "the feedback result belongs to channel 7");
            RunFor(2000);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, Empty | EndOfSequence, "disconnecting feedback leaves only the two requested results");

            CheckConcurrentConversionReplacement(machine, clockStopped: false);
            CheckConcurrentConversionReplacement(machine, clockStopped: true);
            Console.WriteLine("ADC conversion-complete feedback checks passed");
        }

        private static void CheckConcurrentConversionReplacement(IMachine machine, bool clockStopped)
        {
            machine.Reset();
            ((CortexM)machine["sysbus.cpu"]).IsHalted = true;
            var bus = machine.SystemBus;
            var adc0 = (YuntuADC)machine["sysbus.adc0"];
            var adc1 = (YuntuADC)machine["sysbus.adc1"];
            const uint adcAddressStride = 0x1000, adcClockStride = 4, disable = 2, enableAndStart = 5, busClockOnly = 1;
            const uint oneMHzWithTwelveStartupCycles = 0xb0c, observedFlags = Ready | ResultFlags;
            const byte input = 3;
            uint? replaced = null;

            Configure(0, adc0);
            Configure(1, adc1);
            adc0.ConversionComplete.AddStateChangedHook(ReplaceADC1);
            adc1.ConversionComplete.AddStateChangedHook(ReplaceADC0);
            try
            {
                bus.WriteDoubleWord(Control, enableAndStart);
                bus.WriteDoubleWord(Control + adcAddressStride, enableAndStart);
                RunFor(27_999);
                Equal(replaced ?? uint.MaxValue, uint.MaxValue, "both conversions are still pending one ns before their common deadline");
                RunFor(1);
            }
            finally
            {
                adc0.ConversionComplete.RemoveStateChangedHook(ReplaceADC1);
                adc1.ConversionComplete.RemoveStateChangedHook(ReplaceADC0);
            }
            var replacementIndex = replaced ?? throw new RecoverableException("neither ADC completed at the common deadline");
            var replacementOffset = replacementIndex * adcAddressStride;
            var status = Status + replacementOffset;
            Equal(bus.ReadDoubleWord(status) & observedFlags, Empty,
                $"the previous callback leaves the replacement in startup, clockStopped={clockStopped}");

            if(clockStopped)
            {
                RunFor(30_000);
                Equal(bus.ReadDoubleWord(status) & observedFlags, Empty, "startup remains pending while the functional clock is stopped");
                bus.WriteDoubleWord(ClockControl + replacementIndex * adcClockStride, SIRCEnabled);
            }
            RunFor(11_999);
            Equal(bus.ReadDoubleWord(status) & observedFlags, Empty, "the replacement requires the full startup interval");
            RunFor(1);
            Equal(bus.ReadDoubleWord(status) & observedFlags, Ready | Empty, "the new conversion starts at its own deadline");
            RunFor(16_000);
            Equal(bus.ReadDoubleWord(ResultFifo + replacementOffset), 0x30456, "the FIFO contains the replacement sample");
            Equal(bus.ReadDoubleWord(status) & ResultFlags, Empty | EndOfSequence, "the FIFO contains exactly one new result");

            void Configure(uint adcIndex, YuntuADC adc)
            {
                var offset = adcIndex * adcAddressStride;
                bus.WriteDoubleWord(ClockControl + adcIndex * adcClockStride, SIRCEnabled);
                bus.WriteDoubleWord(Timing + offset, oneMHzWithTwelveStartupCycles);
                bus.WriteDoubleWord(Config + offset, 0);
                bus.WriteByte(ChannelSelect + offset, input);
                adc.SetSample(input, 0x123);
            }

            void ReplaceADC0(bool asserted) => Replace(asserted, 0, adc0);
            void ReplaceADC1(bool asserted) => Replace(asserted, 1, adc1);

            void Replace(bool asserted, uint adcIndex, YuntuADC target)
            {
                if(!asserted || replaced.HasValue)
                {
                    return;
                }
                // The first callback changes the other ADC while its expiry is already queued.
                replaced = adcIndex;
                var offset = adcIndex * adcAddressStride;
                bus.WriteDoubleWord(Control + offset, disable);
                if(clockStopped)
                {
                    bus.WriteDoubleWord(ClockControl + adcIndex * adcClockStride, busClockOnly);
                }
                target.SetSample(input, 0x456);
                bus.WriteDoubleWord(Control + offset, enableAndStart);
            }
        }

        public static void CheckYuntuADCWatchdogFeedback(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var adc = (YuntuADC)machine["sysbus.adc0"];
            const uint adc0WatchdogSource = 31, cimSoftwareTriggerSource = 63;
            const uint functionalTrigger = 0x20001, twoChannels = 1 << 24, discontinuous = 1 << 23;
            const uint watchdogEnable = 1 << 7, singleChannel = 1 << 6;
            const uint statusMask = ResultFlags | WatchdogFlag;
            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            RouteCIMSoftwareTriggerToADC0(bus);
            bus.WriteDoubleWord(CIMControl, functionalTrigger);
            bus.WriteDoubleWord(TMUADC0TriggerSource, cimSoftwareTriggerSource | (adc0WatchdogSource << 8));
            bus.WriteDoubleWord(Timing, 12);
            bus.WriteDoubleWord(Sampling, 0);
            bus.WriteDoubleWord(Config, twoChannels | discontinuous | HardwareTrigger);
            bus.WriteDoubleWord(ChannelSelect, 0x0703);
            bus.WriteDoubleWord(WatchdogControl, watchdogEnable | singleChannel | 3);
            bus.WriteDoubleWord(WatchdogThreshold, 0x08000100);
            adc.SetSample(3, 0x900);
            adc.SetSample(7, 0x678);
            bus.WriteDoubleWord(Control, 5);
            RunFor(2000);

            bus.WriteDoubleWord(CIMSoftwareTrigger, 1);
            RunFor(1250);
            Equal(bus.ReadDoubleWord(Status) & statusMask, EndOfConversion | WatchdogFlag,
                "CIM samples channel 3 above the watchdog threshold");
            Equal(adc.IRQ.IsSet ? 1u : 0u, 0, "watchdog IRQ is masked for the feedback test");
            Equal(bus.ReadDoubleWord(ResultFifo), 0x30900, "the watchdog leaves the first result in the FIFO");
            bus.WriteDoubleWord(Status, WatchdogFlag);
            RunFor(1250);
            Equal(bus.ReadDoubleWord(Status) & statusMask, EndOfConversion | EndOfSequence,
                "AWD feedback starts the next discontinuous slot through the TMU");
            Equal(bus.ReadDoubleWord(ResultFifo), 0x70678, "the watchdog feedback result belongs to channel 7");
            RunFor(2000);
            Equal(bus.ReadDoubleWord(Status) & statusMask, Empty | EndOfSequence, "the second slot does not retrigger the watchdog");
            CheckResetDuringWatchdogFeedback(machine);
            Console.WriteLine("ADC watchdog feedback checks passed");
        }

        private static void CheckResetDuringWatchdogFeedback(IMachine machine)
        {
            var bus = machine.SystemBus;
            var adc0 = (YuntuADC)machine["sysbus.adc0"];
            var adc1 = (YuntuADC)machine["sysbus.adc1"];
            const uint adc1Offset = 0x1000, adc0CocoSource = 30, adc1FunctionalTrigger = (2u << 18) | 1;
            const uint watchdogEnable = 1 << 7, singleChannel = 1 << 6;
            const byte sourceChannel = 3, targetChannel = 7;
            uint watchdogEdges = 0;

            void ResetADC0OnFirstWatchdog(bool high)
            {
                if(high && ++watchdogEdges == 1)
                {
                    bus.WriteDoubleWord(ClockControl, SIRCEnabled | SoftwareReset);
                }
            }

            void StartADC0()
            {
                bus.WriteDoubleWord(ClockControl, SIRCEnabled);
                bus.WriteDoubleWord(Timing, 12);
                bus.WriteDoubleWord(Sampling, 0);
                bus.WriteDoubleWord(Config, 0);
                bus.WriteByte(ChannelSelect, sourceChannel);
                bus.WriteDoubleWord(WatchdogControl, watchdogEnable | singleChannel | sourceChannel);
                bus.WriteDoubleWord(WatchdogThreshold, 0x08000100);
                bus.WriteDoubleWord(Control, 5);
            }

            bus.WriteDoubleWord(ClockControl, SIRCEnabled | SoftwareReset);
            bus.WriteDoubleWord(ClockControl + 4, SIRCEnabled);
            bus.WriteDoubleWord(CIMControl, adc1FunctionalTrigger);
            bus.WriteDoubleWord(TMUADC0TriggerSource, 0);
            bus.WriteDoubleWord(TMUADC0TriggerSource + 4, adc0CocoSource);
            bus.WriteDoubleWord(Timing + adc1Offset, 12);
            bus.WriteDoubleWord(Sampling + adc1Offset, 0);
            bus.WriteDoubleWord(Config + adc1Offset, HardwareTrigger);
            bus.WriteByte(ChannelSelect + adc1Offset, targetChannel);
            adc0.SetSample(sourceChannel, 0x900);
            adc1.SetSample(targetChannel, 0x678);
            bus.WriteDoubleWord(Control + adc1Offset, 5);
            RunFor(2000);

            adc0.WatchdogEvent.AddStateChangedHook(ResetADC0OnFirstWatchdog);
            try
            {
                StartADC0();
                RunFor(5000);
                Equal(watchdogEdges, 1, "ADC0 watchdog fires and resets its source converter");
                Equal(bus.ReadDoubleWord(ClockControl), SIRCEnabled | SoftwareReset, "watchdog callback holds ADC0 in reset");
                Equal(bus.ReadDoubleWord(Status), Empty, "ADC0 reset clears the source result");
                Equal(bus.ReadDoubleWord(Status + adc1Offset) & ResultFlags, Empty,
                    "ADC0 reset during AWD suppresses its old COCO at ADC1");

                StartADC0();
                RunFor(5000);
                Equal(watchdogEdges, 2, "the rearmed ADC0 reaches its watchdog threshold");
                Equal(bus.ReadDoubleWord(Status + adc1Offset) & ResultFlags, EndOfConversion | EndOfSequence,
                    "ADC1 completes the conversion triggered by rearmed ADC0 COCO");
                Equal(bus.ReadDoubleWord(ResultFifo + adc1Offset), 0x70678, "ADC1 samples its configured channel");
                Equal(bus.ReadDoubleWord(ResultFifo + adc1Offset), 0, "ADC1 receives only one result after rearm");
            }
            finally
            {
                adc0.WatchdogEvent.RemoveStateChangedHook(ResetADC0OnFirstWatchdog);
            }
        }

        public static void CheckYuntuADCStopDuringConversion(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var adc = (YuntuADC)machine["sysbus.adc0"];
            const uint adcEnabled = 1, startCommand = 4, stopCommand = 8;
            const uint running = adcEnabled | startCommand, stopPending = running | stopCommand;
            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            bus.WriteDoubleWord(Timing, 12);
            bus.WriteDoubleWord(InterruptEnable, EndOfConversion);
            bus.WriteDoubleWord(Config, 1 << 24);
            bus.WriteDoubleWord(ChannelSelect, 0x0703);
            adc.SetSample(3, 0x123);
            adc.SetSample(7, 0x456);
            bus.WriteDoubleWord(Control, running);

            RunFor(2700);
            Equal(bus.ReadDoubleWord(Control), running, "second channel is in its conversion phase");
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, EndOfConversion, "the first result is already queued");
            bus.WriteDoubleWord(Control, stopCommand);
            Equal(bus.ReadDoubleWord(Control), stopPending, "ADSTOP is readable while the conversion is being discarded");
            RunFor(200);
            bus.WriteDoubleWord(Control, startCommand);
            bus.WriteDoubleWord(Control, stopCommand);
            Equal(bus.ReadDoubleWord(Control), stopPending, "additional Start and Stop writes preserve the pending stop");

            bus.WriteDoubleWord(ClockControl, SIRCEnabled & ~1u);
            RunFor(1000);
            Equal(bus.ReadDoubleWord(Control), stopPending, "a gated clock suspends the pending stop");
            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            RunFor(766);
            Equal(bus.ReadDoubleWord(Control), stopPending, "ADSTOP is still pending one ns before the conversion boundary");
            RunFor(1);
            Equal(bus.ReadDoubleWord(Control), adcEnabled, "the discarded conversion clears ADSTART and ADSTOP");
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, EndOfConversion, "aborting the second result leaves the first EOC and no EOSEQ");
            Equal(adc.IRQ.IsSet ? 1u : 0u, 1, "the first queued result retains its IRQ");
            Equal(bus.ReadDoubleWord(ResultFifo), 0x30123, "the first result remains available after cancellation");
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, Empty, "the cancelled result never entered the FIFO");
            Equal(adc.IRQ.IsSet ? 1u : 0u, 0, "reading the saved result clears the IRQ");

            bus.WriteDoubleWord(Config, 0);
            bus.WriteByte(ChannelSelect, 7);
            bus.WriteDoubleWord(Control, startCommand);
            RunFor(1334);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, EndOfSequence | EndOfConversion,
                "an acknowledged stop allows a new sequence");
            Equal(bus.ReadDoubleWord(ResultFifo), 0x70456, "the new conversion delivers its independently sampled result");
            Console.WriteLine("ADC stop during conversion checks passed");
        }

        public static void CheckYuntuADCConversionModesAndAutoOff(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var adc0 = (YuntuADC)machine["sysbus.adc0"];
            var adc1 = (YuntuADC)machine["sysbus.adc1"];
            const uint adc1Offset = 0x1000, adc1TriggerRoute = 0x80001;
            const uint enable = 1, start = 4, stop = 8;
            const uint twoChannels = 1 << 24, threeChannels = 2 << 24;
            const uint continuous = 1 << 20, autoOff = 1 << 22, discontinuous = 1 << 23;
            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            bus.WriteDoubleWord(ClockControl + 4, SIRCEnabled);
            bus.WriteDoubleWord(TMUClockControl, 1);
            bus.WriteDoubleWord(Timing, 12);
            bus.WriteDoubleWord(Timing + adc1Offset, 24);
            adc0.SetSample(3, 0x345);
            adc0.SetSample(7, 0x678);
            adc0.SetSample(10, 0x9ab);
            adc1.SetSample(4, 0x123);
            bus.WriteDoubleWord(ChannelSelect, 0x0a0703);
            bus.WriteByte(ChannelSelect + adc1Offset, 4);

            bus.WriteDoubleWord(Config, twoChannels | continuous);
            bus.WriteDoubleWord(Control, enable);
            RunFor(2000);
            bus.WriteDoubleWord(Control, start);
            RunFor(8100);
            bus.WriteDoubleWord(Control, stop);
            Equal(bus.ReadDoubleWord(Status) & EndOfSequence, EndOfSequence, "continuous conversions complete their sequences");
            Equal(bus.ReadDoubleWord(Control), enable, "ADSTOP cancels the next continuous conversion");
            for(var sequence = 0; sequence < 3; sequence++)
            {
                Equal(bus.ReadDoubleWord(ResultFifo), 0x30345, $"continuous sequence {sequence} starts with channel 3");
                Equal(bus.ReadDoubleWord(ResultFifo), 0x70678, $"continuous sequence {sequence} ends with channel 7");
            }
            Equal(bus.ReadDoubleWord(Status) & Empty, Empty, "continuous FIFO empties after three completed sequences");
            RunFor(10000);
            Equal(bus.ReadDoubleWord(Status) & Empty, Empty, "continuous conversions stay stopped");

            bus.WriteDoubleWord(Status, EndOfSequence);
            bus.WriteDoubleWord(Config, threeChannels | discontinuous);
            bus.WriteDoubleWord(Control, start);
            RunFor(5000);
            Equal(bus.ReadDoubleWord(Status) & EndOfSequence, 0, "first discontinuous slot does not complete the sequence");
            Equal(bus.ReadDoubleWord(Control), enable, "software-triggered discontinuous mode clears ADSTART after one slot");
            Equal(bus.ReadDoubleWord(ResultFifo), 0x30345, "first discontinuous trigger converts channel 3");
            Equal(bus.ReadDoubleWord(Status) & Empty, Empty, "first discontinuous trigger produces exactly one result");

            bus.WriteDoubleWord(Control, stop);
            bus.WriteDoubleWord(Control, start);
            RunFor(2000);
            Equal(bus.ReadDoubleWord(Status) & EndOfSequence, 0, "second discontinuous slot does not complete the sequence");
            Equal(bus.ReadDoubleWord(ResultFifo), 0x70678, "ADSTOP while idle preserves the next discontinuous slot");
            bus.WriteDoubleWord(Control, start);
            RunFor(2000);
            Equal(bus.ReadDoubleWord(Status) & EndOfSequence, EndOfSequence, "third discontinuous slot completes the sequence");
            Equal(bus.ReadDoubleWord(ResultFifo), 0xa09ab, "third discontinuous trigger converts channel 10");

            bus.WriteDoubleWord(CIMControl, adc1TriggerRoute);
            bus.WriteDoubleWord(TMUADC0TriggerSource + 4, 63); // CIM software trigger.
            bus.WriteDoubleWord(Config + adc1Offset, autoOff);
            bus.WriteDoubleWord(Control + adc1Offset, enable);
            RunFor(6000);
            Equal(bus.ReadDoubleWord(Status + adc1Offset), Empty, "auto-off leaves the FIFO empty and ADRDY low while idle");
            Equal(bus.ReadDoubleWord(Control + adc1Offset), enable, "auto-off retains logical enable while powered down");

            bus.WriteDoubleWord(Control + adc1Offset, start);
            RunFor(3250);
            Equal(bus.ReadDoubleWord(Status + adc1Offset) & (Ready | EndOfSequence | Empty), Empty,
                "auto-off startup delays the first software result");
            RunFor(150);
            Equal(bus.ReadDoubleWord(Status + adc1Offset) & (Ready | EndOfSequence), EndOfSequence,
                "auto-off completes a software conversion without setting ADRDY");
            Equal(bus.ReadDoubleWord(ResultFifo + adc1Offset), 0x40123, "first auto-off software result carries channel 4");
            Equal(bus.ReadDoubleWord(Control + adc1Offset), enable, "auto-off retains ADEN after conversion");

            bus.WriteDoubleWord(Status + adc1Offset, EndOfSequence);
            bus.WriteDoubleWord(Control + adc1Offset, start);
            RunFor(3250);
            Equal(bus.ReadDoubleWord(Status + adc1Offset) & (EndOfSequence | Empty), Empty,
                "auto-off reapplies startup with ADEN still set");
            RunFor(150);
            Equal(bus.ReadDoubleWord(Status + adc1Offset) & EndOfSequence, EndOfSequence, "second auto-off software conversion completes");
            Equal(bus.ReadDoubleWord(ResultFifo + adc1Offset), 0x40123, "second auto-off software result carries channel 4");

            bus.WriteDoubleWord(Status + adc1Offset, EndOfSequence);
            bus.WriteDoubleWord(Config + adc1Offset, autoOff | HardwareTrigger);
            bus.WriteDoubleWord(Control + adc1Offset, start);
            RunFor(4000);
            Equal(bus.ReadDoubleWord(Control + adc1Offset), enable | start, "hardware-triggered auto-off remains armed");
            Equal(bus.ReadDoubleWord(Status + adc1Offset), Empty | EndOfSampling, "auto-off does not convert before the hardware trigger");
            bus.WriteDoubleWord(CIMSoftwareTrigger, 1);
            RunFor(3300);
            Equal(bus.ReadDoubleWord(Status + adc1Offset) & EndOfSequence, 0, "auto-off startup delays the TMU-triggered result");
            RunFor(200);
            Equal(bus.ReadDoubleWord(Status + adc1Offset) & (Ready | EndOfSequence), EndOfSequence,
                "auto-off accepts a hardware trigger while powered down");
            Equal(bus.ReadDoubleWord(ResultFifo + adc1Offset), 0x40123, "hardware-triggered auto-off result carries channel 4");
            Console.WriteLine("ADC conversion mode checks passed");
        }

        public static void CheckYuntuADCTemperatureSensorAndDisable(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var adc = (YuntuADC)machine["sysbus.adc0"];
            const uint adc1Offset = 0x1000, sensorEnable = 1 << 4;
            const uint adcEnable = 1, adcDisable = 2, adcStart = 4;
            const byte temperatureChannel = 29;
            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            bus.WriteDoubleWord(ClockControl + 4, SIRCEnabled);
            bus.WriteDoubleWord(Control + adc1Offset, sensorEnable);
            Equal(bus.ReadDoubleWord(Control), 0, "ADC0 starts with TSEN clear");
            Equal(bus.ReadDoubleWord(Control + adc1Offset), 0, "ADC1 ignores writes to TSEN");
            bus.WriteDoubleWord(Control, sensorEnable);
            Equal(bus.ReadDoubleWord(Control), sensorEnable, "ADC0 supports setting TSEN before ADEN");

            adc.SetSample(3, 0x123);
            adc.SetSample(temperatureChannel, 0xabc);
            bus.WriteDoubleWord(Timing, 12);
            bus.WriteDoubleWord(Config, 1u << 24);
            bus.WriteDoubleWord(ChannelSelect, 0x1d03);
            bus.WriteDoubleWord(Control, sensorEnable | adcEnable);
            RunFor(2000);
            bus.WriteDoubleWord(Control, sensorEnable | adcEnable | adcStart);
            RunFor(2600);
            Equal(bus.ReadDoubleWord(Status) & EndOfSequence, 0, "temperature channel is still in progress");
            Equal(bus.ReadDoubleWord(Control), sensorEnable | adcEnable | adcStart, "ADC0 remains active between channels");
            Equal(bus.ReadDoubleWord(ResultFifo), 0x30123, "the external channel precedes the temperature channel");
            RunFor(150);
            Equal(bus.ReadDoubleWord(Status) & EndOfSequence, EndOfSequence, "temperature channel ends the sequence");
            Equal(bus.ReadDoubleWord(Control), sensorEnable | adcEnable, "ADC0 returns to Ready after the sequence");
            Equal(bus.ReadDoubleWord(ResultFifo), 0x1d0abc, "temperature result has its channel tag and raw sample");

            const uint disablePending = sensorEnable | adcEnable | adcDisable;
            bus.WriteDoubleWord(Control, sensorEnable | adcDisable);
            Equal(bus.ReadDoubleWord(Control), disablePending, "ADEN stays set while ADDIS is pending");
            RunFor(41);
            bus.WriteDoubleWord(Control, sensorEnable | adcStart);
            Equal(bus.ReadDoubleWord(Control), disablePending, "ADSTART is ignored during disable");
            bus.WriteDoubleWord(ClockControl, SIRCEnabled & ~1u);
            RunFor(1000);
            Equal(bus.ReadDoubleWord(Control), disablePending, "the ADC clock gate pauses shutdown acknowledgment");
            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            RunFor(42);
            Equal(bus.ReadDoubleWord(Control), disablePending, "both bits are still visible one ns before acknowledgment");
            RunFor(1);
            Equal(bus.ReadDoubleWord(Control), sensorEnable, "ADDIS and ADEN clear together while TSEN is preserved");

            bus.WriteDoubleWord(Status, EndOfSequence);
            bus.WriteDoubleWord(Control, adcEnable);
            Equal(bus.ReadDoubleWord(Control), adcEnable, "writing TSEN as zero disables the sensor");
            bus.WriteDoubleWord(Config, 0);
            bus.WriteByte(ChannelSelect, temperatureChannel);
            bus.WriteDoubleWord(Control, adcStart);
            RunFor(3000);
            Equal(bus.ReadDoubleWord(Status) & EndOfSequence, EndOfSequence, "re-enabled ADC0 completes another sequence");
            Equal(bus.ReadDoubleWord(ResultFifo), 0x1d0000, "the disabled sensor yields zero in the model");

            const uint sxoscControl = 0x4007c01c, selectSxosc = 0x401;
            bus.WriteDoubleWord(sxoscControl, 0);
            bus.WriteDoubleWord(ClockControl, selectSxosc);
            bus.WriteDoubleWord(Control, sensorEnable | adcDisable);
            RunFor(1000);
            Equal(bus.ReadDoubleWord(Control), disablePending, "ADDIS stays pending when the selected functional clock is already stopped");
            Equal(bus.ReadDoubleWord(Status) & Ready, Ready, "the stopped functional clock cannot complete shutdown");
            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            RunFor(83);
            Equal(bus.ReadDoubleWord(Control), disablePending, "the pending command needs a full functional clock cycle");
            RunFor(1);
            Equal(bus.ReadDoubleWord(Control), sensorEnable, "restoring the functional clock completes the pending shutdown");

            bus.WriteDoubleWord(Control, sensorEnable | adcEnable);
            bus.WriteDoubleWord(ClockControl, SIRCEnabled | SoftwareReset);
            Equal(bus.ReadDoubleWord(Control), 0, "IPC reset clears TSEN and ADEN");
            Equal(bus.ReadDoubleWord(Status), Empty, "IPC reset empties the FIFO and clears status flags");
            Console.WriteLine("ADC temperature sensor and disable checks passed");
        }

        public static void CheckYuntuADCResolutionAndFIFOFormat(this IMachine machine)
        {
            var bus = machine.SystemBus;
            const uint adc1Offset = 0x1000, fourChannels = 3 << 24;
            const uint enable = 1, start = 4;
            const uint sircDividedBySix = 0x00050201, samplingRegister = 0x80;
            const ulong adcCycleNanoseconds = 500, samplingNanoseconds = 130 * adcCycleNanoseconds;
            var converters = new[]
            {
                (0u, ClockControl, (YuntuADC)machine["sysbus.adc0"]),
                (adc1Offset, ClockControl + 4, (YuntuADC)machine["sysbus.adc1"]),
            };
            var resolutions = new[]
            {
                (12, 0u, 0x7ffu, 0xfffu),
                (10, 1u, 0x1ffu, 0x3ffu),
                (8, 2u, 0x7fu, 0xffu),
                (6, 3u, 0x1fu, 0x3fu),
            };
            foreach(var (offset, clock, adc) in converters)
            {
                bus.WriteDoubleWord(clock, sircDividedBySix);
                bus.WriteDoubleWord(Timing + offset, 1);
                bus.WriteDoubleWord(Sampling + offset, samplingRegister);
                bus.WriteDoubleWord(ChannelSelect + offset, 0x0a070300);
                adc.SetSample(0, 0);
                adc.SetSample(3, 0x7ff);
                adc.SetSample(7, 0x800);
                adc.SetSample(10, 0xfff);
                bus.WriteDoubleWord(Control + offset, enable);
                RunFor(1000);
                foreach(var (bits, resolution, belowMidpoint, fullScale) in resolutions)
                {
                    var description = $"{bits}-bit ADC at 0x{ADC0 + offset:x}";
                    var conversionNanoseconds = (ulong)bits * adcCycleNanoseconds;
                    bus.WriteDoubleWord(Status + offset, EndOfSequence | EndOfSampling);
                    bus.WriteDoubleWord(Config + offset, fourChannels | (resolution << 8));
                    bus.WriteDoubleWord(Control + offset, start);
                    RunFor(samplingNanoseconds - 1);
                    Equal(bus.ReadDoubleWord(Status + offset) & ConversionFlags, Empty,
                        $"{description} is still sampling one ns before the 130-cycle deadline");
                    RunFor(1);
                    Equal(bus.ReadDoubleWord(Status + offset) & ConversionFlags, Empty | EndOfSampling,
                        $"{description} ends sampling after SMP plus two ADC cycles");
                    RunFor(conversionNanoseconds - 1);
                    Equal(bus.ReadDoubleWord(Status + offset) & ConversionFlags, Empty | EndOfSampling,
                        $"{description} is still converting one ns before the SAR deadline");
                    RunFor(1);
                    Equal(bus.ReadDoubleWord(Status + offset) & ConversionFlags, EndOfSampling | EndOfConversion,
                        $"{description} stores the first result after one conversion cycle per bit");
                    RunFor(3 * (samplingNanoseconds + conversionNanoseconds));

                    Equal(bus.ReadDoubleWord(Status + offset) & ResultFlags, EndOfSequence | EndOfConversion,
                        $"{description} completes a four-channel sequence");
                    Equal(bus.ReadDoubleWord(ResultFifo + offset), 0, $"{description} converts zero input to code zero");
                    Equal(bus.ReadDoubleWord(Status + offset) & ResultFlags, EndOfSequence,
                        $"{description} FIFO read clears EOC while later results remain queued");
                    Equal(bus.ReadDoubleWord(ResultFifo + offset), (3u << 16) | belowMidpoint,
                        $"{description} word read returns the result below midscale and its channel tag");
                    Equal(bus.ReadWord(ResultFifo + offset), belowMidpoint + 1,
                        $"{description} halfword read returns only the midscale conversion data");
                    Equal(bus.ReadDoubleWord(ResultFifo + offset), (10u << 16) | fullScale,
                        $"{description} word read returns full scale and its channel tag");
                    Equal(bus.ReadDoubleWord(Status + offset) & ResultFlags, EndOfSequence | Empty,
                        $"{description} FIFO empties after one pop per result and retains EOSEQ");
                }
            }
            Console.WriteLine("ADC resolution and FIFO format checks passed");
        }

        public static void CheckYuntuADCInternalReferences(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var adc0 = (YuntuADC)machine["sysbus.adc0"];
            const uint adc1Offset = 0x1000, enableAndStart = 5, start = 4;
            const uint twoChannels = 1 << 24, sixBitResolution = 3 << 8;
            const byte groundChannel = 27, highReferenceChannel = 28;
            const uint groundTag = (uint)groundChannel << 16, highReferenceTag = (uint)highReferenceChannel << 16;

            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            bus.WriteDoubleWord(ClockControl + 4, SIRCEnabled);
            bus.WriteDoubleWord(Timing, 12);
            bus.WriteDoubleWord(Timing + adc1Offset, 12);
            bus.WriteDoubleWord(Sampling, 0);
            bus.WriteDoubleWord(Sampling + adc1Offset, 0);
            bus.WriteDoubleWord(Config, twoChannels);
            bus.WriteDoubleWord(Config + adc1Offset, 0);
            bus.WriteByte(ChannelSelect, groundChannel);
            bus.WriteByte(ChannelSelect + 1, highReferenceChannel);
            bus.WriteByte(ChannelSelect + adc1Offset, highReferenceChannel);
            bus.WriteDoubleWord(Control, enableAndStart);
            bus.WriteDoubleWord(Control + adc1Offset, enableAndStart);

            RunFor(4000);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, EndOfSequence | EndOfConversion, "both ADC0 references have converted");
            Equal(bus.ReadDoubleWord(ResultFifo), groundTag, "ADC0 VSS converts to zero");
            Equal(bus.ReadDoubleWord(ResultFifo), highReferenceTag | 0xfff, "ADC0 VREFH converts to 12-bit full scale");
            Equal(bus.ReadDoubleWord(Status) & Empty, Empty, "both reference results were popped");
            Equal(bus.ReadDoubleWord(ResultFifo + adc1Offset), highReferenceTag, "ADC1 lacks the ADC0 VREFH input");

            bus.WriteDoubleWord(Config, twoChannels | sixBitResolution);
            bus.WriteDoubleWord(Control, start);
            RunFor(1400);
            Equal(bus.ReadDoubleWord(ResultFifo), groundTag, "ADC0 VSS still converts to zero at six bits");
            Equal(bus.ReadDoubleWord(ResultFifo), highReferenceTag | 0x3f, "ADC0 VREFH follows six-bit configuration");

            adc0.SetSample(highReferenceChannel, 0x754);
            bus.WriteDoubleWord(Config, 0);
            bus.WriteByte(ChannelSelect, highReferenceChannel);
            bus.WriteDoubleWord(Control, start);
            RunFor(1200);
            Equal(bus.ReadDoubleWord(ResultFifo), highReferenceTag | 0x754, "explicit raw input overrides the default reference sample");
            Console.WriteLine("ADC internal reference checks passed");
        }

        public static void CheckYuntuADCIPCReset(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var adc0 = (YuntuADC)machine["sysbus.adc0"];
            var adc1 = (YuntuADC)machine["sysbus.adc1"];
            const uint adc1Offset = 0x1000;
            const uint adc1Clock = ClockControl + 4;
            const uint dmaMux = 0x40008040, dmaRequests = 0x4000801c;
            const uint startADC0 = 0x15, startADC1 = 5;
            const byte temperatureChannel = 29, adc1Channel = 3;

            void ConfigureAndStart(uint offset, byte channel, uint control)
            {
                bus.WriteDoubleWord(Timing + offset, 12);
                bus.WriteDoubleWord(Config + offset, 1);
                bus.WriteDoubleWord(InterruptEnable + offset, EndOfSequence);
                bus.WriteByte(ChannelSelect + offset, channel);
                bus.WriteDoubleWord(Control + offset, control);
            }

            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            bus.WriteDoubleWord(adc1Clock, SIRCEnabled);
            bus.WriteDoubleWord(DMAClockControl, 1);
            bus.WriteDoubleWord(dmaMux, 0x2b2a); // ADC0 and ADC1 request selectors.
            adc0.SetSample(temperatureChannel, 0xabc);
            adc1.SetSample(adc1Channel, 0x789);
            ConfigureAndStart(0, temperatureChannel, startADC0);
            ConfigureAndStart(adc1Offset, adc1Channel, startADC1);
            RunFor(3000);
            Equal(adc0.IRQ.IsSet ? 1u : 0u, 1, "ADC0 sequence interrupt before reset");
            Equal(adc1.IRQ.IsSet ? 1u : 0u, 1, "ADC1 sequence interrupt before reset");
            Equal(bus.ReadDoubleWord(dmaRequests), 3, "both converters request DMA before reset");

            bus.WriteDoubleWord(Status, EndOfSequence);
            bus.WriteDoubleWord(ClockControl, SIRCEnabled | SoftwareReset);
            Equal(bus.ReadDoubleWord(Status), Empty, "ADC0 reset empties its FIFO and clears status");
            Equal(adc0.IRQ.IsSet ? 1u : 0u, 0, "ADC0 reset lowers its IRQ");
            Equal(adc1.IRQ.IsSet ? 1u : 0u, 1, "ADC1 interrupt survives ADC0 reset");
            Equal(bus.ReadDoubleWord(dmaRequests), 2, "only ADC1 keeps its DMA request");

            ConfigureAndStart(0, temperatureChannel, startADC0);
            Equal(bus.ReadDoubleWord(Control), 0, "held reset blocks CTRL writes");
            Equal(bus.ReadDoubleWord(Config), 0x07000010, "held reset blocks CFG0 writes");
            Equal(bus.ReadDoubleWord(Timing), 0x2a0, "held reset blocks CFG1 writes");
            Equal(bus.ReadByte(ChannelSelect), 0, "held reset blocks CHSEL byte writes");

            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            RunFor(15_000);
            Equal(bus.ReadDoubleWord(Status), Empty, "releasing reset does not start a conversion");
            Equal(bus.ReadDoubleWord(ResultFifo), 0, "ADC0 has no result after reset");
            Equal(adc0.IRQ.IsSet ? 1u : 0u, 0, "release keeps ADC0 IRQ low");

            ConfigureAndStart(0, temperatureChannel, startADC0);
            RunFor(3000);
            Equal(adc0.IRQ.IsSet ? 1u : 0u, 1, "restoring configuration re-enables ADC0");
            Equal(adc1.IRQ.IsSet ? 1u : 0u, 1, "ADC1 keeps its IRQ latched during ADC0 recovery");
            Equal(bus.ReadDoubleWord(dmaRequests), 3, "ADC0 restores its DMA request");
            Equal(bus.ReadDoubleWord(ResultFifo), 0x1d0abc, "ADC0 retains its temperature stimulus");
            Equal(bus.ReadDoubleWord(ResultFifo + adc1Offset), 0x30789, "ADC1 retains its delivered sample");

            const uint temperatureEnable = 1 << 4, disable = 1 << 1, enable = 1;
            const uint eightChannels = 7 << 24, tenBitResolution = 1 << 8;
            bus.WriteDoubleWord(Control, temperatureEnable | disable);
            RunFor(1000);
            bus.WriteDoubleWord(Config, eightChannels | tenBitResolution);
            bus.WriteDoubleWord(Timing, 0x106);
            bus.WriteDoubleWord(Sampling, 4);
            bus.WriteDoubleWord(WatchdogControl, 0x5d);
            bus.WriteDoubleWord(WatchdogThreshold, 0x8a500200);
            var channels = new byte[] { 7, temperatureChannel, 8, 10, 11, 12, 13, 14 };
            var savedWords = new uint[channels.Length];
            var savedChannels = new byte[channels.Length];
            for(var slot = 0; slot < channels.Length; slot++)
            {
                bus.WriteByte(ChannelSelect + (uint)slot, channels[slot]);
                adc0.SetSample(channels[slot], (uint)(0x400 + slot * 4));
            }

            // ADC_Enable in the ME0 SDK saves the configuration around an IPC reset for erratum E0002.
            for(var slot = 0; slot < channels.Length; slot++)
            {
                savedWords[slot] = bus.ReadDoubleWord(ADC0 + (uint)slot * 4);
                savedChannels[slot] = bus.ReadByte(ChannelSelect + (uint)slot);
            }
            var clock = bus.ReadDoubleWord(ClockControl);
            bus.WriteDoubleWord(ClockControl, clock | SoftwareReset);
            bus.WriteDoubleWord(ClockControl, clock & ~SoftwareReset);
            for(var slot = 0; slot < channels.Length; slot++)
            {
                bus.WriteDoubleWord(ADC0 + (uint)slot * 4, savedWords[slot]);
                bus.WriteByte(ChannelSelect + (uint)slot, savedChannels[slot]);
            }
            Equal(bus.ReadDoubleWord(Status), Empty, "restoring the saved STS word does not restore the old flags");
            for(var slot = 1; slot < channels.Length; slot++)
            {
                Equal(bus.ReadDoubleWord(ADC0 + (uint)slot * 4), savedWords[slot], $"SDK restores ADC configuration word {slot}");
            }

            bus.WriteDoubleWord(Control, bus.ReadDoubleWord(Control) | enable);
            RunFor(1500);
            Equal(bus.ReadDoubleWord(Status), Ready | Empty, "restored ADC waits for a new conversion request");
            bus.WriteDoubleWord(Control, startADC0);
            RunFor(23000);
            Equal(adc0.IRQ.IsSet ? 1u : 0u, 1, "restored INTE signals the new sequence completion");
            for(var slot = 0; slot < channels.Length; slot++)
            {
                Equal(bus.ReadDoubleWord(ResultFifo), ((uint)channels[slot] << 16) | (uint)(0x100 + slot),
                    $"SDK workaround restores channel selection and 10-bit conversion for slot {slot}");
            }
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, Empty | EndOfSequence, "restored sequence produces eight results");
            Console.WriteLine("ADC IPC reset checks passed");
        }

        public static void CheckYuntuADCExactFlagClearClock(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var adc = (YuntuADC)machine["sysbus.adc0"];
            const uint fircDividedByFourteen = 0x000d0101, fircDividedByTwelve = 0x000b0101;
            const uint sequenceFlags = EndOfSequence | EndOfSampling;
            bus.WriteDoubleWord(ClockControl, fircDividedByFourteen);
            bus.WriteDoubleWord(InterruptEnable, EndOfSequence);
            bus.WriteDoubleWord(Config, 0);
            bus.WriteDoubleWord(Timing, 24);
            bus.WriteDoubleWord(Control, 5);
            RunFor(7000);
            Equal(bus.ReadDoubleWord(Status) & sequenceFlags, sequenceFlags, "completed sequence sets EOSMP and EOSEQ");
            Equal(adc.IRQ.IsSet ? 1u : 0u, 1, "EOSEQ raises the IRQ");

            bus.WriteDoubleWord(Status, EndOfSequence);
            RunFor(250);
            bus.WriteDoubleWord(Status, sequenceFlags);
            RunFor(83);
            bus.WriteDoubleWord(ClockControl, fircDividedByFourteen & ~1u);
            RunFor(1000);
            Equal(bus.ReadDoubleWord(Status) & sequenceFlags, sequenceFlags, "gate pauses both pending acknowledgements");
            bus.WriteDoubleWord(ClockControl, fircDividedByFourteen);
            RunFor(541);
            Equal(bus.ReadDoubleWord(Status) & sequenceFlags, sequenceFlags, "both flags remain at 874 active ns");
            Equal(adc.IRQ.IsSet ? 1u : 0u, 1, "IRQ remains high one ns before the original deadline");
            RunFor(1);
            Equal(bus.ReadDoubleWord(Status) & sequenceFlags, EndOfSampling, "six functional cycles clear EOSEQ at 875 active ns");
            Equal(adc.IRQ.IsSet ? 1u : 0u, 0, "EOSEQ acknowledgement lowers IRQ at the same deadline");
            RunFor(249);
            Equal(bus.ReadDoubleWord(Status) & sequenceFlags, EndOfSampling, "EOSMP retains its independent deadline");
            RunFor(1);
            Equal(bus.ReadDoubleWord(Status) & sequenceFlags, 0, "EOSMP clears after its own six cycles");

            bus.WriteDoubleWord(Control, 4);
            RunFor(3000);
            Equal(bus.ReadDoubleWord(Status) & EndOfSequence, EndOfSequence, "second sequence completes");
            bus.WriteDoubleWord(Status, EndOfSequence);
            RunFor(200);
            bus.WriteDoubleWord(ClockControl, fircDividedByTwelve);
            RunFor(624);
            Equal(bus.ReadDoubleWord(Status) & EndOfSequence, EndOfSequence, "acknowledgement waits for five cycles at the new rate");
            RunFor(1);
            Equal(bus.ReadDoubleWord(Status) & EndOfSequence, 0, "divider change retains the completed acknowledgement cycle");

            machine.Reset();
            CheckGuestRetainedSequenceInterrupt(machine);
            Console.WriteLine("ADC exact flag clear clock checks passed");
        }

        private static void CheckGuestRetainedSequenceInterrupt(IMachine machine)
        {
            const uint vectors = 0x20000000, entry = 0x20000100, observation = 0x20000500;
            const uint fourChannels = 3 << 24, taggedFirstSample = 0x301a9, taggedSecondSample = 0x70432;
            const int instructionsBeforeStore = 69;
            const int delayBeforeFifo = 40;
            // At 100 MIPS, the FIFO read follows four instructions plus the delay after the first INTE write.
            const ulong expectedDelay = instructionsBeforeStore * 10, expectedFifoDelay = (4 + delayBeforeFifo) * 10;
            var bus = machine.SystemBus;
            var cpu = (YuntuCortexM)machine["sysbus.cpu"];
            var adc = (YuntuADC)machine["sysbus.adc0"];

            cpu.IsHalted = true;
            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            bus.WriteDoubleWord(Timing, 12);
            bus.WriteDoubleWord(Config, fourChannels);
            bus.WriteDoubleWord(ChannelSelect, 0x000a0703);
            adc.SetSample(3, taggedFirstSample & 0xfff);
            adc.SetSample(7, taggedSecondSample & 0xfff);
            bus.WriteDoubleWord(Control, 5);
            RunFor(7000);
            bus.WriteDoubleWord(ClockControl, 0);
            RunFor(1000);
            bus.WriteDoubleWord(ClockControl, 1); // Reopen the bus gate with the functional source still off.
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, EndOfSequence | EndOfConversion,
                "both the completed four-channel sequence and its results survive the clock stop");
            Equal(adc.IRQ.IsSet ? 1u : 0u, 0, "EOSEQ is latched while the interrupt is masked");

            bus.WriteDoubleWord(vectors, 0x20003000);
            bus.WriteDoubleWord(vectors + 4, entry | 1);
            bus.WriteDoubleWord(observation, 0);
            bus.WriteDoubleWord(observation + 4, 0);
            cpu.VectorTableOffset = vectors;
            cpu.PerformanceInMips = 100;
            cpu.AssembleBlock(entry, $@"
cpsid i
movw r0, #{InterruptEnable & 0xffff}
movt r0, #{InterruptEnable >> 16}
movw r1, #{observation & 0xffff}
movt r1, #{observation >> 16}
ldr r2, [r0]
movs r3, #{EndOfSequence}
orrs r2, r3
.rept {instructionsBeforeStore - 9}
nop
.endr
nop
str r2, [r0]
str r2, [r1]
movs r2, #{EndOfConversion}
str r2, [r0]
.rept {delayBeforeFifo}
nop
.endr
ldr r2, [r0, #{ResultFifo - InterruptEnable}]
str r2, [r1, #4]
wfi
b .");

            ulong? entryTime = null, irqTime = null, fifoIrqTime = null;
            uint? progressAtIrq = null, resultAtFifoIrq = null;
            cpu.AddHook(entry, RecordEntry);
            adc.IRQ.AddStateChangedHook(RecordIrq);
            try
            {
                cpu.IsHalted = false;
                cpu.TimeHandle.Enabled = true;
                RunFor(20_000);
            }
            finally
            {
                cpu.IsHalted = true;
                adc.IRQ.RemoveStateChangedHook(RecordIrq);
                cpu.RemoveHook(entry, RecordEntry);
            }

            var delay = irqTime - entryTime;
            if(delay != expectedDelay)
            {
                throw new RecoverableException($"ADC0 retained EOSEQ IRQ expected at the INTE write ({expectedDelay} ns), got {delay} ns");
            }
            if(fifoIrqTime - irqTime != expectedFifoDelay)
            {
                throw new RecoverableException($"ADC0 EOC IRQ expected to fall at the FIFO read ({expectedFifoDelay} ns after assertion), got {fifoIrqTime - irqTime} ns");
            }
            Equal(progressAtIrq ?? uint.MaxValue, 0, "the retained EOSEQ raises IRQ before the next guest instruction");
            Equal(bus.ReadDoubleWord(observation), EndOfSequence, "the guest completes the following SRAM write");
            Equal(resultAtFifoIrq ?? uint.MaxValue, 0, "the FIFO read lowers EOC IRQ before the guest stores the result");
            Equal(bus.ReadDoubleWord(observation + 4), taggedFirstSample, "the guest reads the retained result exactly once");
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, EndOfSequence, "reading FIFO leaves EOSEQ asserted");
            Equal(bus.ReadDoubleWord(ResultFifo), taggedSecondSample, "one guest read leaves the next FIFO result queued");

            void RecordEntry(ICpuSupportingGdb _, ulong __)
            {
                cpu.SyncTime();
                entryTime ??= machine.ClockSource.CurrentValue.Ticks;
            }

            void RecordIrq(bool asserted)
            {
                if(asserted && !irqTime.HasValue)
                {
                    irqTime = machine.ClockSource.CurrentValue.Ticks;
                    progressAtIrq = bus.ReadDoubleWord(observation);
                }
                else if(!asserted && !fifoIrqTime.HasValue)
                {
                    fifoIrqTime = machine.ClockSource.CurrentValue.Ticks;
                    resultAtFifoIrq = bus.ReadDoubleWord(observation + 4);
                }
            }
        }

        public static void CheckYuntuADCHardwareLoopRetriggers(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var adc = (YuntuADC)machine["sysbus.adc0"];
            const uint twoChannels = 1u << 24, enable = 1, start = 4;
            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            RouteCIMSoftwareTriggerToADC0(bus);
            bus.WriteDoubleWord(Timing, 12);
            bus.WriteDoubleWord(Config, twoChannels | HardwareTrigger);
            bus.WriteByte(ChannelSelect, 1);
            bus.WriteByte(ChannelSelect + 1, 0);
            bus.WriteDoubleWord(InterruptEnable, EndOfSequence);
            bus.WriteDoubleWord(Control, enable);
            RunFor(2000);
            bus.WriteDoubleWord(Control, start);
            RunFor(5000);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, Empty, "the armed ADC waits for the first external trigger");

            adc.SetSample(1, 0x123);
            adc.SetSample(0, 0x456);
            bus.WriteDoubleWord(CIMSoftwareTrigger, 1);
            RunFor(4000);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, EndOfSequence | EndOfConversion, "the first pulse completes a group");
            Equal(adc.IRQ.IsSet ? 1u : 0u, 1, "the first group raises its sequence IRQ");
            Equal(bus.ReadDoubleWord(ResultFifo), 0x10123, "the first group starts with EXIN1");
            Equal(bus.ReadDoubleWord(ResultFifo), 0x456, "the first group ends with EXIN0");
            bus.WriteDoubleWord(Status, EndOfSequence);
            RunFor(5000);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, Empty, "one-loop mode stays idle between pulses");
            Equal(adc.IRQ.IsSet ? 1u : 0u, 0, "the first sequence IRQ clears before the second trigger");

            adc.SetSample(1, 0x789);
            adc.SetSample(0, 0xabc);
            bus.WriteDoubleWord(CIMSoftwareTrigger, 1);
            RunFor(4000);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, EndOfSequence | EndOfConversion,
                "a second external pulse completes another group without writing ADSTART again");
            Equal(adc.IRQ.IsSet ? 1u : 0u, 1, "the second group raises its own sequence IRQ");
            Equal(bus.ReadDoubleWord(ResultFifo), 0x10789, "the second group starts with a fresh EXIN1 sample");
            Equal(bus.ReadDoubleWord(ResultFifo), 0xabc, "the second group ends with a fresh EXIN0 sample");
            Equal(bus.ReadDoubleWord(Status) & Empty, Empty, "each pulse adds exactly the configured pair of results");
            Console.WriteLine("ADC hardware loop retrigger checks passed");
        }

        public static void CheckYuntuADCTriggerModeChange(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var adc0 = (YuntuADC)machine["sysbus.adc0"];
            const uint twoChannels = 1u << 24, discontinuous = 1u << 23;
            const uint enabled = 1, armed = 5;
            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            RouteCIMSoftwareTriggerToADC0(bus);
            bus.WriteDoubleWord(Timing, 12);
            bus.WriteDoubleWord(Config, twoChannels | discontinuous | HardwareTrigger);
            bus.WriteByte(ChannelSelect, 3);
            bus.WriteByte(ChannelSelect + 1, 7);
            adc0.SetSample(3, 0x1a9);
            adc0.SetSample(7, 0x8e2);
            adc0.SetSample(4, 0x456);
            adc0.SetSample(6, 0x678);
            bus.WriteDoubleWord(Control, armed);
            RunFor(3000);
            bus.WriteDoubleWord(CIMSoftwareTrigger, 1);
            RunFor(2000);
            Equal(bus.ReadDoubleWord(Status) & EndOfSequence, 0, "the first hardware step leaves the group incomplete");
            Equal(bus.ReadDoubleWord(ResultFifo), 0x301a9, "first hardware-triggered channel");
            bus.WriteDoubleWord(CIMSoftwareTrigger, 1);
            RunFor(2000);
            Equal(bus.ReadDoubleWord(Status) & EndOfSequence, EndOfSequence, "the second hardware step completes the group");
            Equal(bus.ReadDoubleWord(Control), armed, "ADSTART stays armed after the hardware steps");
            Equal(bus.ReadDoubleWord(ResultFifo), 0x708e2, "second hardware-triggered channel");

            bus.WriteDoubleWord(Status, EndOfSequence);
            bus.WriteDoubleWord(Config, twoChannels);
            bus.WriteByte(ChannelSelect, 4);
            bus.WriteByte(ChannelSelect + 1, 6);
            bus.WriteDoubleWord(Control, enabled);
            RunFor(3000);
            Equal(bus.ReadDoubleWord(Status) & (Empty | EndOfSequence), Empty, "software mode waits for an explicit ADSTART");
            bus.WriteDoubleWord(Control, armed);
            RunFor(2000);
            bus.WriteDoubleWord(Control, armed);
            RunFor(666);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, EndOfConversion,
                "only the first software-triggered result is ready one ns before the deadline");
            Equal(bus.ReadDoubleWord(Control), armed, "ADSTART stays set before completion");
            RunFor(1);
            Equal(bus.ReadDoubleWord(Status) & EndOfSequence, EndOfSequence, "writing ADSTART during conversion does not delay completion");
            Equal(bus.ReadDoubleWord(Control), enabled, "the software sequence clears ADSTART");
            Equal(bus.ReadDoubleWord(ResultFifo), 0x40456, "first software-triggered channel");
            Equal(bus.ReadDoubleWord(ResultFifo), 0x60678, "second software-triggered channel");

            bus.WriteDoubleWord(Status, EndOfSequence);
            bus.WriteDoubleWord(Config, discontinuous | HardwareTrigger);
            bus.WriteDoubleWord(Control, armed);
            RunFor(3000);
            Equal(bus.ReadDoubleWord(Status) & (Empty | EndOfSequence), Empty, "switching back waits for a hardware trigger");
            Equal(bus.ReadDoubleWord(Control), armed, "ADSTART arms the hardware trigger");
            bus.WriteDoubleWord(CIMSoftwareTrigger, 1);
            RunFor(2000);
            Equal(bus.ReadDoubleWord(Status) & EndOfSequence, EndOfSequence, "hardware triggering resumes");
            Equal(bus.ReadDoubleWord(ResultFifo), 0x40456, "the hardware trigger uses the reconfigured first channel");
            Console.WriteLine("ADC trigger mode change checks passed");
        }

        public static void CheckYuntuADCFractionalClockPhase(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var adc0 = (YuntuADC)machine["sysbus.adc0"];
            StartTwoChannelTimingCheck(bus, adc0, 0x101);
            RunFor(200);
            bus.WriteDoubleWord(ClockControl, 0);
            RunFor(1000);
            Equal(bus.ReadDoubleWord(Status) & ConversionFlags, Empty, "the IPC gate pauses sampling");
            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            RunFor(299);
            Equal(bus.ReadDoubleWord(Status) & ConversionFlags, Empty, "sampling is pending one ns before its deadline");
            RunFor(1);
            Equal(bus.ReadDoubleWord(Status) & ConversionFlags, Empty | EndOfSampling, "three ADC cycles latch the first sample");
            adc0.SetSample(3, 0x456);
            RunFor(1999);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, Empty, "the first conversion is pending");
            RunFor(1);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, EndOfConversion, "the first result arrives at cycle 15");
            Equal(bus.ReadDoubleWord(ResultFifo), 0x30123, "the first conversion uses the value held at sampling");
            RunFor(2333);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, Empty, "the second conversion is pending");
            RunFor(1);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, EndOfSequence | EndOfConversion, "the sequence finishes at cycle 29");
            Equal(bus.ReadDoubleWord(ResultFifo), 0x70abc, "second channel result");

            bus.WriteDoubleWord(Status, EndOfSampling | EndOfConversion | EndOfSequence);
            RunFor(500);
            Equal(bus.ReadDoubleWord(Status) & ConversionFlags, Empty, "conversion flags cleared");
            bus.WriteDoubleWord(Config, 0);
            bus.WriteDoubleWord(Control, 4);
            RunFor(200);
            bus.WriteDoubleWord(Timing, 0x301);
            RunFor(333);
            Equal(bus.ReadDoubleWord(Status) & ConversionFlags, Empty, "original clock phase does not end sampling early");
            RunFor(1);
            Equal(bus.ReadDoubleWord(Status) & ConversionFlags, Empty | EndOfSampling, "the remaining sampling cycle uses the new divisor");
            RunFor(4000);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, EndOfSequence | EndOfConversion, "conversion completes at the new rate");
            Equal(bus.ReadDoubleWord(ResultFifo), 0x30456, "the new sample reaches the FIFO");
            Console.WriteLine("ADC fractional clock phase checks passed");
        }

        public static void CheckYuntuADCFractionalPLLFunctionalClock(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var adc = (YuntuADC)machine["sysbus.adc0"];
            const uint clockStatus = 0x4007c008, pllControl = 0x4007c020;
            const uint pllLocked = 1 << 5, fircFractionalPll = 0x000f0611;
            const uint pllDividedByFour = 0x00030501, prescalerDivideByTwo = 1 << 8;
            bus.WriteDoubleWord(pllControl, fircFractionalPll);
            RunFor(400_000);
            Equal(bus.ReadDoubleWord(clockStatus) & pllLocked, pllLocked, "the FIRC-derived PLL locks for the IPC clock route");

            // The 768,000,000/7 Hz PLL feeds the ADC through divisors four and two.
            // Twelve cycles then take exactly 875 ns, which a truncated PLL rate delays to 876 ns.
            bus.WriteDoubleWord(ClockControl, pllDividedByFour);
            bus.WriteDoubleWord(Timing, prescalerDivideByTwo | 12);
            bus.WriteDoubleWord(Sampling, 10);
            bus.WriteDoubleWord(Config, 0);
            bus.WriteDoubleWord(InterruptEnable, EndOfSequence);
            bus.WriteByte(ChannelSelect, 3);
            adc.SetSample(3, 0x523);
            bus.WriteDoubleWord(Control, 1);
            RunFor(5000);
            Equal(bus.ReadDoubleWord(Status), Ready | Empty, "the PLL-fed ADC is ready before conversion starts");

            bus.WriteDoubleWord(Control, 4);
            RunFor(874);
            Equal(bus.ReadDoubleWord(Status) & ConversionFlags, Empty, "the sample is still pending after 874 ns");
            RunFor(1);
            Equal(bus.ReadDoubleWord(Status) & ConversionFlags, Empty | EndOfSampling, "sampling ends after 875 ns on the exact PLL clock");
            RunFor(874);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, Empty, "the result is still pending after 1749 ns");
            Equal(adc.IRQ.IsSet ? 1u : 0u, 0, "the sequence IRQ stays low before the SAR deadline");
            RunFor(1);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, EndOfSequence | EndOfConversion,
                "the exact PLL-clock conversion completes at 1750 ns");
            Equal(adc.IRQ.IsSet ? 1u : 0u, 1, "the sequence IRQ asserts with the completed conversion");
            Equal(bus.ReadDoubleWord(ResultFifo), 0x30523, "the completed FIFO word contains the selected channel and its sample");
            Console.WriteLine("ADC fractional PLL functional clock checks passed");
        }

        public static void CheckYuntuADCFractionalPLLTriggerHandoff(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var adc = (YuntuADC)machine["sysbus.adc0"];
            const uint clockStatus = 0x4007c008, pllControl = 0x4007c020;
            const uint pllLocked = 1 << 5, fircFractionalPll = 0x00180a11, pllDividedBySeven = 0x00060501;
            const uint functionalTrigger = 0x20001;
            bus.WriteDoubleWord(pllControl, fircFractionalPll);
            RunFor(620_000);
            Equal(bus.ReadDoubleWord(clockStatus) & pllLocked, pllLocked, "the FIRC-derived PLL locks");

            // PLL 1,200,000,000/11 Hz divided by seven uses 77 carrier cycles per ADC cycle.
            // At the synchronizer deadline (65 ns), exactly one excess carrier cycle has elapsed.
            bus.WriteDoubleWord(ClockControl, pllDividedBySeven);
            RouteCIMSoftwareTriggerToADC0(bus);
            bus.WriteDoubleWord(CIMControl, functionalTrigger);
            bus.WriteDoubleWord(Timing, 32);
            bus.WriteDoubleWord(Sampling, 0);
            bus.WriteDoubleWord(Config, HardwareTrigger);
            bus.WriteByte(ChannelSelect, 3);
            adc.SetSample(3, 0x523);
            bus.WriteDoubleWord(Control, 5);
            RunFor(5000);
            Equal(bus.ReadDoubleWord(Status), Ready | Empty, "the ADC is ready with hardware triggering armed");

            bus.WriteDoubleWord(CIMSoftwareTrigger, 1);
            RunFor(192);
            Equal(bus.ReadDoubleWord(Status) & ConversionFlags, Empty, "the sample is still pending after 192 ns");
            RunFor(1);
            Equal(bus.ReadDoubleWord(Status) & ConversionFlags, Empty | EndOfSampling,
                "sampling ends at 193 ns with the synchronizer's whole carrier cycle carried forward");
            RunFor(769);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, Empty, "the result is still pending after 962 ns");
            RunFor(1);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, EndOfSequence | EndOfConversion,
                "the triggered conversion completes at 963 ns");
            Equal(bus.ReadDoubleWord(ResultFifo), 0x30523, "the synchronized trigger provides the selected channel and sample");
            Console.WriteLine("ADC fractional PLL trigger handoff checks passed");
        }

        public static void CheckYuntuADCExactPrescaler(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var adc0 = (YuntuADC)machine["sysbus.adc0"];
            const uint startupAndConversionFlags = Ready | ConversionFlags;
            StartTwoChannelTimingCheck(bus, adc0, 0x601);
            RunFor(800);
            bus.WriteDoubleWord(ClockControl, 0);
            RunFor(1000);
            Equal(bus.ReadDoubleWord(Status) & startupAndConversionFlags, Ready | Empty, "the gated ADC is ready with sampling pending");
            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            RunFor(949);
            Equal(bus.ReadDoubleWord(Status) & startupAndConversionFlags, Ready | Empty, "sampling remains pending at 1749 active ns");
            RunFor(1);
            Equal(bus.ReadDoubleWord(Status) & startupAndConversionFlags, Ready | Empty | EndOfSampling,
                "21 active source cycles end sampling at 1750 ns");
            RunFor(6999);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, Empty, "the first conversion remains pending at 8749 active ns");
            RunFor(1);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, EndOfConversion,
                "105 active source cycles deliver the first conversion at 8750 ns");
            Equal(bus.ReadDoubleWord(ResultFifo), 0x30123, "first result with divisor seven");
            RunFor(8166);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, Empty, "the second result is pending one ns before its deadline");
            RunFor(1);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, EndOfSequence | EndOfConversion, "the second result completes the sequence");
            Equal(bus.ReadDoubleWord(ResultFifo), 0x70abc, "second result with divisor seven");
            machine.Reset();
            CheckGuestPrescalerChange(machine);
            Console.WriteLine("ADC exact prescaler checks passed");
        }

        private static void CheckGuestPrescalerChange(IMachine machine)
        {
            var bus = machine.SystemBus;
            var adc = (YuntuADC)machine["sysbus.adc0"];
            var cpu = (CortexM)machine["sysbus.cpu"];
            const uint vectors = 0x20000000, code = 0x20000100, observations = 0x20000500;
            const uint fircDividedByEight = 0x00070101, sixBitResolution = 3 << 8;
            const uint slowTiming = 0x30c, fastTiming = 0xc;
            const uint nvicPendingADC0 = 0xe000e204, adc0Interrupt = 1 << (39 - 32);
            cpu.IsHalted = true;
            bus.WriteDoubleWord(ClockControl, fircDividedByEight);
            bus.WriteDoubleWord(Timing, slowTiming);
            bus.WriteDoubleWord(Config, sixBitResolution);
            bus.WriteDoubleWord(InterruptEnable, EndOfConversion);
            bus.WriteByte(ChannelSelect, 7);
            adc.SetSample(7, 0xace);
            bus.WriteDoubleWord(Control, 1);
            RunFor(4_100);
            Equal(bus.ReadDoubleWord(Status) & (Ready | Empty), Ready | Empty, "ADC is ready at the initial 3 MHz rate");

            cpu.PerformanceInMips = 100;
            // Retiming the first sampling cycle at 12 MHz makes the ten total cycles take 834 ns.
            cpu.AssembleBlock(code, $@"
movw r0, #0
movt r0, #0x4004
movw r1, #0x0500
movt r1, #0x2000
ldr r2, ={nvicPendingADC0}
movs r3, #4
movs r4, #{fastTiming}
str r3, [r0, #8]
.rept 12
nop
.endr
str r4, [r0, #0x10]
.rept 73
nop
.endr
ldr r3, [r2]
str r3, [r1]
.rept 25
nop
.endr
ldr r3, [r2]
str r3, [r1, #4]
b .
");
            bus.WriteDoubleWord(observations, uint.MaxValue);
            bus.WriteDoubleWord(observations + 4, uint.MaxValue);
            bus.WriteDoubleWord(vectors, 0x20003000);
            bus.WriteDoubleWord(vectors + 4, code | 1);
            cpu.VectorTableOffset = vectors;
            cpu.IsHalted = false;
            try
            {
                RunFor(1_000_000);
            }
            finally
            {
                cpu.IsHalted = true;
            }

            Equal(bus.ReadDoubleWord(observations), 0, "the prescaler change does not complete the sample early");
            Equal(bus.ReadDoubleWord(observations + 4), adc0Interrupt, "the guest sees EOC before the original slower deadline");
            Equal(bus.ReadDoubleWord(ResultFifo), 0x7002b, "the retimed conversion publishes exactly one tagged sample");
            Equal(bus.ReadDoubleWord(Status) & Empty, Empty, "the original conversion deadline does not produce a second sample");
        }

        public static void CheckYuntuADCCombinedPrescalers(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var adc = (YuntuADC)machine["sysbus.adc0"];
            const uint fircDividedBySeven = 0x00060101, fircDividedByEight = 0x00070101;
            const uint startupAndConversionFlags = Ready | ConversionFlags;
            bus.WriteDoubleWord(ClockControl, fircDividedBySeven);
            bus.WriteDoubleWord(Timing, 0x118); // PRS=1, STCNT=24.
            bus.WriteDoubleWord(Sampling, 4);
            bus.WriteDoubleWord(Config, 0);
            bus.WriteByte(ChannelSelect, 3);
            adc.SetSample(3, 0x123);
            bus.WriteDoubleWord(Control, 1);
            RunFor(3499);
            Equal(bus.ReadDoubleWord(Status) & startupAndConversionFlags, Empty, "startup is pending at 3499 ns");
            RunFor(1);
            Equal(bus.ReadDoubleWord(Status) & startupAndConversionFlags, Ready | Empty, "336 FIRC cycles finish startup");

            bus.WriteDoubleWord(Control, 4);
            RunFor(333);
            bus.WriteDoubleWord(ClockControl, fircDividedBySeven & ~1u);
            RunFor(1000);
            Equal(bus.ReadDoubleWord(Status) & ConversionFlags, Empty, "IPC gate suspends sampling");
            bus.WriteDoubleWord(ClockControl, fircDividedBySeven);
            RunFor(541);
            Equal(bus.ReadDoubleWord(Status) & ConversionFlags, Empty, "sampling is pending at 874 active ns");
            RunFor(1);
            Equal(bus.ReadDoubleWord(Status) & ConversionFlags, Empty | EndOfSampling, "84 FIRC cycles end sampling");
            RunFor(1749);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, Empty, "conversion is pending at 2624 active ns");
            RunFor(1);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, EndOfSequence | EndOfConversion, "252 FIRC cycles deliver the result");
            Equal(bus.ReadDoubleWord(ResultFifo), 0x30123, "first result with both dividers");

            bus.WriteDoubleWord(Status, EndOfSampling | EndOfSequence);
            RunFor(4000);
            adc.SetSample(3, 0x456);
            bus.WriteDoubleWord(Control, 4);
            RunFor(200);
            bus.WriteDoubleWord(ClockControl, fircDividedByEight);
            RunFor(833);
            Equal(bus.ReadDoubleWord(Status) & ConversionFlags, Empty, "sampling is pending before five cycles at the new rate");
            RunFor(1);
            Equal(bus.ReadDoubleWord(Status) & ConversionFlags, Empty | EndOfSampling, "divider change keeps the completed cycle");
            RunFor(1999);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, Empty, "conversion preserves its partial FIRC cycle");
            RunFor(1);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, EndOfSequence | EndOfConversion, "conversion finishes at the new rate");
            Equal(bus.ReadDoubleWord(ResultFifo), 0x30456, "second result uses the new IPC divider");
            Console.WriteLine("ADC combined prescaler checks passed");
        }

        public static void CheckYuntuADCWatchdogAndFIFO(this IMachine machine)
        {
            var bus = machine.SystemBus;
            var adc0 = (YuntuADC)machine["sysbus.adc0"];
            CheckWatchdog(bus, adc0, (YuntuADC)machine["sysbus.adc1"]);
            CheckFIFOOverrun(bus, adc0);
            Console.WriteLine("ADC watchdog and FIFO checks passed");
        }

        private static void CheckWatchdog(IBusController bus, YuntuADC adc0, YuntuADC adc1)
        {
            const uint watchdogEnable = 1 << 7, singleChannel = 1 << 6;
            const uint adc1Offset = 0x1000, adc1Clock = ClockControl + 4;
            const uint tmuADC1TriggerSource = TMUADC0TriggerSource + 4;
            const uint adc0WatchdogSource = 31, adc1WatchdogSource = 33;
            const uint adc1HardwareTriggerRoute = 0x80001, adc0HardwareTriggerRoute = 0x10001;
            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            bus.WriteDoubleWord(adc1Clock, SIRCEnabled);
            bus.WriteDoubleWord(TMUClockControl, 1);
            bus.WriteDoubleWord(CIMControl, adc1HardwareTriggerRoute);
            bus.WriteDoubleWord(tmuADC1TriggerSource, adc0WatchdogSource);
            bus.WriteDoubleWord(Timing, 12);
            bus.WriteDoubleWord(Timing + adc1Offset, 12);
            bus.WriteDoubleWord(Config, 0);
            bus.WriteDoubleWord(Config + adc1Offset, HardwareTrigger);
            bus.WriteByte(ChannelSelect, 3);
            bus.WriteByte(ChannelSelect + adc1Offset, 4);
            adc0.SetSample(3, 0x789);
            adc1.SetSample(4, 0x345);
            bus.WriteDoubleWord(WatchdogControl, watchdogEnable | singleChannel | 7);
            bus.WriteDoubleWord(WatchdogThreshold, 0x06000400);
            bus.WriteDoubleWord(Control, 5);
            bus.WriteDoubleWord(Control + adc1Offset, 5);
            RunFor(6000);
            Equal(bus.ReadDoubleWord(ResultFifo), 0x30789, "ADC0 conversion completes on channel 3");
            Equal(bus.ReadDoubleWord(Status) & WatchdogFlag, 0, "watchdog ignores the unselected channel");
            Equal(bus.ReadDoubleWord(Control + adc1Offset), 5, "ADC1 stays armed without a watchdog event");

            bus.WriteDoubleWord(WatchdogControl, watchdogEnable | singleChannel | 3);
            bus.WriteDoubleWord(Control, 4);
            RunFor(5000);
            Equal(bus.ReadDoubleWord(Status) & WatchdogFlag, WatchdogFlag, "watchdog detects the selected input above the window");
            Equal(adc0.IRQ.IsSet ? 1u : 0u, 0, "watchdog IRQ stays masked");
            Equal(bus.ReadDoubleWord(ResultFifo + adc1Offset), 0x40345, "ADC0 watchdog triggers ADC1 through TMU");
            Equal(bus.ReadDoubleWord(ResultFifo), 0x30789, "watchdog leaves the original ADC0 result available");

            bus.WriteDoubleWord(InterruptEnable, WatchdogFlag);
            bus.WriteDoubleWord(Status, WatchdogFlag);
            RunFor(490);
            Equal(adc0.IRQ.IsSet ? 1u : 0u, 1, "IRQ stays high before watchdog acknowledgement");
            Equal(bus.ReadDoubleWord(Status) & WatchdogFlag, WatchdogFlag, "watchdog flag stays high before acknowledgement");
            RunFor(20);
            Equal(adc0.IRQ.IsSet ? 1u : 0u, 0, "watchdog acknowledgement lowers the IRQ");
            Equal(bus.ReadDoubleWord(Status) & WatchdogFlag, 0, "watchdog acknowledgement clears the flag");

            bus.WriteDoubleWord(CIMControl, adc0HardwareTriggerRoute);
            bus.WriteDoubleWord(TMUADC0TriggerSource, adc1WatchdogSource);
            bus.WriteDoubleWord(Config, HardwareTrigger);
            bus.WriteDoubleWord(Config + adc1Offset, 2 << 8); // Eight-bit resolution.
            bus.WriteDoubleWord(WatchdogControl + adc1Offset, watchdogEnable);
            bus.WriteDoubleWord(WatchdogThreshold + adc1Offset, 0x83400340); // One code at eight bits, in 12-bit units.
            bus.WriteDoubleWord(Control, 4);
            adc1.SetSample(4, 0x350);
            bus.WriteDoubleWord(Control + adc1Offset, 4);
            RunFor(5000);
            Equal(bus.ReadDoubleWord(Status + adc1Offset) & WatchdogFlag, 0, "ADC1 rejects the code above the shifted upper limit");
            Equal(bus.ReadDoubleWord(ResultFifo + adc1Offset), 0x40035, "the out-of-window result is still queued");
            Equal(bus.ReadDoubleWord(Status) & Empty, Empty, "ADC0 receives no trigger outside the selected window");

            adc1.SetSample(4, 0x345);
            bus.WriteDoubleWord(Control + adc1Offset, 4);
            RunFor(5000);
            Equal(bus.ReadDoubleWord(Status + adc1Offset) & WatchdogFlag, WatchdogFlag,
                "ADC1 watchdog compares the quantized result at the boundary");
            Equal(bus.ReadDoubleWord(ResultFifo + adc1Offset), 0x40034, "eight-bit conversion result");
            Equal(bus.ReadDoubleWord(ResultFifo), 0x30789, "ADC1 watchdog triggers ADC0 through TMU");
        }

        private static void CheckFIFOOverrun(IBusController bus, YuntuADC adc0)
        {
            const uint eightChannels = 7u << 24, dmaWatermarkFifteen = 0xf1;
            const uint overwrite = 1u << 30, waitForFIFO = 1u << 21;
            const uint fifoFlags = Full | Overrun | EndOfSequence;
            const uint dmaMux = 0x40008040, dmaRequests = 0x4000801c;
            const uint newResult = 0x100a16;

            void ConvertGroup(int first, uint control, ulong duration)
            {
                for(var slot = 0; slot < 8; slot++)
                {
                    var channel = first + slot;
                    adc0.SetSample(channel, (uint)(0x100 + channel));
                    bus.WriteByte(ChannelSelect + (uint)slot, (byte)channel);
                }
                bus.WriteDoubleWord(Control, control);
                RunFor(duration);
            }

            void CheckOriginalResults(uint first, uint end)
            {
                for(var channel = first; channel < end; channel++)
                {
                    Equal(bus.ReadDoubleWord(ResultFifo), (channel << 16) + 0x100 + channel, $"FIFO order for channel {channel}");
                }
            }

            bus.WriteDoubleWord(ClockControl, SIRCEnabled | SoftwareReset);
            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            bus.WriteDoubleWord(InterruptEnable, Overrun);
            bus.WriteDoubleWord(Timing, 12);
            bus.WriteDoubleWord(Config, eightChannels | dmaWatermarkFifteen);
            bus.WriteDoubleWord(DMAClockControl, 1);
            bus.WriteByte(dmaMux, 42);
            ConvertGroup(0, 5, 14_000);
            Equal(bus.ReadDoubleWord(Status) & Full, 0, "FIFO remains below capacity after eight results");
            Equal(bus.ReadDoubleWord(dmaRequests) & 1, 0, "DMA request remains low below the watermark");
            ConvertGroup(8, 4, 12_000);
            Equal(bus.ReadDoubleWord(Status) & Full, Full, "the sixteenth result fills the FIFO");
            Equal(bus.ReadDoubleWord(dmaRequests) & 1, 1, "the sixteenth result raises the DMA request");
            Equal(adc0.IRQ.IsSet ? 1u : 0u, 0, "a full FIFO alone does not raise the overrun IRQ");

            const uint busClockOnly = 1; // Enable the bus clock with IPC.SRCSEL set to No Clock.
            bus.WriteDoubleWord(ClockControl, busClockOnly);
            Equal(bus.ReadDoubleWord(dmaRequests) & 1, 1, "stopping the functional clock preserves the pending DMA request");
            bus.WriteDoubleWord(ClockControl, 0);
            Equal(bus.ReadDoubleWord(dmaRequests) & 1, 0, "the ADC bus clock gate lowers the DMA request");
            bus.WriteDoubleWord(ClockControl, busClockOnly);
            Equal(bus.ReadDoubleWord(dmaRequests) & 1, 1, "restoring the bus clock exposes the queued results to DMA");
            bus.WriteDoubleWord(ClockControl, SIRCEnabled);

            bus.WriteDoubleWord(Config, 0);
            bus.WriteByte(ChannelSelect, 16);
            adc0.SetSample(16, 0xa16);
            bus.WriteDoubleWord(Control, 4);
            RunFor(3000);
            Equal(bus.ReadDoubleWord(Status) & (Overrun | Full), Overrun | Full, "conversion with a full FIFO latches overrun");
            Equal(adc0.IRQ.IsSet ? 1u : 0u, 1, "ADC raises the unmasked overrun IRQ");
            CheckOriginalResults(0, 16);

            bus.WriteDoubleWord(Status, Overrun);
            bus.WriteDoubleWord(Config, overwrite | eightChannels);
            ConvertGroup(0, 4, 12_000);
            ConvertGroup(8, 4, 12_000);
            bus.WriteDoubleWord(Config, overwrite);
            bus.WriteByte(ChannelSelect, 16);
            bus.WriteDoubleWord(Control, 4);
            RunFor(3000);
            CheckOriginalResults(0, 15);
            Equal(bus.ReadDoubleWord(ResultFifo), newResult, "overwrite replaces the newest word");

            bus.WriteDoubleWord(Status, Overrun | EndOfSequence);
            bus.WriteDoubleWord(Config, waitForFIFO | eightChannels);
            ConvertGroup(0, 4, 12_000);
            ConvertGroup(8, 4, 12_000);
            bus.WriteDoubleWord(Status, EndOfSequence);
            bus.WriteDoubleWord(Config, waitForFIFO);
            bus.WriteByte(ChannelSelect, 16);
            bus.WriteDoubleWord(Control, 4);
            RunFor(10_000);
            Equal(bus.ReadDoubleWord(Status) & fifoFlags, Full, "WAIT keeps the FIFO full without overrun");
            Equal(bus.ReadDoubleWord(Control), 5, "WAIT holds the conversion request");
            Equal(bus.ReadDoubleWord(ResultFifo), 0x100, "the first read frees space in the FIFO");
            RunFor(2200);
            Equal(bus.ReadDoubleWord(Status) & fifoFlags, 0, "WAIT restarts stabilization before completing the held conversion");
            Equal(bus.ReadDoubleWord(Control), 5, "ADSTART remains set during stabilization and conversion");
            RunFor(200);
            Equal(bus.ReadDoubleWord(Status) & fifoFlags, Full | EndOfSequence, "the held conversion completes without overrun");
            Equal(bus.ReadDoubleWord(Control), 1, "the final conversion clears ADSTART");
            CheckOriginalResults(1, 16);
            Equal(bus.ReadDoubleWord(ResultFifo), newResult, "the held conversion appends after the older FIFO entries");

            bus.WriteDoubleWord(Config, eightChannels);
            ConvertGroup(0, 4, 12_000);
            ConvertGroup(8, 4, 12_000);
            Equal(bus.ReadDoubleWord(Status) & fifoFlags, Full | EndOfSequence, "the FIFO also fills with WAIT disabled");
            Equal(bus.ReadDoubleWord(Control), 1, "ADC is idle before enabling WAIT");
            bus.WriteDoubleWord(Config, waitForFIFO);
            CheckOriginalResults(0, 1);
            bus.WriteDoubleWord(Status, EndOfSequence);
            bus.WriteByte(ChannelSelect, 16);
            bus.WriteDoubleWord(Control, 4);
            RunFor(2200);
            Equal(bus.ReadDoubleWord(Status) & fifoFlags, 0, "enabling WAIT on a full FIFO requires stabilization on the next conversion");
            RunFor(200);
            Equal(bus.ReadDoubleWord(Status) & fifoFlags, Full | EndOfSequence, "conversion after late WAIT enable refills the FIFO");
            CheckOriginalResults(1, 16);
            Equal(bus.ReadDoubleWord(ResultFifo), newResult, "late WAIT enable preserves the order of queued results");
        }

        private static void StartTwoChannelTimingCheck(IBusController bus, YuntuADC adc, uint timing)
        {
            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            bus.WriteDoubleWord(Timing, timing);
            bus.WriteDoubleWord(Sampling, 0);
            bus.WriteDoubleWord(Config, 1u << 24); // Two conversion slots.
            bus.WriteDoubleWord(ChannelSelect, 0x0703);
            adc.SetSample(3, 0x123);
            adc.SetSample(7, 0xabc);
            bus.WriteDoubleWord(Control, 5);
        }

        private static void RouteCIMSoftwareTriggerToADC0(IBusController bus)
        {
            bus.WriteDoubleWord(TMUClockControl, 1);
            bus.WriteDoubleWord(CIMControl, 0x10001);
            bus.WriteDoubleWord(TMUADC0TriggerSource, 63); // CIM software trigger.
        }

        private static void CheckRegisters(IMachine machine)
        {
            var bus = machine.SystemBus;
            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            bus.WriteDoubleWord(InterruptEnable, uint.MaxValue);
            Equal(bus.ReadDoubleWord(InterruptEnable), 0x9f, "INTE ignores reserved bits");
            bus.WriteDoubleWord(Config, uint.MaxValue);
            Equal(bus.ReadDoubleWord(Config), 0x47f00bf1, "CFG0 ignores reserved bits");
            bus.WriteDoubleWord(Sampling, uint.MaxValue);
            Equal(bus.ReadDoubleWord(Sampling), 0xff, "SMP has an eight-bit counter");

            for(var offset = 0x20u; offset < 0x4c; offset += 4)
            {
                if(offset == 0x2c || offset == 0x30)
                {
                    continue;
                }
                bus.WriteDoubleWord(ADC0 + offset, uint.MaxValue);
                Equal(bus.ReadDoubleWord(ADC0 + offset), 0, $"reserved offset 0x{offset:x}");
            }

            bus.WriteDoubleWord(ChannelSelect, 0xfb9ad9f8);
            Equal(bus.ReadDoubleWord(ChannelSelect), 0x1b1a1918, "four channel selectors packed in one word");
            bus.WriteByte(ChannelSelect + 1, 0xe3);
            bus.WriteWord(ChannelSelect + 2, 0xf7e4);
            Equal(bus.ReadDoubleWord(ChannelSelect), 0x17040318, "byte and halfword writes preserve neighbouring channels");
            bus.WriteDoubleWord(ChannelSelect + 4, 0xfeddbc9b);
            Equal(bus.ReadByte(ChannelSelect + 7), 0x1e, "the eighth selector contains five bits");
            Equal(bus.ReadDoubleWord(ChannelSelect + 4), 0x1e1d1c1b, "the second packed word preserves slot order");

            bus.WriteDoubleWord(ClockControl, SIRCEnabled | SoftwareReset);
            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            Equal(bus.ReadDoubleWord(InterruptEnable), 0, "software reset clears INTE");
            Equal(bus.ReadDoubleWord(Config), 0x07000010, "software reset restores CFG0");
            Equal(bus.ReadDoubleWord(Sampling), 2, "software reset restores SMP");
            Equal(bus.ReadDoubleWord(ChannelSelect), 0, "software reset clears selectors 0 to 3");
            Equal(bus.ReadDoubleWord(ChannelSelect + 4), 0, "software reset clears selectors 4 to 7");
        }

        private static void CheckFifoHalfwordAccess(IMachine machine)
        {
            var bus = machine.SystemBus;
            var adc = (YuntuADC)machine["sysbus.adc0"];
            var dma = (YuntuDMA)machine["sysbus.dma"];
            const uint destination = 0x20000500;
            const uint dmaRegisters = 0x40008000;
            const uint descriptor = 0x40008400;

            bus.WriteDoubleWord(ClockControl, SIRCEnabled);
            bus.WriteDoubleWord(DMAClockControl, 1);
            bus.WriteDoubleWord(Timing, 12);
            bus.WriteDoubleWord(Config, 0x01000011); // Two samples, DMA watermark one.
            bus.WriteByte(ChannelSelect, 3);
            bus.WriteByte(ChannelSelect + 1, 7);
            adc.SetSample(3, 0x1a9);
            adc.SetSample(7, 0x8e2);
            bus.WriteDoubleWord(destination, 0xaaaaaaaa);
            bus.WriteDoubleWord(dmaRegisters + 0x40, 42); // Request 42 is ADC0.
            bus.WriteDoubleWord(descriptor, ResultFifo);
            bus.WriteDoubleWord(descriptor + 4, 0x01010000);
            bus.WriteDoubleWord(descriptor + 8, 4);
            bus.WriteDoubleWord(descriptor + 0x10, destination);
            bus.WriteDoubleWord(descriptor + 0x14, 0x10002);
            bus.WriteDoubleWord(descriptor + 0x1c, 0x18008);
            bus.WriteDoubleWord(dmaRegisters + 0x18, 1);
            bus.WriteDoubleWord(Control, 5);

            RunFor(3666);
            Equal(bus.ReadDoubleWord(destination), 0xaaaaaaaa, "watermark keeps the first sample queued");
            Equal(bus.ReadDoubleWord(Status) & 0x44, 4, "the first sample is ready");
            Equal(bus.ReadDoubleWord(dmaRegisters + 0x1c) & 1, 0, "DMA is idle below the watermark");
            RunFor(1);
            Equal(bus.ReadDoubleWord(destination), 0x08e201a9, "DMA packs the two halfwords in conversion order");
            Equal(bus.ReadDoubleWord(dmaRegisters + 0xc), 0, "DMA completes without errors");
            Equal(dma.Connections[0].IsSet ? 1u : 0u, 1, "DMA completion IRQ");
            Equal(bus.ReadDoubleWord(Status) & 0x4c, 0x48, "DMA drains FIFO and clears EOC");
            Equal(bus.ReadDoubleWord(dmaRegisters + 0x1c) & 1, 0, "DMA request drops when the FIFO drains");

            bus.WriteDoubleWord(Status, EndOfSequence);
            bus.WriteDoubleWord(InterruptEnable, EndOfConversion);
            bus.WriteDoubleWord(Config, 0x02000000); // Three channels, DMA disabled.
            bus.WriteByte(ChannelSelect + 2, 10);
            adc.SetSample(10, 0x456);
            bus.WriteDoubleWord(Control, 4);
            RunFor(2667);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, EndOfConversion, "two results are ready before the third channel finishes");
            Equal(adc.IRQ.IsSet ? 1u : 0u, 1, "EOC asserts the IRQ with two queued results");
            Equal(bus.ReadWord(ResultFifo), 0x1a9, "a halfword consumes the first result and returns only the data");
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, 0, "a halfword clears EOC while the second result remains queued");
            Equal(adc.IRQ.IsSet ? 1u : 0u, 0, "a nonempty FIFO does not keep the cleared EOC IRQ asserted");

            RunFor(1332);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, 0, "the third result is pending at 3999 ns");
            RunFor(1);
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, EndOfSequence | EndOfConversion, "the third result sets EOC again and completes the sequence");
            Equal(adc.IRQ.IsSet ? 1u : 0u, 1, "a new conversion asserts the EOC IRQ again");
            Equal(bus.ReadDoubleWord(ResultFifo), 0x708e2, "a word reads the earlier pending result with its channel ID");
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, EndOfSequence, "a word clears EOC, preserves EOSEQ and leaves the third result queued");
            Equal(adc.IRQ.IsSet ? 1u : 0u, 0, "the EOC IRQ clears again after the word read");
            Equal(bus.ReadDoubleWord(ResultFifo), 0xa0456, "another word reads the last result");
            Equal(bus.ReadDoubleWord(Status) & ResultFlags, EndOfSequence | Empty, "only the final read empties the FIFO");
        }

        private static void RunFor(ulong nanoseconds)
            => EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(nanoseconds));

        private static void Equal(uint actual, uint expected, string description)
        {
            if(actual != expected)
            {
                throw new RecoverableException($"{description}: expected 0x{expected:x}, got 0x{actual:x}");
            }
        }

        private const uint ADC0 = 0x40040000;
        private const uint Status = ADC0, InterruptEnable = ADC0 + 4, Control = ADC0 + 8;
        private const uint Config = ADC0 + 0xc, Timing = ADC0 + 0x10, Sampling = ADC0 + 0x14;
        private const uint WatchdogControl = ADC0 + 0x18, WatchdogThreshold = ADC0 + 0x1c;
        private const uint ChannelSelect = ADC0 + 0x2c, ResultFifo = ADC0 + 0x4c;
        private const uint ClockControl = 0x4007d100;
        private const uint DMAClockControl = 0x4007d020;
        private const uint TMUClockControl = 0x4007d120, TMUADC0TriggerSource = 0x4004800c;
        private const uint CIMControl = 0x4007b000, CIMSoftwareTrigger = CIMControl + 0x14;
        private const uint SIRCEnabled = 0x201, SoftwareReset = 2;
        private const uint Ready = 1, EndOfSampling = 2, EndOfConversion = 4, EndOfSequence = 8;
        private const uint Overrun = 0x10, Full = 0x20, Empty = 0x40, WatchdogFlag = 0x80;
        private const uint HardwareTrigger = 0x800;
        private const uint ResultFlags = Empty | EndOfSequence | EndOfConversion, ConversionFlags = ResultFlags | EndOfSampling;
    }
}
