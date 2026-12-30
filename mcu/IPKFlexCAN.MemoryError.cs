using System;
using System.Linq;
using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.Memory;

namespace Antmicro.Renode.Peripherals.CAN
{
    public partial class IPKFlexCAN
    {
        public GPIO CorrectableMemoryError { get; } = new GPIO();
        public GPIO InternalNonCorrectableMemoryError { get; } = new GPIO();
        public GPIO HostNonCorrectableMemoryError { get; } = new GPIO();

        private bool MemoryInitializationAllowed => Freeze && writeMemoryInFreeze.Value && !legacyFifoEnable.Value;

        private void DefineReceiveInitializationRAM()
        {
            DefineReceiveMaskRAM(Registers.ReceiveGlobalMaskRAM, rxMessageBuffersGlobalMask, "RXMGMASK");
            DefineReceiveMaskRAM(Registers.LegacyFifoGlobalMaskRAM, legacyRxFifoGlobalMask, "RXFGMASK");
            DefineReceiveMaskRAM(Registers.Receive14MaskRAM, rxMessageBuffer14Mask, "RX14MASK");
            DefineReceiveMaskRAM(Registers.Receive15MaskRAM, rxMessageBuffer15Mask, "RX15MASK");
            Registers.LegacyFifoFilterHitRAM.Define32Many(this, LegacyRxFifoSize, (register, slot) => register
                .WithValueField(0, 32, valueProviderCallback: _ => ReadLegacyFilterHitRAM(slot), writeCallback: (_, value) =>
                {
                    if(MemoryInitializationAllowed)
                    {
                        legacyFilterHitRAM[slot] = (uint)value;
                    }
                }, name: $"RXFIR_{slot}"));
        }

        private void DefineReceiveMaskRAM(Registers register, IValueRegisterField mask, string name)
        {
            register.Define(this).WithValueField(0, 32, valueProviderCallback: _ => mask.Value, writeCallback: (_, value) =>
            {
                if(MemoryInitializationAllowed)
                {
                    mask.Value = value;
                }
            }, name: name);
        }

        private uint ReadLegacyFilterHitRAM(int slot)
        {
            var position = (slot + LegacyRxFifoSize - legacyFifoHead) % LegacyRxFifoSize;
            return position < legacyRxFifo.Count ? legacyRxFifo.ElementAt(position).FilterIndex : legacyFilterHitRAM[slot];
        }

        // Physical ECC addresses are packed after mailbox RAM, unlike the register aliases.
        private uint IndividualMaskInjectionBase => (uint)messageBufferRange.Size;
        private uint LegacyFilterHitInjectionBase => IndividualMaskInjectionBase + numberOfMessageBuffers * sizeof(uint);
        private uint GlobalMaskInjectionBase => LegacyFilterHitInjectionBase + 0x20;

        private uint? GlobalMaskInjectionAddress(Registers register) => register switch
        {
            Registers.RxMessageBuffersGlobalMask or Registers.ReceiveGlobalMaskRAM => GlobalMaskInjectionBase,
            Registers.LegacyRxFifoGlobalMask or Registers.LegacyFifoGlobalMaskRAM => GlobalMaskInjectionBase + 4,
            Registers.Receive14Mask or Registers.Receive14MaskRAM => GlobalMaskInjectionBase + 8,
            Registers.Receive15Mask or Registers.Receive15MaskRAM => GlobalMaskInjectionBase + 12,
            _ => null,
        };

        private uint? RegisterRAMInjectionAddress(long offset)
        {
            var maskOffset = offset - (long)Registers.ReceiveIndividualMask;
            if(Freeze && (ulong)maskOffset < (ulong)individualMaskBits.Length * sizeof(uint))
            {
                return IndividualMaskInjectionBase + (uint)maskOffset;
            }
            var resultOffset = offset - (long)Registers.LegacyFifoFilterHitRAM;
            if((ulong)resultOffset < LegacyRxFifoSize * sizeof(uint))
            {
                return LegacyFilterHitInjectionBase + (uint)resultOffset;
            }
            if((Registers)offset == Registers.LegacyRxFifoInformation && legacyRxFifo.Count != 0)
            {
                return LegacyFilterHitInjectionBase + (uint)legacyFifoHead * sizeof(uint);
            }
            return GlobalMaskInjectionAddress((Registers)offset) ?? TimestampInjectionAddress(offset);
        }

        private uint ApplyHostRegisterRAMECC(long register, uint physical, uint raw, uint byteEnable)
        {
            var value = ApplyHostMemoryECC(physical, raw, byteEnable);
            return (Registers)register == Registers.LegacyRxFifoInformation ? value & 0x1ff : value;
        }

