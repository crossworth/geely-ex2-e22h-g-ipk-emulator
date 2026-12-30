using System;
using System.Buffers.Binary;
using Antmicro.Renode.Core;
using Antmicro.Renode.Core.CAN;
using Antmicro.Renode.Core.Structure.Registers;

namespace Antmicro.Renode.Peripherals.CAN
{
    public partial class IPKFlexCAN
    {
        public GPIO EnhancedFifoIRQ { get; } = new GPIO();

        private void DefineEnhancedFifo()
        {
            if(enhancedRxFifoSize == 0)
            {
                return;
            }
            Registers.EnhancedRxFifoControl.Define(this)
                .WithValueField(0, 32, valueProviderCallback: _ => enhancedControl,
                    writeCallback: (_, value) => WriteEnhancedControl((uint)value));
            Registers.EnhancedRxFifoInterruptEnable.Define(this)
                .WithReservedBits(0, 28)
                .WithValueField(28, 4, valueProviderCallback: _ => enhancedInterruptMask >> 28,
                    writeCallback: (_, value) =>
                    {
                        enhancedInterruptMask = (uint)value << 28;
                        UpdateFifoSignals(BusClockEnabled);
                    });
            Registers.EnhancedRxFifoStatus.Define(this)
                .WithValueField(0, 32, valueProviderCallback: _ => EnhancedStatus,
                    writeCallback: (_, value) => WriteEnhancedStatus((uint)value));
            Registers.EnhancedRxFifoFilterElement.Define32Many(this, EnhancedFilterWords, (register, index) =>
                register.WithValueField(0, 32, valueProviderCallback: _ => ReadEnhancedFilter(index, byteEnable: 0xf),
                    writeCallback: (_, value) =>
                    {
                        if(Freeze)
                        {
                            enhancedFilters[index] = (uint)value;
                        }
                    }));
        }

        private void ResetEnhancedFifo()
        {
            enhancedControl = enhancedInterruptMask = enhancedFlags = 0;
            ClearEnhancedFifo();
        }

        private void ClearEnhancedFifo()
        {
            enhancedHeadGeneration++;
            enhancedHead = enhancedCount = 0;
        }

        private void WriteEnhancedControl(uint value)
        {
            if(!Freeze)
            {
                return;
            }
            enhancedControl = value & EnhancedControlMask;
            if(legacyFifoEnable.Value)
            {
                enhancedControl &= ~EnhancedEnable;
            }
            if(!EnhancedFifoEnabled)
            {
                ClearEnhancedFifo();
            }
            UpdateFifoSignals(BusClockEnabled);
        }

        private void WriteEnhancedStatus(uint value)
        {
            enhancedFlags &= ~(value & EnhancedInterrupts);
            if((value & EnhancedClear) != 0 && Freeze)
            {
                ClearEnhancedFifo();
            }
            else if(EnhancedFifoEnabled && !receiveDMAEnable.Value && (value & EnhancedDataAvailable) != 0 && enhancedCount != 0)
            {
                AdvanceEnhancedFifo();
                if(enhancedCount != 0)
                {
                    enhancedFlags |= EnhancedDataAvailable;
                }
            }
            UpdateFifoSignals(BusClockEnabled);
        }

        private bool IsEnhancedFifoMemory(long offset)
            => offset >= (long)Registers.EnhancedRxFifo
                && offset < (long)Registers.EnhancedRxFifo + enhancedMemory.Length * sizeof(uint);

        private static int EnhancedMemoryWord(long offset) => (int)((offset - (long)Registers.EnhancedRxFifo) / sizeof(uint));

        private uint ReadEnhancedFifo(long offset, uint byteEnable)
        {
            var word = EnhancedMemoryWord(offset);
            if(MemoryInitializationAllowed)
            {
                return ReadEnhancedFifoWord(word / EnhancedSlotWords, word % EnhancedSlotWords, byteEnable);
            }
            if(!EnhancedFifoEnabled || word >= EnhancedOutputWords)
            {
                return 0;
            }
            if(enhancedCount == 0)
            {
                enhancedFlags |= EnhancedUnderflow;
                UpdateFifoSignals(BusClockEnabled);
                return 0;
            }

            // An ECC interrupt can clear and refill the same physical slot during the read.
            var generation = enhancedHeadGeneration;
            var lastDMAWord = receiveDMAEnable.Value && (byteEnable & 8) != 0 && word == ((enhancedControl >> 26) & 31);
            var value = ReadEnhancedFifoWord(enhancedHead, word, byteEnable);
            if(lastDMAWord && generation == enhancedHeadGeneration)
            {
                AdvanceEnhancedFifo();
                enhancedFlags &= ~(EnhancedDataAvailable | EnhancedWatermark);
                if(enhancedCount != 0)
                {
                    enhancedFlags |= EnhancedDataAvailable;
                }
                if(EnhancedWatermarkReached)
                {
                    enhancedFlags |= EnhancedWatermark;
                }
                UpdateFifoSignals(BusClockEnabled);
            }
            return value;
        }