        private bool TryReadReceiveRAMWord(uint physical, uint raw, MemoryAccessSource source, out uint value)
        {
            value = raw;
            var control = memoryErrorControl.Value;
            if((control & InternalErrorInjectionEnable) == 0 || physical != errorInjectionAddress.Value * sizeof(uint) || !BusClockEnabled)
            {
                return true;
            }
            value = ApplyMemoryECC(physical, raw, 0xf, source, out var nonCorrectable);
            if(nonCorrectable && (control & FreezeOnInternalError) != 0)
            {
                SetState(State.Freeze);
                return false;
            }
            return true;
        }

        private bool AdvanceLegacyRxFifo()
        {
            if(!legacyRxFifo.TryDequeue(out var entry))
            {
                return false;
            }
            legacyHeadGeneration++;
            legacyFilterHitRAM[legacyFifoHead] = entry.FilterIndex;
            legacyFifoHead = (legacyFifoHead + 1) % LegacyRxFifoSize;
            return true;
        }

        private void ResetLegacyRxFifo()
        {
            while(AdvanceLegacyRxFifo())
            {
                // Preserve the RAM words as the FIFO pointers are reset.
            }
            legacyFifoHead = 0;
        }

        private void DefineMemoryErrorRegisters()
        {
            Registers.MemoryErrorControl.Define(this, 0x800c0080)
                .WithValueField(0, 32, out memoryErrorControl, name: "MECR")
                .WithChangeCallback((_, __) => UpdateMemoryErrorInterrupts());
            Registers.ErrorInjectionAddress.Define(this)
                .WithReservedBits(0, 2)
                .WithValueField(2, 12, out errorInjectionAddress, name: "INJADDR_H")
                .WithReservedBits(14, 18);
            Registers.ErrorInjectionDataPattern.Define(this)
                .WithValueField(0, 32, out errorInjectionData, name: "DFLIP");
            Registers.ErrorInjectionParityPattern.Define(this)
                .WithValueField(0, 32, out errorInjectionParity, name: "PFLIP");
            Registers.ErrorReportAddress.Define(this)
                .WithValueField(0, 32, out errorReportAddress, FieldMode.Read, name: "RERRAR");
            Registers.ErrorReportData.Define(this)
                .WithValueField(0, 32, out errorReportData, FieldMode.Read, name: "RDATA");
            Registers.ErrorReportSyndrome.Define(this)
                .WithValueField(0, 32, out errorReportSyndrome, FieldMode.Read, name: "RERRSYNR");
            Registers.ErrorStatus.Define(this)
                .WithValueField(0, 32, out memoryErrorStatus, FieldMode.Read | FieldMode.WriteOneToClear, name: "ERRSR")
                .WithChangeCallback((_, __) => UpdateMemoryErrorInterrupts());

            RegistersCollection.AddBeforeWriteHook((long)Registers.MemoryErrorControl, (_, value) =>
            {
                var writable = errorConfigWriteEnable.Value && (memoryErrorControl.Value & ErrorConfigLock) == 0
                    ? ErrorControlMask : ErrorConfigLock;
                return ((uint)memoryErrorControl.Value & ~writable) | (value & writable);
            });
            RegistersCollection.AddBeforeWriteHook((long)Registers.ErrorInjectionParityPattern, (_, value) => value & 0x1f1f1f1f);
        }

        private bool HostErrorInjectionActive => (memoryErrorControl.Value & HostErrorInjectionEnable) != 0;
        private bool HostErrorInjectionEnabled(long offset) => HostErrorInjectionActive && offset == (long)(errorInjectionAddress.Value << 2);

        private ulong? InternalInjectionBurst => (memoryErrorControl.Value & InternalErrorInjectionEnable) != 0
            ? (errorInjectionAddress.Value << 2) & ~7UL : null;

        private uint ApplyHostMemoryECC(long offset, uint data, uint byteEnable)
        {
            var corrected = ApplyMemoryECC((uint)offset, data, byteEnable, MemoryAccessSource.Host, out var nonCorrectable);
            if(nonCorrectable)
            {
                throw new BusAccessException(BusAccessError.GenericError);
            }
            return corrected;
        }

        private bool TryApplyTransmitPayloadECC(ulong offset, Span<byte> payload)
        {
            if(InternalInjectionBurst is not { } burstStart)
            {
                return true;
            }

            var payloadStart = offset + MessageBufferStructure.MetaSize;
            var payloadReadSize = (payload.Length + 7) & ~7;
            if(burstStart < payloadStart || burstStart >= payloadStart + (uint)payloadReadSize)
            {
                return true;
            }

            if(!TryGetInternalReadXor(burstStart, MemoryAccessSource.TransmitMoveOut, out var dataXor))
            {
                return false;
            }
            if(dataXor != 0)
            {
                ApplyReadBurstXor(payload, (int)(burstStart - payloadStart), dataXor);
            }
            return true;
        }

        private static void ApplyReadBurstXor(Span<byte> data, int start, ulong dataXor)
        {
            var count = Math.Min(sizeof(ulong), data.Length - start);
            for(var index = 0; index < count; index++)
            {
                data[start + index] ^= (byte)(dataXor >> (8 * index));
            }
        }

        private bool TryGetReceiveReadXor(ulong burstStart, MemoryAccessSource source, out ulong dataXor)
        {
            if(TryGetInternalReadXor(burstStart, source, out dataXor))
            {
                return true;
            }
            SetState(State.Freeze);
            return false;
        }

        private bool TryGetTransmitArbitrationXor(ulong? selected, out ulong? injectionBurst, out ulong dataXor)
        {
            dataXor = 0;
            injectionBurst = InternalInjectionBurst;
            return injectionBurst is not { } burst || (burst != selected && !transmitFrames.Contains(burst))
                || TryGetInternalReadXor(burst, MemoryAccessSource.TransmitArbitration, out dataXor);
        }

        private bool TryGetInternalReadXor(ulong burstStart, MemoryAccessSource source, out ulong dataXor,
            ArrayMemory memory = null, uint memoryBase = 0)
        {
            dataXor = 0;
            var control = memoryErrorControl.Value;
            if((control & InternalErrorInjectionEnable) == 0)
            {
                return true;
            }
            var injectedWord = (uint)errorInjectionAddress.Value * sizeof(uint);
            if((injectedWord & ~7u) != burstStart || !BusClockEnabled)
            {
                return true;
            }

            var extend = (control & ExtendedErrorInjectionEnable) != 0;
            var reportWord = extend ? (uint)burstStart : injectedWord;
            var raw = memory is null ? ReadDefaultECCWord(reportWord) : memory.ReadDoubleWord((long)reportWord - memoryBase);
            var corrected = ApplyMemoryECC(reportWord, raw, 0xf, source, out var nonCorrectable, extendedInjection: extend);
            var difference = raw ^ corrected;
            // Both halves of an extended injection have the same correction mask.
            dataXor = extend ? difference | ((ulong)difference << 32) : (ulong)difference << (8 * (int)(injectedWord & 4u));
            return !nonCorrectable || (control & FreezeOnInternalError) == 0;
        }

        private uint ReadDefaultECCWord(uint physicalAddress)
        {
            var filterOffset = (long)physicalAddress - EnhancedFilterInjectionBase;
            return enhancedRxFifoSize != 0 && (ulong)filterOffset < EnhancedFilterWords * sizeof(uint)
                ? enhancedFilters[filterOffset / sizeof(uint)] : messageBuffers.ReadDoubleWord(physicalAddress);
        }

        private bool MemoryErrorRequestsFreeze => (memoryErrorControl.Value & FreezeOnInternalError) != 0
            && (memoryErrorStatus.Value & InternalNonCorrectableErrorFlag) != 0;

        private uint ApplyMemoryECC(uint offset, uint data, uint byteEnable, MemoryAccessSource source, out bool nonCorrectable,
            bool extendedInjection = false)
        {
            nonCorrectable = false;
            var dataPattern = (uint)errorInjectionData.Value;
            var parityPattern = (uint)errorInjectionParity.Value;
            var rawData = data ^ dataPattern;
            if((memoryErrorControl.Value & ECCDisable) != 0 || (dataPattern | parityPattern) == 0)
            {
                return rawData;
            }

            var correctedData = rawData;
            uint report = 0;
            var correctable = false;
            for(var lane = 0; lane < sizeof(uint); lane++)
            {
                var shift = lane * 8;
                var syndrome = GetECCSyndrome((byte)(dataPattern >> shift), (byte)(parityPattern >> shift));
                var enabled = (byteEnable & (1u << lane)) != 0;
                report |= (uint)(syndrome | (enabled ? 0x80 : 0)) << shift;
                if(!enabled || syndrome == 0)
                {
                    continue;
                }

                var dataBit = Array.IndexOf(DataSyndromes, syndrome);
                if(dataBit >= 0)
                {
                    correctedData ^= 1u << (shift + dataBit);
                    correctable = true;
                }
                else if((syndrome & (syndrome - 1)) == 0)
                {
                    correctable = true; // A single set bit identifies a parity bit.
                }
                else
                {
                    nonCorrectable = true;
                }
            }

            if(correctable || nonCorrectable)
            {
                ReportMemoryError(offset, rawData, report, source, correctable, nonCorrectable, extendedInjection);
            }
            return correctedData;
        }