        private uint ReadEnhancedFifoWord(int slot, int word, uint byteEnable)
        {
            var raw = enhancedMemory[slot * EnhancedSlotWords + word];
            var physicalAddress = EnhancedFifoInjectionBase + (uint)(slot * EnhancedOutputWords + word) * sizeof(uint);
            return word < EnhancedOutputWords && HostErrorInjectionEnabled(physicalAddress)
                ? ApplyHostMemoryECC(physicalAddress, raw, byteEnable) : raw;
        }

        private uint ReadEnhancedFilter(int word, uint byteEnable)
        {
            if(!Freeze)
            {
                return 0;
            }
            var raw = enhancedFilters[word];
            var physicalAddress = EnhancedFilterInjectionBase + (uint)word * sizeof(uint);
            return HostErrorInjectionEnabled(physicalAddress) ? ApplyHostMemoryECC(physicalAddress, raw, byteEnable) : raw;
        }

        private void AdvanceEnhancedFifo()
        {
            enhancedHeadGeneration++;
            enhancedHead = (enhancedHead + 1) % (int)enhancedRxFifoSize;
            enhancedCount--;
        }

        private bool HandleEnhancedFifoFrame(CANMessageFrame frame, SerialReception reception, ushort legacyTimestamp, out bool full)
        {
            full = false;
            if(frame.FDFormat ? !fdOperationEnabled.Value || frame.RemoteFrame || frame.Data.Length > 64
                : frame.Data.Length > 8)
            {
                return false;
            }
            if(!TryMatchEnhancedFilter(frame, out var hit))
            {
                // As with the legacy FIFO, a failed internal read stops matching this frame.
                return true;
            }
            if(hit < 0)
            {
                return false;
            }
            if(enhancedCount == enhancedRxFifoSize)
            {
                full = true;
                return false;
            }
            if(!TryReadSerialReception(reception, 64, out var header, out var data, legacyTimestamp)
                || !TryReadSerialReceiveTimestamp(reception, out var timestamp))
            {
                return true;
            }

            var slot = ((enhancedHead + enhancedCount) % (int)enhancedRxFifoSize) * EnhancedSlotWords;
            var entry = enhancedMemory.AsSpan(slot, EnhancedOutputWords);
            entry.Clear();
            entry[0] = header.Timestamp | ((uint)header.DataLength << 16)
                | (header.RemoteTransmissionRequest ? 1u << 20 : 0)
                | (header.IdExtendedBit ? 1u << 21 : 0)
                | (header.SubstituteRemoteRequest ? 1u << 22 : 0)
                | (header.ErrorStateIndicator ? 1u << 29 : 0)
                | (header.BitRateSwitch ? 1u << 30 : 0)
                | (header.ExtendedDataLength ? 1u << 31 : 0);
            entry[1] = header.ExtendedId;
            for(var i = 0; i < data.Length; i += sizeof(uint))
            {
                entry[2 + i / sizeof(uint)] = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(i));
            }
            var filterHitWord = 2 + (frame.Data.Length + 3) / 4;
            entry[filterHitWord] = (uint)hit;
            entry[filterHitWord + 1] = timestamp ?? 0;
            enhancedCount++;
            enhancedFlags |= EnhancedDataAvailable;
            if(EnhancedWatermarkReached)
            {
                enhancedFlags |= EnhancedWatermark;
            }
            UpdateFifoSignals(BusClockEnabled);
            return true;
        }