        private void ReportMemoryError(uint address, uint data, uint syndrome, MemoryAccessSource source, bool correctable,
            bool nonCorrectable, bool extendedInjection)
        {
            var status = (uint)memoryErrorStatus.Value;
            if((memoryErrorControl.Value & ErrorReportDisable) == 0 && (status & NonCorrectableErrorFlags) == 0)
            {
                errorReportAddress.Value = address | ((uint)source << 16) | (nonCorrectable ? NonCorrectableReport : 0u);
                errorReportData.Value = data;
                errorReportSyndrome.Value = syndrome;
            }

            var flags = correctable ? CorrectableErrorFlag : 0u;
            if(nonCorrectable)
            {
                flags |= source == MemoryAccessSource.Host ? HostNonCorrectableErrorFlag : InternalNonCorrectableErrorFlag;
            }
            if((flags & InternalNonCorrectableErrorFlag) != 0 && (memoryErrorControl.Value & FreezeOnInternalError) != 0)
            {
                freezeEnable.Value = true;
                halt.Value = true;
            }
            // Extended injection reports the lower word, but both words contribute to the indication.
            var repeatedFlags = extendedInjection ? flags : status & flags;
            memoryErrorStatus.Value = status | flags | (repeatedFlags >> 16);
            UpdateMemoryErrorInterrupts();
        }

        private void UpdateMemoryErrorInterrupts()
        {
            var active = BusClockEnabled ? memoryErrorStatus.Value & memoryErrorControl.Value : 0;
            CorrectableMemoryError.Set((active & CorrectableErrorFlag) != 0);
            InternalNonCorrectableMemoryError.Set((active & InternalNonCorrectableErrorFlag) != 0);
            HostNonCorrectableMemoryError.Set((active & HostNonCorrectableErrorFlag) != 0);
        }

        private static byte GetECCSyndrome(byte data, byte parity)
        {
            // With clean memory, only the injected data and parity flips contribute to the syndrome.
            for(var bit = 0; bit < DataSyndromes.Length; bit++)
            {
                if((data & (1 << bit)) != 0)
                {
                    parity ^= DataSyndromes[bit];
                }
            }
            return parity;
        }

        private IFlagRegisterField errorConfigWriteEnable;
        private IValueRegisterField memoryErrorControl;
        private IValueRegisterField errorInjectionAddress;
        private IValueRegisterField errorInjectionData;
        private IValueRegisterField errorInjectionParity;
        private IValueRegisterField errorReportAddress;
        private IValueRegisterField errorReportData;
        private IValueRegisterField errorReportSyndrome;
        private IValueRegisterField memoryErrorStatus;
        private int legacyFifoHead;
        private uint legacyHeadGeneration;
        private readonly uint[] legacyFilterHitRAM = new uint[LegacyRxFifoSize];

        // FlexCAN single-data-bit syndromes, from bit 0 to bit 7 (MPC5777C RM, table 40-94).
        private static readonly byte[] DataSyndromes = { 0x1c, 0x16, 0x13, 0x19, 0x1a, 0x07, 0x15, 0x0e };

        private const uint ErrorControlMask = 0x800de380;
        private const uint ErrorConfigLock = 1u << 31;
        private const uint HostErrorInjectionEnable = 1u << 15;
        private const uint InternalErrorInjectionEnable = 1u << 14;
        private const uint ExtendedErrorInjectionEnable = 1u << 13;
        private const uint ErrorReportDisable = 1u << 9;
        private const uint ECCDisable = 1u << 8;
        private const uint FreezeOnInternalError = 1u << 7;
        private const uint CorrectableErrorFlag = 1u << 16;
        private const uint InternalNonCorrectableErrorFlag = 1u << 18;
        private const uint HostNonCorrectableErrorFlag = 1u << 19;
        private const uint NonCorrectableErrorFlags = HostNonCorrectableErrorFlag | InternalNonCorrectableErrorFlag;
        private const uint NonCorrectableReport = 1u << 24;

        private enum MemoryAccessSource : uint
        {
            TransmitMoveOut = 0,
            ReceiveMoveIn = 1,
            TransmitArbitration = 2,
            ReceiveMatching = 3,
            Host = 4,
        }
    }
}