        private bool TryMatchEnhancedFilter(CANMessageFrame frame, out int hit)
        {
            hit = -1;
            var words = 2 * (1 + (int)((enhancedControl >> 8) & 63));
            var extendedWords = Math.Min(words, 2 * (int)((enhancedControl >> 16) & 127));
            var start = frame.ExtendedFormat ? 0 : extendedWords;
            var end = frame.ExtendedFormat ? extendedWords : words;
            var injectionBurst = InternalInjectionBurst;
            var injectionBase = EnhancedFilterInjectionBase;
            for(var index = start; index < end; index += 2)
            {
                var address = injectionBase + (uint)index * sizeof(uint);
                ulong dataXor = 0;
                if(address == injectionBurst && !TryGetReceiveReadXor(address, MemoryAccessSource.ReceiveMatching, out dataXor))
                {
                    return false;
                }
                var first = enhancedFilters[index] ^ (uint)dataXor;
                var second = enhancedFilters[index + 1] ^ (uint)(dataXor >> 32);
                if(frame.ExtendedFormat ? MatchesEnhancedFilter(frame, first >> 30, first, second, 0x1fffffffu, 1u << 29)
                    : MatchesStandardEnhancedFilter(frame, first))
                {
                    hit = index;
                    break;
                }
                if(!frame.ExtendedFormat && MatchesStandardEnhancedFilter(frame, second))
                {
                    hit = index + 1;
                    break;
                }
            }
            return true;
        }

        private static bool MatchesStandardEnhancedFilter(CANMessageFrame frame, uint filter)
            => MatchesEnhancedFilter(frame, filter >> 30, filter >> 16, filter, 0x7ffu, 1u << 11);

        private static bool MatchesEnhancedFilter(CANMessageFrame frame, uint scheme, uint primary,
            uint secondary, uint idMask, uint remoteBit)
        {
            var frameKey = frame.Id | (frame.RemoteFrame ? remoteBit : 0);
            var filterMask = idMask | remoteBit;
            var remoteMatches = ((frameKey ^ primary) & secondary & remoteBit) == 0;
            switch(scheme)
            {
                case 0:
                    return ((frameKey ^ primary) & secondary & filterMask) == 0;
                case 1:
                    return remoteMatches && frame.Id >= (secondary & idMask) && frame.Id <= (primary & idMask);
                case 2:
                    return frameKey == (primary & filterMask) || frameKey == (secondary & filterMask);
                default:
                    return false;
            }
        }

        private void UpdateFifoSignals(bool enabled)
        {
            var enhancedDMA = EnhancedFifoEnabled && receiveDMAEnable.Value;
            var enhancedInterrupts = enhancedDMA ? enhancedFlags & (EnhancedOverflow | EnhancedUnderflow) : enhancedFlags;
            EnhancedFifoIRQ.Set(enabled && EnhancedFifoEnabled && (enhancedInterrupts & enhancedInterruptMask) != 0);
            SetReceiveFifoDMARequest(enabled &&
                ((LegacyFifoUsesDMA && messageBufferInterrupt[LegacyRxFifoInterruptFramesAvailable].Value)
                    || (enhancedDMA && (enhancedFlags & EnhancedWatermark) != 0)));
        }

        private bool EnhancedFifoEnabled => (enhancedControl & EnhancedEnable) != 0;
        // AN14301 places this RAM after HR_TIME_STAMP.
        private uint EnhancedFifoInjectionBase => MailboxTimestampInjectionBase + numberOfMessageBuffers * sizeof(uint);
        private uint EnhancedFilterInjectionBase => EnhancedFifoInjectionBase + enhancedRxFifoSize * EnhancedOutputWords * sizeof(uint);
        private bool EnhancedWatermarkReached => enhancedCount > (enhancedControl & 31);
        private uint EnhancedStatus => enhancedFlags | (uint)enhancedCount
            | (EnhancedFifoEnabled && enhancedCount == 0 ? EnhancedEmpty : 0)
            | (EnhancedFifoEnabled && enhancedCount == enhancedRxFifoSize ? EnhancedFull : 0);

        private const int EnhancedFilterWords = 128, EnhancedSlotWords = 32, EnhancedOutputWords = 20;
        private const uint EnhancedControlMask = 0xfc7f3f1f, EnhancedEnable = 1u << 31;
        private const uint EnhancedFull = 1u << 16, EnhancedEmpty = 1u << 17, EnhancedClear = 1u << 27;
        private const uint EnhancedDataAvailable = 1u << 28, EnhancedWatermark = 1u << 29;
        private const uint EnhancedOverflow = 1u << 30, EnhancedUnderflow = 1u << 31;
        private const uint EnhancedInterrupts = EnhancedDataAvailable | EnhancedWatermark | EnhancedOverflow | EnhancedUnderflow;
        private readonly uint[] enhancedMemory;
        private readonly uint[] enhancedFilters = new uint[EnhancedFilterWords];
        private int enhancedHead, enhancedCount;
        private uint enhancedHeadGeneration;
        private uint enhancedControl, enhancedFlags, enhancedInterruptMask;
    }
}
