//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// See renode-flexcan.LICENSE for the full license text.
// Adapted from Renode Infrastructure revision f1ab9a041f7b421ebb33cb0df2668b05fa46f411.
// Combines NXP_FlexCAN.cs and NXP_FlexCAN_Structures.cs with the IPK register model fixes.
//
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Antmicro.Renode.Core;
using Antmicro.Renode.Core.CAN;
using Antmicro.Renode.Core.Extensions;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.Memory;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;
using Range = Antmicro.Renode.Core.Range;
using Antmicro.Renode.Utilities;
using Antmicro.Renode.Utilities.Packets;

namespace Antmicro.Renode.Peripherals.CAN
{
    public partial class IPKFlexCAN : BasicDoubleWordPeripheral, IBytePeripheral, ICAN, IKnownSize
    {
        public IPKFlexCAN(IMachine machine, uint numberOfMessageBuffers = 64, uint enhancedRxFifoSize = 0, uint baudRate = 1000000,
            bool supportsPretendedNetworking = false) : base(machine)
        {
            if(numberOfMessageBuffers != 32 && numberOfMessageBuffers != 64 && numberOfMessageBuffers != 96)
            {
                throw new ConstructionException($"{nameof(numberOfMessageBuffers)} parameter should be set to one of the supported values: {{32, 64, 96}}");
            }
            if(enhancedRxFifoSize != 0 && enhancedRxFifoSize != 20)
            {
                throw new ConstructionException($"{nameof(enhancedRxFifoSize)} parameter should be set to one of the supported values: {{0, 20}}");
            }
            if(baudRate <= 0)
            {
                throw new ConstructionException($"{nameof(baudRate)} parameter should not be zero");
            }
            this.numberOfMessageBuffers = numberOfMessageBuffers;
            this.enhancedRxFifoSize = enhancedRxFifoSize;
            enhancedMemory = new uint[enhancedRxFifoSize * EnhancedSlotWords];
            // Default to 1Mbps
            this.baudRate = baudRate;

            IRQ = new GPIO();

            // The ME0 variants with 32 and 64 mailboxes both expose RAM0–RAM255.
            var messageBufferRegions = numberOfMessageBuffers == 96 ? MessageBufferRegionsCount : 2;
            messageBufferRange = new Range((ulong)Registers.MessageBuffer, (ulong)(messageBufferRegions * MessageBufferRegionSize));
            messageBuffers = new ArrayMemory(messageBufferRange.Size);
            messageBufferInterruptEnable = new IFlagRegisterField[numberOfMessageBuffers];
            messageBufferInterrupt = new IFlagRegisterField[numberOfMessageBuffers];
            messageBufferSize = new IEnumRegisterField<MessageBufferSize>[MessageBufferRegionsCount];
            individualMaskBits = new uint[numberOfMessageBuffers];
            mailboxTimestamps = new uint[numberOfMessageBuffers];
            servicedReceiveMailboxes = new bool[numberOfMessageBuffers];

            legacyRxFifo = new Queue<LegacyRxFifoStructure>(LegacyRxFifoSize);
            transmitFrames = new List<ulong>();
            softResetTimer = new YuntuCycleTimer(machine.ClockSource, this, "FlexCAN software reset", 1, workMode: WorkMode.OneShot);
            softResetTimer.LimitReached += AdvanceSoftReset;
            faultConfinementTimer = new YuntuCycleTimer(machine.ClockSource, this, "FlexCAN fault confinement", 1, workMode: WorkMode.OneShot);
            faultConfinementTimer.LimitReached += () => faultConfinementBeforeUpdate = null;
            mailboxMoveInTimer = new YuntuCycleTimer(machine.ClockSource, this, "FlexCAN mailbox move-in", 1, workMode: WorkMode.OneShot);
            mailboxMoveInTimer.LimitReached += CompleteMailboxMoveIn;
            if(supportsPretendedNetworking)
            {
                networkingTimer = new YuntuCycleTimer(machine.ClockSource, this, "FlexCAN pretended networking", 1, workMode: WorkMode.OneShot);
                networkingTimer.LimitReached += OnNetworkingTimeout;
            }

            DefineRegisters();
            DefinePretendedNetworking();
            RegistersCollection.AddBeforeWriteHook((long)Registers.ModuleConfiguration, (offset, value) =>
            {
                if(LowPower)
                {
                    value &= ~SoftResetMask;
                }
                if(Freeze && (value & FlexibleDataRateEnableMask) != 0)
                {
                    value &= ~LegacyRxFifoEnableMask;
                }
                if(networkingTimer == null)
                {
                    value &= ~NetworkingEnable;
                }
                var mask = Freeze ? 0u : LastMessageBufferMask | LocalPriorityEnableMask | WakeSourceMask | SupervisorModeMask | NetworkingEnable;
                if(Doze || Stop)
                {
                    mask |= SelfWakeEnableMask;
                }
                return mask == 0 ? value : PreserveRegisterBits(offset, value, mask);
            });
            RegistersCollection.AddBeforeWriteHook((long)Registers.Control1, (offset, value) =>
            {
                if(fdOperationEnabled.Value)
                {
                    value &= ~TripleSamplingMask;
                }
                var mask = Freeze ? 0u : LowestBufferFirstMask | TripleSamplingMask;
                if(!Freeze || bitTimingExpansion.Value || extendedTimingEnabled.Value)
                {
                    mask |= ClassicTimingMask;
                }
                return mask == 0 ? value : PreserveRegisterBits(offset, value, mask);
            });
            RegistersCollection.AddBeforeWriteHook((long)Registers.Control2, (offset, value) =>
                Freeze ? value : PreserveRegisterBits(offset, value, EdgeFilterDisableMask | ProtocolExceptionEnableMask));
            RegistersCollection.AddBeforeWriteHook((long)Registers.ErrorAndStatus1, (_, value) =>
                warningEnable.Value ? value : value & ~WarningFlagBits);
            RegistersCollection.AddBeforeWriteHook((long)Registers.CanBitTiming, (offset, value) =>
                Freeze ? (bitTimingExpansion.Value ? PreserveRegisterBits(offset, value, ExtendedTimingMask) : value)
                    : RegistersCollection.Read(offset));
            RegistersCollection.AddBeforeWriteHook((long)Registers.CanFdBitTiming, (offset, value) =>
                Freeze && !bitTimingExpansion.Value ? value : RegistersCollection.Read(offset));
            RegistersCollection.AddBeforeWriteHook((long)Registers.CanFdControl, (offset, value) =>
            {
                if(bitTimingExpansion.Value)
                {
                    return PreserveRegisterBits(offset, value, LegacyDelayConfigurationMask) & ~LegacyDelayFailMask;
                }
                return Freeze ? value : PreserveRegisterBits(offset, value, LegacyDelayConfigurationMask);
            });
            RegistersCollection.AddBeforeWriteHook((long)Registers.EnhancedTransceiverDelayCompensation, (offset, value) =>
            {
                if(!bitTimingExpansion.Value)
                {
                    return RegistersCollection.Read(offset) & ~EnhancedDelayFailMask;
                }
                return Freeze ? value : PreserveRegisterBits(offset, value, EnhancedDelayConfigurationMask);
            });
        }

        public void OnFrameReceived(CANMessageFrame message) => ReceiveFrame(message, new FrameTimestamps(CaptureFrameTimestamp(), ReadHighResolutionTimer()));

        public void ExternalTimerTick()
        {
            machine.ClockSource.ExecuteInLock(() =>
            {
                if(Ready && BusClockEnabled && externalTimerSource.Value)
                {
                    timerCount = unchecked((ushort)(timerCount + 1));
                }
            });
        }

        protected void ReceiveFrame(CANMessageFrame message, FrameTimestamps timestamps)
        {
            if(CompleteReceiveProtocol(message))
            {
                HandleReceivedFrame(message, timestamps);
            }
        }

        protected bool CompleteReceiveProtocol(CANMessageFrame message)
        {
            this.Log(LogLevel.Noisy, "Received frame: {0}", message);
            if(LoopBack)
            {
                this.Log(LogLevel.Debug, "Ignoring frame, in loopback mode");
                return false;
            }

            if(ObserveWakeUpActivity() || !Ready || (message.FDFormat && !fdOperationEnabled.Value))
            {
                return false;
            }

            ReportSuccessfulReception(message);
            return true;
        }

        private void ReportSuccessfulReception(CANMessageFrame frame)
        {
            if(ListenOnly || TransmissionBusOff)
            {
                return;
            }
            var receiveErrors = receiveErrorCounter.Value;
            if(receiveErrors != 0)
            {
                // A successful reception may restore an error-passive receiver to any count from 119 to 127.
                receiveErrorCounter.Value = Math.Min(receiveErrors - 1, ErrorPassiveThreshold - 1);
            }
            if(frame.FDFormat && frame.BitRateSwitch && fastReceiveErrorCounter.Value > 0 && fastReceiveErrorCounter.Value < byte.MaxValue)
            {
                fastReceiveErrorCounter.Value--;
            }
        }

        protected bool ObserveWakeUpActivity(bool filtered = false)
        {
            if(!selfWakeUpEnable.Value || wakeUpFromFilteredInput.Value != filtered || !(Doze || Stop) || networkingActive)
            {
                return false;
            }

            selfWakeUpPending = true;
            if(!Stop && Doze)
            {
                SetState(State.Normal);
            }
            UpdateWakeUpIRQ();
            // The protocol engine synchronizes to idle after the triggering frame.
            return true;
        }

        public override void Reset() => ResetController(software: false);

        protected virtual void ResetController(bool software)
        {
            if(softResetPhase != SoftResetPhase.Idle)
            {
                softResetPhase = SoftResetPhase.Idle;
                softResetTimer.Reset();
            }
            faultConfinementBeforeUpdate = null;
            faultConfinementTimer.Reset();
            lockedReceiveMailbox = null;
            pendingReception = null;
            matchedWireMailbox = null;
            mailboxMoveIn = null;
            mailboxMoveInTimer.Reset();
            Array.Clear(servicedReceiveMailboxes, 0, servicedReceiveMailboxes.Length);
            ResetLegacyRxFifo();
            ResetEnhancedFifo();
            lastTransmitCRC = 0;
            transmitPriorityStatus = 0;
            frozenTransmitWarning = false;
            frozenReceiveWarning = false;
            selfWakeUpPending = false;
            ResetPretendedNetworking(software);
            var retainDelayMeasurementDisable = software && enhancedDelayMeasurementDisabled.Value;
            base.Reset();
            enhancedDelayMeasurementDisabled.Value = retainDelayMeasurementDisable;
            UpdateWakeUpIRQ();
            if(!software)
            {
                legacyDelayValue.Value = 0;
                Array.Clear(expandedTiming, 0, expandedTiming.Length);
                rxMessageBuffersGlobalMask.Value = 0;
                legacyRxFifoGlobalMask.Value = 0;
                rxMessageBuffer14Mask.Value = 0;
                rxMessageBuffer15Mask.Value = 0;
            }
            transmitGeneration++;
            // SOFTRST resets the transmit engine while retaining the mailbox RAM.
            if(!software)
            {
                if(activeTransmit.HasValue)
                {
                    CancelTransmission(activeTransmit.Value);
                }
                foreach(var offset in transmitFrames)
                {
                    CancelTransmission(offset);
                }
            }
            transmitFrames.Clear();
            activeTransmit = null;
            awaitingStateRequest = null;
            TransmissionBusOff = false;
            UpdateErrorInterrupts();
            timerCount = 0;
            lastTimerSyncAt = null;
            timerPhase = 0;
            timerFrequency = 0;
            timerClockDivider = 1;
            timerUpdatedAt = machine.ClockSource.CurrentValue.Ticks;
            timerRuns = null;

            // Reset state is "Freeze" which implies disabled timer
            moduleState = State.Freeze;
            if(!software)
            {
                peripheralClockSelect.Value = false;
                RegistersCollection.Write((long)Registers.Control2, Control2ResetValue);
                RegistersCollection.Write((long)Registers.CanBitTiming, 0);
                RegistersCollection.Write((long)Registers.Control1, 0);
                RegistersCollection.Write((long)Registers.CanFdBitTiming, 0);
                RegistersCollection.Write((long)Registers.CanFdControl, 0);
            }
            else if(listenOnlyEnabled.Value)
            {
                DelayFaultConfinement(previousPassive: false);
            }
            UpdateInterrupts();
        }

        public override uint ReadDoubleWord(long offset)
        {
            if(IsEnhancedFifoMemory(offset))
            {
                return ReadEnhancedFifo(offset, byteEnable: 0xf);
            }
            if(messageBufferRange.Contains(offset))
            {
                var messageBufferOffset = offset - (long)messageBufferRange.StartAddress;
                return ReadMessageBufferWord(messageBufferOffset, byteEnable: 0xf);
            }
            var value = RegistersCollection.Read(offset);
            if(HostErrorInjectionActive && RegisterRAMInjectionAddress(offset) is { } physical && HostErrorInjectionEnabled(physical))
            {
                return ApplyHostRegisterRAMECC(offset, physical, value, 0xf);
            }
            if(TransmissionBusOff && (Registers)offset == Registers.ErrorCounter)
            {
                return (value & ~0xffu) | VisibleTransmitErrorCount;
            }
            if(!warningEnable.Value)
            {
                value &= (Registers)offset switch
                {
                    Registers.Control1 => ~WarningMaskBits,
                    Registers.ErrorAndStatus1 => ~WarningFlagBits,
                    _ => uint.MaxValue,
                };
            }
            if(!bitTimingExpansion.Value)
            {
                return (Registers)offset == Registers.EnhancedTransceiverDelayCompensation ? 0 : value;
            }
            return (Registers)offset switch
            {
                Registers.Control1 => value & ~ClassicTimingMask,
                Registers.CanBitTiming => value & ~ExtendedTimingMask,
                Registers.CanFdBitTiming => 0,
                Registers.CanFdControl => value & 0xffff0000,
                _ => value,
            };
        }

        public override void WriteDoubleWord(long offset, uint value)
            => WriteDoubleWord(offset, value, SynchronizeTimedWrite(offset));

        protected void WriteDoubleWord(long offset, uint value, YuntuCortexM timedCpu)
        {
            if(IsEnhancedFifoMemory(offset))
            {
                if(MemoryInitializationAllowed)
                {
                    enhancedMemory[EnhancedMemoryWord(offset)] = value;
                }
                return;
            }
            if(messageBufferRange.Contains(offset))
            {
                var mbOffset = (ulong)offset - messageBufferRange.StartAddress;
                if(TryGetMailboxControlStatusIndex(mbOffset, out var index))
                {
                    WriteMailboxControl(mbOffset, index, value, timedCpu);
                }
                else
                {
                    messageBuffers.WriteDoubleWord((long)mbOffset, value);
                }
                return;
            }
            if((Registers)offset is Registers.Control1 or Registers.ErrorCounter)
            {
                var cpu = timedCpu ?? SynchronizeBusTime();
                var previousPassive = ConfiguredErrorPassive;
                RegistersCollection.Write(offset, value);
                if(previousPassive != ConfiguredErrorPassive)
                {
                    DelayFaultConfinement(faultConfinementBeforeUpdate ?? previousPassive);
                    cpu?.RequestTranslationBlockRestart(quiet: true);
                }
                return;
            }
            var previousState = moduleState;
            var previousResetPhase = softResetPhase;
            RegistersCollection.Write(offset, value);
            if(timedCpu != null && (previousState != moduleState || previousResetPhase != softResetPhase))
            {
                // Refresh deadlines after the instruction retires, including all of its STM beats.
                timedCpu.RequestTranslationBlockRestart(quiet: true);
            }
        }

        public byte ReadByte(long offset)
        {
            if(IsEnhancedFifoMemory(offset))
            {
                var index = (int)(offset & 3);
                return (byte)(ReadEnhancedFifo(offset, byteEnable: 1u << index) >> (8 * index));
            }
            var filterOffset = offset - (long)Registers.EnhancedRxFifoFilterElement;
            if(enhancedRxFifoSize != 0 && (ulong)filterOffset < EnhancedFilterWords * sizeof(uint))
            {
                var index = (int)(filterOffset & 3);
                return (byte)(ReadEnhancedFilter((int)(filterOffset / sizeof(uint)), 1u << index) >> (8 * index));
            }
            if(messageBufferRange.Contains(offset))
            {
                var messageBufferOffset = offset - (long)messageBufferRange.StartAddress;
                var wordOffset = messageBufferOffset & ~3L;
                var lane = (int)(messageBufferOffset & 3);
                return (byte)(ReadMessageBufferWord(wordOffset, 1u << lane) >> (8 * lane));
            }
            var aligned = offset & ~3L;
            if(TryReadSerialBufferRAMByte(offset, out var serialValue))
            {
                return serialValue;
            }
            if(RegisterRAMInjectionAddress(aligned) is { } physical)
            {
                var lane = (int)(offset & 3);
                var raw = RegistersCollection.Read(aligned);
                var value = HostErrorInjectionEnabled(physical) ? ApplyHostRegisterRAMECC(aligned, physical, raw, 1u << lane) : raw;
                return (byte)(value >> (8 * lane));
            }
            return this.ReadByteNotTranslated(offset);
        }

        public void WriteByte(long offset, byte value)
            => WriteByte(offset, value, SynchronizeMailboxByteWrite(offset));

        protected void WriteByte(long offset, byte value, YuntuCortexM timedCpu)
        {
            if(IsEnhancedFifoMemory(offset))
            {
                if(MemoryInitializationAllowed)
                {
                    var word = EnhancedMemoryWord(offset);
                    var shift = (int)(offset & 3) * 8;
                    enhancedMemory[word] = (enhancedMemory[word] & ~(0xffu << shift)) | ((uint)value << shift);
                }
                return;
            }
            if(messageBufferRange.Contains(offset))
            {
                var mbOffset = (ulong)offset - messageBufferRange.StartAddress;
                var controlOffset = mbOffset & ~3UL;
                if(TryGetMailboxControlStatusIndex(controlOffset, out var index))
                {
                    var shift = (int)(mbOffset & 3) * 8;
                    var control = messageBuffers.ReadDoubleWord((long)controlOffset);
                    WriteMailboxControl(controlOffset, index, (control & ~(0xffu << shift)) | ((uint)value << shift), timedCpu);
                }
                else
                {
                    messageBuffers.WriteByte((long)mbOffset, value);
                }
                return;
            }
            this.WriteByteNotTranslated(offset, value);
        }

        public GPIO IRQ { get; }

        public long Size => enhancedRxFifoSize == 0 ? 0x1000 : 0x3200;

        public event Action<CANMessageFrame> FrameSent;

        public void SynchronizeTimedAccesses() => YuntuCortexM.InstallTimedAccessHooks(machine, this, GetTimedRegisterAccess);

        protected void InstallMailboxHooks()
        {
            // FDCTRL can change the payload size after the portable backend has installed its watchpoints.
            var sizes = Enum.GetValues<MessageBufferSize>().Select(GetMessageBufferSize).ToArray();
            bool CanBeControl(long offset)
            {
                var withinRegion = ((ulong)offset - messageBufferRange.StartAddress) % MessageBufferRegionSize;
                return sizes.Any(size => IsControlWord(withinRegion, size));
            }
            Access MailboxAccess(long offset)
            {
                if(IsEnhancedFifoOutput(offset)) return Access.Read;
                if(!messageBufferRange.Contains(offset)) return 0;
                return CanBeControl(offset) ? Access.ReadAndWrite : Access.Read;
            }
            // The CPU can read every payload byte, including the upper lanes of the FIFO output.
            YuntuCortexM.InstallTimedAccessHooks(machine, this, MailboxAccess, _ => SysbusAccessWidth.Byte);
        }

        private bool IsEnhancedFifoOutput(long offset)
            => IsEnhancedFifoMemory(offset) && EnhancedMemoryWord(offset) < EnhancedOutputWords;

        protected bool IsTimedRead(long offset)
            => messageBufferRange.Contains(offset) || IsEnhancedFifoOutput(offset) || (GetTimedRegisterAccess(offset) & Access.Read) != 0;

        private Access GetTimedRegisterAccess(long offset) => (Registers)offset switch
        {
            Registers.ModuleConfiguration or Registers.FreeRunningTimer or Registers.ErrorCounter
                or Registers.ErrorAndStatus1 or Registers.InterruptMasks1 or Registers.InterruptFlags1 => Access.ReadAndWrite,
            Registers.InterruptMasks2 or Registers.InterruptFlags2 when numberOfMessageBuffers > 32 => Access.ReadAndWrite,
            Registers.InterruptMasks3 or Registers.InterruptFlags3 when numberOfMessageBuffers > 64 => Access.ReadAndWrite,
            Registers.EnhancedRxFifoControl or Registers.EnhancedRxFifoInterruptEnable
                or Registers.EnhancedRxFifoStatus when enhancedRxFifoSize != 0 => Access.ReadAndWrite,
            Registers.Control1 => Access.Write,
            Registers.ErrorAndStatus2 or Registers.LegacyRxFifoInformation => Access.Read,
            _ => 0,
        };

        public GPIO BusError { get; } = new GPIO();
        public GPIO ErrorWarning { get; } = new GPIO();
        public GPIO WakeUp { get; } = new GPIO();

        protected bool TransmissionBusOff { get; private set; }
        protected bool TransmissionErrorPassive => !TransmissionBusOff
            && (transmitErrorCounter.Value >= ErrorPassiveThreshold || receiveErrorCounter.Value >= ErrorPassiveThreshold);
        protected bool ManualBusRecovery => busOffRecoveryDisabled.Value;
        protected bool IntegrationEdgeFilterEnabled => !integrationEdgeFilterDisabled.Value;
        protected bool NeedsBusIntegration => !Disable && !loopbackEnabled.Value && !TransmissionBusOff;
        protected bool ProtocolExceptionEnabled => protocolExceptionEnabled.Value;
        protected virtual uint BusRecoveryProgress => 0;
        protected bool UsesPeripheralClock => peripheralClockSelect.Value;
        protected bool UseISOCanFD => isoCanFDEnabled.Value;
        protected bool FlexibleDataRateEnabled => fdOperationEnabled.Value;
        protected bool ProtocolPrescalerRunning => Ready && ProtocolClockFrequency != 0;
        protected bool CanReceiveOnWire => Ready && !loopbackEnabled.Value && !TransmissionBusOff && !BusIntegrationPending;
        protected bool CanTransmitOnWire => CanReceiveOnWire && !ListenOnly;
        protected virtual bool IsTransmitting => activeTransmit.HasValue;
        protected virtual bool IsReceiving => false;
        protected virtual bool IsBusIdle => !IsTransmitting;
        protected virtual bool ModeTransitionBusy => activeTransmit.HasValue;
        protected virtual bool BusIntegrationPending => false;

        protected virtual void OnFreezeExited() { }
        protected virtual void OnProtocolTimingChanged() { }
        protected virtual void OnProtocolSuspended() { }
        protected virtual void OnProtocolResumed() { }

        protected void FinishPendingModeChange()
        {
            if(awaitingStateRequest is { } requestedState)
            {
                SetState(requestedState);
            }
        }
        protected bool AllowBitRateSwitch => fdBitRateSwitchEnabled.Value;
        protected int TransmitArbitrationDelay => (int)transmissionArbitrationStartDelay.Value;
        protected bool LoopBack => Ready && loopbackEnabled.Value;
        protected virtual bool GlobalStopAcknowledged => false;
        protected virtual bool BusClockEnabled => true;
        protected virtual bool IsResetHeld => false;
        protected virtual ulong ProtocolClockFrequency => baudRate * NominalBitCycles;
        protected virtual (ulong Frequency, ulong Divider) HostClock => ProtocolEngineClock;
        protected virtual (ulong Frequency, ulong Divider) ProtocolEngineClock => (ProtocolClockFrequency, 1);
        protected bool LegacyFifoUsesDMA => legacyFifoEnable.Value && receiveDMAEnable.Value;
        // With RFEN set, BUF0I is the FIFO clear command and no longer drives an interrupt.
        protected uint LegacyFifoInterruptMask => legacyFifoEnable.Value
            ? ~(1u | (receiveDMAEnable.Value ? LegacyFifoInterrupts : 0u)) : uint.MaxValue;

        protected virtual void SetReceiveFifoDMARequest(bool level) { }

        protected void RefreshClock()
        {
            UpdateSoftResetClock();
            UpdateFaultConfinementClock();
            UpdatePretendedNetworking();
            UpdateCounterClock();
            UpdateMailboxMoveInClock();
            PublishPendingReception();
            UpdateInterrupts();
            UpdateErrorInterrupts();
        }

        private void UpdateCounterClock()
        {
            AdvanceFrameCounter();
            var period = NominalBitCycles * TimeInterval.TicksPerSecond;
            if(timerPeriod != period)
            {
                timerPhase = 0;
                timerPeriod = period;
            }
            var clock = Ready && !externalTimerSource.Value ? ProtocolEngineClock : default;
            timerFrequency = clock.Frequency;
            if(timerFrequency != 0 && timerClockDivider != clock.Divider)
            {
                // Preserve the phase in protocol-engine cycles across clock ratio changes.
                timerPhase = (ulong)((UInt128)timerPhase * clock.Divider / timerClockDivider);
                timerClockDivider = clock.Divider;
            }
            OnProtocolTimingChanged();
        }

        protected void StartFrameCounter((int Bits, ulong BitDuration)[] runs = null, ulong unitsPerCycle = 1, bool synchronize = true)
        {
            AdvanceFrameCounter();
            // A rate change decoded at the sample point retains elapsed cycles of the mixed bit.
            if(synchronize) timerPhase = 0;
            timerRuns = runs;
            if(runs == null) return; // Use the nominal bit period after hard synchronization at SOF.
            timerRunScale = TimeInterval.TicksPerSecond / unitsPerCycle;
            timerRun = 0;
            timerBitsRemaining = runs[0].Bits;
        }

        protected void EndFrameCounter()
        {
            if(timerRuns == null)
            {
                return;
            }
            AdvanceFrameCounter();
            if(timerRuns != null)
            {
                timerRuns = null;
                timerPhase = 0;
            }
        }

        protected void ResynchronizeFrameCounter(TimeInterval correction, bool earlier)
        {
            // A shortened bit can finish at this edge, even after a TIMER read in the same tick.
            AdvanceFrameCounter(earlier ? correction.Ticks : 0);
            if(!earlier)
            {
                timerPhase -= Math.Min(timerPhase, correction.Ticks * timerFrequency);
            }
        }

        private void AdvanceFrameCounter(ulong advanceTicks = 0)
        {
            var now = machine.ClockSource.CurrentValue.Ticks;
            var elapsed = now - timerUpdatedAt + advanceTicks;
            timerUpdatedAt = now;
            if(timerFrequency == 0 || elapsed == 0)
            {
                return;
            }

            // Use the clock numerator so a divided source can reach an exact bit boundary.
            var progress = (UInt128)elapsed * timerFrequency + timerPhase;
            while(timerRuns != null)
            {
                var period = timerRuns[timerRun].BitDuration * timerRunScale * timerClockDivider;
                var ticks = (UInt128)(uint)timerBitsRemaining * period;
                if(progress < ticks)
                {
                    var bits = (int)(progress / period);
                    timerBitsRemaining -= bits;
                    timerCount = unchecked((ushort)(timerCount + bits));
                    timerPhase = (ulong)(progress % period);
                    return;
                }
                timerCount = unchecked((ushort)(timerCount + timerBitsRemaining));
                progress -= ticks;
                if(++timerRun == timerRuns.Length)
                {
                    timerRuns = null;
                    break;
                }
                timerBitsRemaining = timerRuns[timerRun].Bits;
            }
            var nominalPeriod = timerPeriod * timerClockDivider;
            timerCount = unchecked((ushort)(timerCount + (ushort)(progress / nominalPeriod & 0xffff)));
            timerPhase = (ulong)(progress % nominalPeriod);
        }

        protected ulong NominalBitCycles => NominalBitTiming.Bit;

        protected bool TripleSamplingEnabled => (RegistersCollection.Read((long)Registers.Control1) & TripleSamplingMask) != 0;

        protected (ulong Bit, ulong Tail, ulong Quantum) NominalBitTiming
        {
            get
            {
                if(bitTimingExpansion.Value)
                {
                    var nominal = expandedTiming[1];
                    var prescaler = (expandedTiming[0] & 1023) + 1;
                    var segment2 = (nominal >> 12) & 127;
                    return (prescaler * (3 + (nominal & 255) + segment2), prescaler * (segment2 + 1), prescaler);
                }
                if(extendedTimingEnabled.Value)
                {
                    var extended = RegistersCollection.Read((long)Registers.CanBitTiming);
                    var segment2 = extended & 31;
                    var prescaler = 1 + ((extended >> 21) & 1023);
                    var segments = 4 + segment2 + ((extended >> 5) & 31) + ((extended >> 10) & 63);
                    return (prescaler * segments, prescaler * (segment2 + 1), prescaler);
                }
                var classic = RegistersCollection.Read((long)Registers.Control1);
                var classicSegment2 = (classic >> 16) & 7;
                var classicPrescaler = 1 + (classic >> 24);
                var quanta = 4 + (classic & 7) + classicSegment2 + ((classic >> 19) & 7);
                return (classicPrescaler * quanta, classicPrescaler * (classicSegment2 + 1), classicPrescaler);
            }
        }

        protected (ulong Bit, ulong Tail) DataBitTiming
        {
            get
            {
                if(bitTimingExpansion.Value)
                {
                    var data = expandedTiming[2];
                    var segment2 = (data >> 12) & 15;
                    var prescaler = 1 + (expandedTiming[0] >> 16);
                    return (prescaler * (3 + (data & 31) + segment2), prescaler * (segment2 + 1));
                }
                var timing = RegistersCollection.Read((long)Registers.CanFdBitTiming);
                var legacySegment2 = timing & 7;
                var legacyPrescaler = 1 + ((timing >> 20) & 1023);
                var segments = 3 + legacySegment2 + ((timing >> 5) & 7) + ((timing >> 10) & 31);
                return (legacyPrescaler * segments, legacyPrescaler * (legacySegment2 + 1));
            }
        }

        private uint PreserveRegisterBits(long offset, uint value, uint mask)
            => (value & ~mask) | (RegistersCollection.Read(offset) & mask);

        protected ushort CaptureFrameTimestamp()
        {
            AdvanceFrameCounter();
            return timerCount;
        }

        protected static (int Bits, uint CRC, int CRCStart) EncodeClassicFrame(CANMessageFrame frame, byte[] wireBits = null)
        {
            const int crcBits = 15;
            const int trailerBits = 10; // CRC delimiter, ACK field and EOF.
            const uint crcPolynomial = 0x4599;
            uint crc = 0;
            uint previousBit = 0;
            var run = 0;
            var bitCount = 0;

            void AppendBits(uint field, int width, bool updateCRC)
            {
                for(var shift = width - 1; shift >= 0; shift--)
                {
                    var bit = (field >> shift) & 1;
                    if(updateCRC)
                    {
                        var feedback = bit ^ (crc >> (crcBits - 1));
                        crc = (crc << 1) & 0x7FFF;
                        if(feedback != 0)
                        {
                            crc ^= crcPolynomial;
                        }
                    }
                    run = bit == previousBit ? run + 1 : 1;
                    previousBit = bit;
                    if(wireBits != null)
                    {
                        wireBits[bitCount] = (byte)bit;
                    }
                    bitCount++;
                    if(run == 5)
                    {
                        previousBit ^= 1;
                        run = 1;
                        if(wireBits != null)
                        {
                            wireBits[bitCount] = (byte)previousBit;
                        }
                        bitCount++;
                    }
                }
            }

            AppendBits(frame.StandardIdPart, 12, true); // SOF and base identifier.
            if(frame.ExtendedFormat)
            {
                AppendBits(3, 2, true); // SRR and IDE are recessive.
                AppendBits(frame.Id, 18, true);
            }
            AppendBits(frame.RemoteFrame ? 4u : 0u, 3, true); // RTR and two control bits.
            AppendBits(GetFrameDLC(frame), 4, true);
            if(!frame.RemoteFrame)
            {
                foreach(var octet in frame.Data)
                {
                    AppendBits(octet, 8, true);
                }
            }
            var crcStart = bitCount;
            AppendBits(crc, crcBits, false);
            if(wireBits != null)
            {
                // Both transmitters drive recessive in the ACK slot.
                Array.Fill(wireBits, (byte)1, bitCount, trailerBits);
            }
            return (bitCount + trailerBits, crc, crcStart);
        }

        protected static (int Nominal, int Data, int FormatBit, uint CRC, int CRCStart, int ReservedBit) EncodeFDFrame(
            CANMessageFrame frame, bool iso, byte[] wireBits = null)
        {
            var crcWidth = frame.Data.Length <= 16 ? 17 : 21;
            var polynomial = crcWidth == 17 ? 0x1685Bu : 0x102899u;
            var topBit = 1u << (crcWidth - 1);
            var mask = (topBit << 1) - 1;
            var crc = iso ? topBit : 0;
            var bitCount = 0;
            var run = 0;
            uint previous = 0;
            uint dynamicStuffCount = 0;

            void AppendCRCBit(uint bit)
            {
                var feedback = bit ^ (crc >> (crcWidth - 1));
                crc = (crc << 1) & mask;
                if(feedback != 0)
                {
                    crc ^= polynomial;
                }
            }

            void AppendBits(uint field, int width)
            {
                for(var shift = width - 1; shift >= 0; shift--)
                {
                    if(run == 5)
                    {
                        previous ^= 1;
                        run = 1;
                        if(wireBits != null)
                        {
                            wireBits[bitCount] = (byte)previous;
                        }
                        bitCount++;
                        dynamicStuffCount++;
                        AppendCRCBit(previous);
                    }
                    var bit = (field >> shift) & 1;
                    AppendCRCBit(bit);
                    run = previous == bit ? run + 1 : 1;
                    previous = bit;
                    if(wireBits != null)
                    {
                        wireBits[bitCount] = (byte)bit;
                    }
                    bitCount++;
                }
            }

            AppendBits(frame.StandardIdPart, 12); // SOF and base ID.
            if(frame.ExtendedFormat)
            {
                AppendBits(3, 2); // SRR and IDE.
                AppendBits(frame.Id, 18);
                AppendBits(0, 1); // RRS.
            }
            else
            {
                AppendBits(0, 2); // RRS and IDE.
            }
            AppendBits(1, 1); // FDF.
            var formatBit = bitCount - 1;
            AppendBits(0, 1); // Reserved.
            var reservedBit = bitCount - 1;
            AppendBits(frame.BitRateSwitch ? 1u : 0u, 1);
            var throughBRS = bitCount;
            AppendBits(frame is ErrorPassiveFDFrame ? 1u : 0u, 1);
            AppendBits(PacketLengthToDataLengthCode((uint)frame.Data.Length), 4);
            foreach(var octet in frame.Data)
            {
                AppendBits(octet, 8);
            }

            uint stuffCount = 0;
            if(iso)
            {
                // CRC covers dynamic stuffing and the coded count, without fixed stuff bits.
                var count = dynamicStuffCount & 7;
                var gray = count ^ (count >> 1);
                var parity = (gray ^ (gray >> 1) ^ (gray >> 2)) & 1;
                stuffCount = (gray << 1) | parity;
                AppendCRCBit(gray >> 2);
                AppendCRCBit((gray >> 1) & 1);
                AppendCRCBit(gray & 1);
                AppendCRCBit(parity);
            }

            var crcField = crcWidth + (iso ? 4 : 0);
            // The CRC field starts with a fixed stuff bit, then inserts one after each group of four.
            var throughDelimiter = bitCount + crcField + 1 + crcField / 4 + 1;
            if(wireBits != null)
            {
                var field = (stuffCount << crcWidth) | crc;
                var wireIndex = bitCount;
                for(var index = 0; index < crcField; index++)
                {
                    if((index & 3) == 0)
                    {
                        wireBits[wireIndex++] = (byte)(previous ^ 1);
                    }
                    previous = (field >> (crcField - index - 1)) & 1;
                    wireBits[wireIndex++] = (byte)previous;
                }
                // Both transmitters send recessive bits from the CRC delimiter through EOF.
                const int trailerBits = 10;
                Array.Fill(wireBits, (byte)1, wireIndex, trailerBits);
            }
            // BRS and the CRC delimiter switch at opposite sample points and together cost one bit at each rate.
            return frame.BitRateSwitch ? (throughBRS, throughDelimiter - throughBRS, formatBit, crc, bitCount, reservedBit)
                : (throughDelimiter, 0, formatBit, crc, bitCount, reservedBit);
        }

        protected static uint CalculateTransmitCRC(CANMessageFrame frame, bool iso)
            => frame.FDFormat ? EncodeFDFrame(frame, iso).CRC : EncodeClassicFrame(frame).CRC;

        protected bool TransceiverDelayCompensationEnabled => bitTimingExpansion.Value ? enhancedDelayEnabled.Value : legacyDelayEnabled.Value;

        protected ulong TransceiverDelayCompensationOffset => bitTimingExpansion.Value ? enhancedDelayOffset.Value : legacyDelayOffset.Value;

        protected void CaptureTransceiverDelay()
        {
            // The virtual transceiver has zero propagation delay.
            if(bitTimingExpansion.Value)
            {
                enhancedDelayValue.Value = enhancedDelayOffset.Value;
            }
            else
            {
                legacyDelayValue.Value = legacyDelayOffset.Value;
            }
        }

        protected static CANMessageFrame PrepareTransmittedFrame(CANMessageFrame frame, bool allowBitRateSwitch, bool errorPassive)
        {
            if(!frame.FDFormat)
            {
                return frame;
            }
            var brs = frame.BitRateSwitch && allowBitRateSwitch;
            if(errorPassive || frame is ErrorPassiveFDFrame)
            {
                return new ErrorPassiveFDFrame(frame, brs);
            }
            return brs == frame.BitRateSwitch ? frame : new CANMessageFrame(
                frame.Id, frame.Data, extendedFormat: frame.ExtendedFormat, fdFormat: true, bitRateSwitch: brs);
        }

        protected virtual bool UsesTransmitWireScheduler => false;

        protected virtual bool TryScheduleTransmission(ulong offset, Func<CANMessageFrame> moveOut,
            Action<CANMessageFrame, FrameTimestamps, uint> complete, bool refreshing)
        {
            return false;
        }

        protected sealed class ErrorPassiveFDFrame : CANMessageFrame
        {
            public ErrorPassiveFDFrame(CANMessageFrame frame, bool bitRateSwitch)
                : base(frame.Id, frame.Data, extendedFormat: frame.ExtendedFormat, fdFormat: true, bitRateSwitch: bitRateSwitch)
            {
            }
        }

        protected void ReportMissingAcknowledgement()
        {
            // An isolated error-passive transmitter does not increment TEC on missing ACK.
            ReportProtocolError(acknowledgementError, !TransmissionErrorPassive);
        }

        protected void ReportRecessiveBitError(bool fastPhase = false)
        {
            ReportProtocolError(fastPhase ? fastRecessiveBitError : recessiveBitError,
                increaseTransmitErrorCounter: true, fastPhase: fastPhase);
        }

        protected void ReportFastDominantBitError()
        {
            ReportProtocolError(fastDominantBitError, increaseTransmitErrorCounter: true, fastPhase: true);
        }

        protected void ReportArbitrationStuffError()
        {
            // CAN 2.0 B, fault confinement rule 3, exception 2.
            ReportProtocolError(stuffingError, increaseTransmitErrorCounter: false);
        }

        protected void ReportTransmitFormError()
        {
            ReportProtocolError(formError, increaseTransmitErrorCounter: true);
        }

        protected void ReportMissingPeerAcknowledgement()
        {
            ReportProtocolError(dominantBitError, increaseTransmitErrorCounter: false);
        }

        protected void ReportReceiveError(ReceiveError error, bool fastPhase = false)
        {
            var detail = error switch
            {
                ReceiveError.CRC => fastPhase ? fastCRCError : crcError,
                ReceiveError.Form => fastPhase ? fastFormError : formError,
                ReceiveError.Stuff => fastPhase ? fastStuffingError : stuffingError,
                _ => throw new ArgumentOutOfRangeException(nameof(error)),
            };
            if(!ListenOnly && !TransmissionBusOff)
            {
                IncreaseReceiveErrorCounter(1);
                if(fastPhase)
                {
                    fastReceiveErrorCounter.Value = Math.Min(fastReceiveErrorCounter.Value + 1, byte.MaxValue);
                }
            }
            ReportProtocolError(detail, increaseTransmitErrorCounter: false, fastPhase: fastPhase);
        }

        private void ReportProtocolError(IFlagRegisterField detail, bool increaseTransmitErrorCounter, bool fastPhase = false)
        {
            if(acknowledgementError.Value || recessiveBitError.Value || dominantBitError.Value
                || fastRecessiveBitError.Value || fastDominantBitError.Value
                || crcError.Value || formError.Value || stuffingError.Value
                || fastCRCError.Value || fastFormError.Value || fastStuffingError.Value)
            {
                errorOverrun.Value = true;
            }
            detail.Value = true;
            if(increaseTransmitErrorCounter)
            {
                if(fastPhase)
                {
                    fastTransmitErrorCounter.Value = Math.Min(fastTransmitErrorCounter.Value + 8, byte.MaxValue);
                }
                IncreaseTransmitErrorCounter();
            }
            (fastPhase ? fastErrorInterrupt : errorInterrupt).Value = true;
            UpdateErrorInterrupts();
        }

        protected void ReportDominantErrorExtension(bool receiver = false)
        {
            if(receiver)
            {
                if(ListenOnly) return;
                IncreaseReceiveErrorCounter(8);
            }
            else
            {
                IncreaseTransmitErrorCounter();
            }
            UpdateErrorInterrupts();
        }

        private void IncreaseReceiveErrorCounter(uint increment)
        {
            var previous = receiveErrorCounter.Value;
            receiveErrorCounter.Value = Math.Min(previous + increment, byte.MaxValue);
            LatchReceiveWarning(previous >= ErrorWarningThreshold);
        }

        private void IncreaseTransmitErrorCounter()
        {
            var previous = transmitErrorCounter.Value;
            var next = previous + 8;
            if(next >= BusOffThreshold)
            {
                TransmissionBusOff = true;
                busOffInterrupt.Value = true;
                transmitErrorCounter.Value = 0;
                OnBusOffEntered();
            }
            else
            {
                transmitErrorCounter.Value = next;
                LatchTransmitWarning(previous >= ErrorWarningThreshold);
            }
        }

        private void LatchTransmitWarning(bool previousWarning)
        {
            if(warningEnable.Value && !previousWarning && transmitErrorCounter.Value >= ErrorWarningThreshold)
            {
                transmitWarningInterrupt.Value = true;
            }
        }

        private void LatchReceiveWarning(bool previousWarning)
        {
            if(warningEnable.Value && !previousWarning && receiveErrorCounter.Value >= ErrorWarningThreshold)
            {
                receiveWarningInterrupt.Value = true;
            }
        }

        protected virtual void OnBusOffEntered() { }
        protected virtual void OnRecoveryPolicyChanged() { }

        protected void ReportBusRecoveryWindowComplete()
        {
            busOffDoneInterrupt.Value = true;
            UpdateErrorInterrupts();
        }

        protected void FinishBusRecovery()
        {
            TransmissionBusOff = false;
            transmitErrorCounter.Value = 0;
            receiveErrorCounter.Value = 0;
            fastTransmitErrorCounter.Value = 0;
            fastReceiveErrorCounter.Value = 0;
            TriggerTransmit();
        }

        protected void ReportAcknowledgedTransmission(bool fastPhase)
        {
            if(transmitErrorCounter.Value > 0)
            {
                transmitErrorCounter.Value--;
            }
            if(fastPhase && fastTransmitErrorCounter.Value > 0 && fastTransmitErrorCounter.Value < byte.MaxValue)
            {
                fastTransmitErrorCounter.Value--;
            }
        }

        private void UpdateErrorInterrupts()
        {
            var enabled = BusClockEnabled;
            BusError.Set(enabled && ((errorInterrupt.Value && errorInterruptMask.Value)
                || (fastErrorInterrupt.Value && fastErrorInterruptMask.Value)));
            var warning = warningEnable.Value && ((transmitWarningInterrupt.Value && (warningMasks.Value & TransmitWarningMask) != 0)
                || (receiveWarningInterrupt.Value && (warningMasks.Value & ReceiveWarningMask) != 0));
            ErrorWarning.Set(enabled && (warning
                || (busOffInterrupt.Value && busOffMask.Value) || (busOffDoneInterrupt.Value && busOffDoneMask.Value)));
            UpdateMemoryErrorInterrupts();
        }

        protected virtual void CompleteMailboxAbort(ulong offset)
        {
            var control = messageBuffers.ReadDoubleWord((long)offset);
            messageBuffers.WriteDoubleWord((long)offset,
                (control & ~MessageBufferCodeMask) | ((uint)TxMessageBufferCode.Abort << 24));
            transmitFrames.Remove(offset);
            messageBufferInterrupt[GetMessageBufferIndexByOffset(offset)].Value = true;
            if(activeTransmit == offset)
            {
                transmitGeneration++;
                AdvanceTransmitQueue();
            }
            UpdateInterrupts();
        }

        private void CancelTransmission(ulong offset)
        {
            var control = messageBuffers.ReadDoubleWord((long)offset);
            if(MessageBufferStructure.IsTransmitCode(control))
            {
                messageBuffers.WriteDoubleWord((long)offset,
                    (control & ~MessageBufferCodeMask) | ((uint)TxMessageBufferCode.Inactive << 24));
            }
        }

        private void TryTransmitFromMessageBuffer(ulong offset)
        {
            if(Ready && !ListenOnly && QueueTransmission(offset))
            {
                TriggerTransmit();
            }
        }

        private bool QueueTransmission(ulong offset)
        {
            var control = messageBuffers.ReadDoubleWord((long)offset);
            if(!MessageBufferStructure.IsTransmitCode(control) || activeTransmit == offset || transmitFrames.Contains(offset))
            {
                return false;
            }

            transmitFrames.Add(offset);
            return true;
        }

        private void TriggerTransmit()
        {
            if(activeTransmit.HasValue)
            {
                return;
            }

            ProcessQueue();
        }

        private void ProcessQueue()
        {
            if(TransmissionBusOff)
            {
                activeTransmit = null;
                return;
            }

            ulong? injectionBurst = null;
            ulong dataXor = 0;
            if(!UsesTransmitWireScheduler && !TryGetTransmitArbitrationXor(null, out injectionBurst, out dataXor))
            {
                FreezeBeforeTransmit(null);
                return;
            }
            if(!FindTransmitCandidate(injectionBurst, dataXor, out var offset, out var messageBuffer))
            {
                activeTransmit = null;
                return;
            }
            transmitFrames.Remove(offset);
            StartTransmission(offset, messageBuffer, arbitrationMetadataChanged: offset == injectionBurst && dataXor != 0);
        }

        protected bool RefreshPendingTransmitSelection()
        {
            if(!activeTransmit.HasValue)
            {
                return false;
            }
            var selectedOffset = activeTransmit.Value;
            if(!TryGetTransmitArbitrationXor(selectedOffset, out var injectionBurst, out var dataXor))
            {
                FreezeBeforeTransmit(selectedOffset);
                return false;
            }
            var selectedXor = selectedOffset == injectionBurst ? dataXor : 0;
            var selectedActive = TryGetMailboxControlStatusIndex(selectedOffset, out _)
                && MessageBufferStructure.IsTransmitCode(messageBuffers.ReadDoubleWord((long)selectedOffset) ^ (uint)selectedXor);
            var found = FindTransmitCandidate(injectionBurst, dataXor, out var offset, out var candidate);
            if(selectedActive)
            {
                if(!found && selectedXor == 0)
                {
                    return true;
                }
                var selected = MessageBufferStructure.FetchMetadata(messageBuffers, selectedOffset, selectedXor);
                if(!found || !HasHigherPriority(offset, candidate, selectedOffset, selected))
                {
                    if(selectedXor != 0)
                    {
                        transmitGeneration++;
                        StartTransmission(selectedOffset, selected, arbitrationMetadataChanged: true, refreshing: true);
                    }
                    return true;
                }
            }

            activeTransmit = null;
            RequeueTransmitMailbox(selectedOffset);
            transmitGeneration++;
            if(!found)
            {
                FinishPendingModeChange();
                return false;
            }
            transmitFrames.Remove(offset);
            StartTransmission(offset, candidate, arbitrationMetadataChanged: offset == injectionBurst && dataXor != 0, refreshing: true);
            return true;
        }

        private void FreezeBeforeTransmit(ulong? selected)
        {
            activeTransmit = null;
            transmitGeneration++;
            if(selected.HasValue)
            {
                RequeueTransmitMailbox(selected.Value);
            }
            SetState(State.Freeze);
        }

        private void RequeueTransmitMailbox(ulong offset)
        {
            if(TryGetMailboxControlStatusIndex(offset, out _))
            {
                QueueTransmission(offset);
            }
        }

        private bool FindTransmitCandidate(ulong? injectionBurst, ulong dataXor, out ulong offset, out MessageBufferStructure messageBuffer)
        {
            offset = 0;
            messageBuffer = default;
            var found = false;
            for(var i = transmitFrames.Count - 1; i >= 0; i--)
            {
                var contenderOffset = transmitFrames[i];
                var contender = MessageBufferStructure.FetchMetadata(messageBuffers, contenderOffset);
                if(!contender.ReadyForTransmission || !TryGetMailboxControlStatusIndex(contenderOffset, out _))
                {
                    transmitFrames.RemoveAt(i);
                    continue;
                }
                if(contenderOffset == injectionBurst && dataXor != 0)
                {
                    contender = MessageBufferStructure.FetchMetadata(messageBuffers, contenderOffset, dataXor);
                    if(!contender.ReadyForTransmission)
                    {
                        continue;
                    }
                }
                if(!found || HasHigherPriority(contenderOffset, contender, offset, messageBuffer))
                {
                    offset = contenderOffset;
                    messageBuffer = contender;
                    found = true;
                }
            }
            return found;
        }

        private bool HasHigherPriority(ulong contenderOffset, MessageBufferStructure contender, ulong selectedOffset, MessageBufferStructure selected)
        {
            if(!lowestBufferTransmittedFirst.Value)
            {
                var comparison = GetArbitrationValue(contender).CompareTo(GetArbitrationValue(selected));
                if(comparison != 0)
                {
                    return comparison < 0;
                }
            }
            return contenderOffset < selectedOffset;
        }

        private ulong GetArbitrationValue(MessageBufferStructure messageBuffer)
        {
            var remote = messageBuffer.RemoteTransmissionRequest && !(fdOperationEnabled.Value && messageBuffer.ExtendedDataLength);
            var value = (ulong)messageBuffer.StandardId << 21;
            value |= messageBuffer.IdExtendedBit
                ? (3UL << 19) | ((ulong)messageBuffer.ExtensionId << 1) | (remote ? 1UL : 0UL)
                : remote ? 1UL << 20 : 0;
            return localPriorityEnabled.Value ? ((ulong)messageBuffer.Priority << 32) | value : value;
        }

        protected void ScanTransmitPriorityStatus(ulong? transmittingMailbox = null)
        {
            transmitPriorityStatus &= ~(PriorityStatusValid | InactiveMailboxFound);
            if(MemoryErrorRequestsFreeze)
            {
                return;
            }
            var index = FirstApplicationMailbox;
            ulong? lowestOffset = null;
            MessageBufferStructure lowest = default;
            var injectionBurst = InternalInjectionBurst;
            foreach(var offset in MessageBufferOffsetsIterator.Skip(index).Take(LastApplicationMailbox - index + 1))
            {
                if(offset != transmittingMailbox)
                {
                    ulong dataXor = 0;
                    if(offset == injectionBurst && !TryGetInternalReadXor(offset, MemoryAccessSource.TransmitArbitration, out dataXor))
                    {
                        SetState(State.Freeze);
                        return;
                    }
                    var control = messageBuffers.ReadDoubleWord((long)offset) ^ (uint)dataXor;
                    var code = (control >> 24) & 0xf;
                    if(code == (uint)TxMessageBufferCode.Inactive || code == (uint)RxMessageBufferCode.Inactive)
                    {
                        PublishTransmitPriorityStatus(index, inactive: true);
                        return;
                    }
                    if(MessageBufferStructure.IsTransmitCode(control))
                    {
                        var candidate = MessageBufferStructure.FetchMetadata(messageBuffers, offset, dataXor);
                        if(!lowestOffset.HasValue || HasHigherPriority(lowestOffset.Value, lowest, offset, candidate))
                        {
                            lowestOffset = offset;
                            lowest = candidate;
                        }
                    }
                }
                index++;
            }
            if(lowestOffset.HasValue)
            {
                PublishTransmitPriorityStatus(GetMessageBufferIndexByOffset(lowestOffset.Value), inactive: false);
            }
        }

        private void PublishTransmitPriorityStatus(int index, bool inactive)
        {
            transmitPriorityStatus = ((uint)index << 16) | PriorityStatusValid | (inactive ? InactiveMailboxFound : 0);
        }

        protected virtual bool DeferMailboxAbort(ulong offset) => activeTransmit == offset;

        private void NormalizeTransmitFormat(ref MessageBufferStructure mailbox)
        {
            mailbox.ExtendedDataLength &= fdOperationEnabled.Value;
            mailbox.BitRateSwitch &= mailbox.ExtendedDataLength;
            mailbox.RemoteTransmissionRequest &= !mailbox.ExtendedDataLength;
        }

        private void StartTransmission(ulong offset, MessageBufferStructure candidate, bool arbitrationMetadataChanged = false,
            bool refreshing = false)
        {
            activeTransmit = offset;

            var region = GetMessageBufferRegionByOffset(offset);
            var payloadCapacity = (int)(GetMessageBufferSizeByRegion(region) - MessageBufferStructure.MetaSize);
            var messageBuffer = arbitrationMetadataChanged ? MessageBufferStructure.FetchMetadata(messageBuffers, offset) : candidate;
            LoadMailbox(ref messageBuffer);
            var generation = transmitGeneration;
            Span<byte> LoadMailbox(ref MessageBufferStructure mailbox)
            {
                NormalizeTransmitFormat(ref mailbox);
                return mailbox.FetchData(messageBuffers, offset, payloadCapacity);
            }
            CANMessageFrame MoveOut()
            {
                ulong metadataXor = 0;
                if(offset == InternalInjectionBurst && !TryGetInternalReadXor(offset, MemoryAccessSource.TransmitMoveOut, out metadataXor))
                {
                    FreezeBeforeTransmit(offset);
                    return null;
                }
                var transmittedMailbox = MessageBufferStructure.FetchMetadata(messageBuffers, offset, metadataXor);
                var payload = LoadMailbox(ref transmittedMailbox);
                if(!transmittedMailbox.RemoteTransmissionRequest && !TryApplyTransmitPayloadECC(offset, payload))
                {
                    FreezeBeforeTransmit(offset);
                    return null;
                }
                var serialFrame = ReadTransmitSerialFrame(transmittedMailbox);
                if(serialFrame == null)
                {
                    FreezeBeforeTransmit(offset);
                }
                return serialFrame;
            }
            void Complete(CANMessageFrame transmittedFrame, FrameTimestamps timestamps, uint crc)
            {
                if(generation != transmitGeneration)
                {
                    return;
                }
                var index = GetMessageBufferIndexByOffset(offset);
                messageBuffer.Timestamp = SelectMailboxTimestamp(timestamps.Legacy, timestamps.HighResolution);
                if(timestamps.HighResolution is { } capture)
                {
                    mailboxTimestamps[index] = capture;
                }
                messageBuffer.Finalize(messageBuffers, offset);
                this.Log(LogLevel.Noisy, "Saved frame: {0}", messageBuffer);

                // FrameSent and the receive or transmit IRQs can reset the controller synchronously.
                SendFrame(transmittedFrame, timestamps, offset, generation);
                if(generation != transmitGeneration)
                {
                    return;
                }

                if((transmitPriorityStatus & InactiveMailboxFound) == 0)
                {
                    PublishTransmitPriorityStatus(index, inactive: true);
                }
                lastTransmitCRC = crc;
                transmittedCRCMailbox.Value = (uint)index;
                messageBufferInterrupt[index].Value = true;

                UpdateInterrupts();
                if(generation == transmitGeneration)
                {
                    AdvanceTransmitQueue();
                }
            }
            if(!TryScheduleTransmission(offset, MoveOut, Complete, refreshing))
            {
                var movedFrame = MoveOut();
                if(movedFrame == null)
                {
                    return;
                }
                ScanTransmitPriorityStatus(offset);
                var transmittedFrame = PrepareTransmittedFrame(movedFrame, AllowBitRateSwitch, TransmissionErrorPassive);
                var crc = CalculateTransmitCRC(transmittedFrame, UseISOCanFD);
                var started = CaptureStartTimestamp(transmittedFrame.FDFormat);
                machine.ScheduleAction(TimeInterval.FromSeconds((double)messageBuffer.Size / baudRate),
                    _ => Complete(transmittedFrame, new FrameTimestamps(CaptureFrameTimestamp(),
                        HighResolutionCapture == TimestampCapturePoint.EndOfFrame ? ReadHighResolutionTimer() : started), crc));
            }
        }

        private void AdvanceTransmitQueue()
        {
            if(awaitingStateRequest.HasValue || moduleState != State.Normal)
            {
                activeTransmit = null;
                FinishPendingModeChange();
                return;
            }
            ProcessQueue();
        }

        private uint ReadMessageBufferWord(long wordOffset, uint byteEnable)
        {
            // A correctable ECC interrupt can reset and refill the FIFO before the read returns.
            var generation = legacyHeadGeneration;
            var lastDMAWord = wordOffset == LegacyRxFifoLastWordOffset && (byteEnable & 8) != 0
                && LegacyFifoUsesDMA && legacyRxFifo.Count != 0;
            var raw = messageBuffers.ReadDoubleWord(wordOffset);
            var value = HostErrorInjectionEnabled(wordOffset) ? ApplyHostMemoryECC(wordOffset, raw, byteEnable) : raw;
            var busy = MailboxBusyMask((ulong)wordOffset);
            ReadMailboxControlStatus((ulong)wordOffset, raw | busy);
            if(lastDMAWord && generation == legacyHeadGeneration)
            {
                ConsumeLegacyRxFifo();
            }
            return value | busy;
        }

        private void UpdateLegacyRxFifoMemory()
        {
            if(legacyRxFifo.Count == 0)
            {
                return;
            }

            legacyRxFifo.Peek().CommitToMemory(messageBuffers, 0);
        }

        private void ConsumeLegacyRxFifo()
        {
            if(!AdvanceLegacyRxFifo())
            {
                return;
            }
            UpdateLegacyRxFifoMemory();
            messageBufferInterrupt[LegacyRxFifoInterruptFramesAvailable].Value = legacyRxFifo.Count != 0;
            UpdateInterrupts();
        }

        private void ClearLegacyRxFifo(bool clearFramesAvailable)
        {
            ResetLegacyRxFifo();
            if(clearFramesAvailable)
            {
                messageBufferInterrupt[LegacyRxFifoInterruptFramesAvailable].Value = false;
            }
            UpdateInterrupts();
        }

        private bool HandleLegacyRxFifoFrame(CANMessageFrame frame, SerialReception? reception, FrameTimestamps timestamps, out bool fifoFull,
            Action<Action> scheduleMoveIn)
        {
            fifoFull = false;
            if(!legacyFifoEnable.Value || frame.FDFormat || frame.Data.Length > LegacyRxFifoStructure.PayloadCapacity)
            {
                return false;
            }

            if(!TryMatchLegacyFifoFilter(frame, out var matchedFilter))
            {
                // A failed filter read aborts reception before the frame can reach another destination.
                return true;
            }

            if(matchedFilter == -1)
            {
                return false;
            }

            if(legacyRxFifo.Count == LegacyRxFifoSize)
            {
                fifoFull = true;
                return false;
            }

            if(!reception.HasValue)
            {
                scheduleMoveIn(() =>
                {
                    var source = StoreReceiveSerialBuffer(frame, timestamps);
                    if(ReadEntry(source) is { } entry)
                    {
                        PublishLegacyFifoEntry(entry);
                    }
                });
                return true;
            }

            if(ReadEntry(reception.Value) is { } captured)
            {
                if(scheduleMoveIn == null)
                {
                    PublishLegacyFifoEntry(captured);
                }
                else
                {
                    scheduleMoveIn(() => PublishLegacyFifoEntry(captured));
                }
            }
            return true;

            LegacyRxFifoStructure? ReadEntry(SerialReception source) =>
                TryReadSerialReception(source, LegacyRxFifoStructure.PayloadCapacity, out var header, out var data, timestamps.Legacy)
                    ? LegacyRxFifoStructure.FromSerialReception(header, data, matchedFilter) : null;
        }

        private void PublishLegacyFifoEntry(LegacyRxFifoStructure entry)
        {
            // A direct ICAN delivery may fill the FIFO while a replay frame waits to move in.
            if(legacyRxFifo.Count == LegacyRxFifoSize)
            {
                messageBufferInterrupt[LegacyRxFifoInterruptOverflow].Value = true;
                UpdateInterrupts();
                return;
            }

            messageBufferInterrupt[LegacyRxFifoInterruptFramesAvailable].Value = true;
            legacyRxFifo.Enqueue(entry);
            if(legacyRxFifo.Count == 1)
            {
                UpdateLegacyRxFifoMemory();
            }

            if(legacyRxFifo.Count == LegacyRxFifoSize - 1)
            {
                messageBufferInterrupt[LegacyRxFifoInterruptWarning].Value = true;
            }
            UpdateInterrupts();
        }

        private bool TryMatchLegacyFifoFilter(CANMessageFrame frame, out int match)
        {
            match = -1;
            var format = legacyFilterFormat.Value;
            if(format == LegacyFilterFormat.D)
            {
                return true;
            }

            var type = (frame.RemoteFrame ? 1u << 31 : 0) | (frame.ExtendedFormat ? 1u << 30 : 0);
            var (key, validBits, filtersPerWord) = format switch
            {
                LegacyFilterFormat.A => (type | (frame.ExtendedId << 1), frame.ExtendedFormat ? 0xfffffffeu : 0xfff80000u, 1),
                LegacyFilterFormat.B => ((type >> 16) | (frame.ExtendedId >> 15), frame.ExtendedFormat ? 0xffffu : 0xfff8u, 2),
                _ => (frame.ExtendedId >> 21, 0xffu, 4), // Format C compares the eight high ID bits.
            };
            var width = 32 / filtersPerWord;
            var configuredWords = 8 * ((int)numberOfLegacyRxFifoFilters.Value + 1);
            var availableWords = (LastApplicationMailbox + 1 - LegacyRxFifoReservedMailboxes)
                * (LegacyRxFifoBufferSize / LegacyRxFifoFilterSize);
            var count = Math.Min(configuredWords, availableWords);
            var globalMask = (uint)legacyRxFifoGlobalMask.Value;
            var individualMaskCount = individualMaskingAndQueue.Value ? Math.Min(FirstApplicationMailbox, individualMaskBits.Length) : 0;
            var injectionBurst = InternalInjectionBurst;
            ulong dataXor = 0;
            for(var index = 0; index < count; index++)
            {
                var offset = LegacyRxFifoFiltersOffset + index * LegacyRxFifoFilterSize;
                if((index & 1) == 0)
                {
                    dataXor = 0;
                    if((ulong)offset == injectionBurst && !TryGetReceiveReadXor((ulong)offset, MemoryAccessSource.ReceiveMatching, out dataXor))
                    {
                        return false;
                    }
                }
                var filter = messageBuffers.ReadDoubleWord(offset) ^ (uint)(dataXor >> (32 * (index & 1)));
                uint mask;
                if(index < individualMaskCount)
                {
                    if(!TryReadReceiveRAMWord(IndividualMaskInjectionBase + (uint)index * sizeof(uint), individualMaskBits[index],
                        MemoryAccessSource.ReceiveMatching, out mask))
                    {
                        return false;
                    }
                }
                else
                {
                    if(index == individualMaskCount && !TryReadReceiveRAMWord(GlobalMaskInjectionBase + 4, globalMask,
                        MemoryAccessSource.ReceiveMatching, out globalMask))
                    {
                        return false;
                    }
                    mask = globalMask;
                }
                for(var part = 0; part < filtersPerWord; part++)
                {
                    var shift = 32 - (part + 1) * width;
                    if(((filter ^ (key << shift)) & mask & (validBits << shift)) == 0)
                    {
                        match = index * filtersPerWord + part;
                        return true;
                    }
                }
            }
            return true;
        }

        private bool TryFindReceiveMailbox(CANMessageFrame frame, out (ulong Offset, int Index, bool Free)? match)
        {
            var first = FirstApplicationMailbox;
            var index = first - 1;
            var count = LastApplicationMailbox - first + 1;
            match = null;
            var queue = individualMaskingAndQueue.Value;
            var injectionBurst = InternalInjectionBurst;
            foreach(var offset in MessageBufferOffsetsIterator.Skip(first).Take(count))
            {
                index++;
                ulong dataXor = 0;
                if(offset == injectionBurst && !TryGetReceiveReadXor(offset, MemoryAccessSource.ReceiveMatching, out dataXor))
                {
                    return false;
                }
                var control = messageBuffers.ReadDoubleWord((long)offset) ^ (uint)dataXor;
                var code = (byte)((control >> 24) & 0xF);
                if(!MessageBufferStructure.IsReceiveCode(code))
                {
                    continue;
                }
                var candidate = MessageBufferStructure.FetchMetadata(messageBuffers, offset, dataXor);
                if(!TryGetMailboxReceiveMask(index, out var mask))
                {
                    return false;
                }
                if(new MessageBufferMatcher(mask).IsMatching(frame, candidate, entireArbitrationFieldComparison.Value))
                {
                    var free = lockedReceiveMailbox?.Offset != offset
                        && (candidate.RxMessageCode == RxCode.Empty || servicedReceiveMailboxes[index]);
                    match = (offset, index, free);
                    if(free || !queue)
                    {
                        break;
                    }
                }
            }
            return true;
        }

        private void ReceiveIntoMailbox(ulong offset, int index, SerialReception serial, bool timed)
        {
            if(lockedReceiveMailbox?.Offset == offset || (timed && mailboxMoveIn.HasValue))
            {
                pendingReception = (offset, index, serial, timed);
                return;
            }
            if(pendingReception?.Offset == offset)
            {
                pendingReception = null;
            }
            PublishReception(offset, index, serial, timed);
        }

        private void PublishReception(ulong offset, int index, SerialReception serial, bool timed)
        {
            if(!TryGetReceiveReadXor(offset, MemoryAccessSource.ReceiveMoveIn, out var dataXor))
            {
                return;
            }
            var messageBuffer = MessageBufferStructure.FetchMetadata(messageBuffers, offset, dataXor);
            var overrun = messageBuffer.RxMessageCode != RxCode.Empty && !servicedReceiveMailboxes[index];
            var region = GetMessageBufferRegionByOffset(offset);
            var payloadCapacity = (int)(GetMessageBufferSizeByRegion(region) - MessageBufferStructure.MetaSize);
            if(!TryReadSerialReceiveTimestamp(serial, out var timestamp)
                || !TryReadSerialReception(serial, payloadCapacity, out var header, out var data))
            {
                return;
            }
            header.MessageBufferCode = (byte)(overrun ? RxMessageBufferCode.Overrun : RxMessageBufferCode.Full);
            header.LocalPriority = messageBuffer.LocalPriority;
            var moveIn = new MailboxMoveIn(offset, index, header, data, timestamp);
            if(timed && !Freeze)
            {
                // Keep the ECC-checked contents independent of the SMB while CHI completes the move.
                // The analogue specifies BUSY and the start boundary, without a copy cycle count.
                mailboxMoveIn = moveIn;
                UpdateMailboxMoveInClock(newCycles: 1);
                return;
            }
            var replaced = CancelMailboxMoveIn(offset);
            CommitMailboxMoveIn(moveIn);
            if(replaced)
            {
                PublishPendingReception();
            }
        }

        private void UpdateMailboxMoveInClock(ulong newCycles = 0)
        {
            if(mailboxMoveIn.HasValue)
            {
                UpdateTimedOperationClock(mailboxMoveInTimer, HostClock, ref mailboxMoveInClockDivider, newCycles);
            }
        }

        private bool CancelMailboxMoveIn(ulong offset)
        {
            if(mailboxMoveIn?.Offset != offset)
            {
                return false;
            }
            mailboxMoveIn = null;
            mailboxMoveInTimer.Enabled = false;
            return true;
        }

        private void CompleteMailboxMoveIn()
        {
            if(mailboxMoveIn is { } moveIn)
            {
                mailboxMoveIn = null;
                if(TryGetMailboxControlStatusIndex(moveIn.Offset, out var index) && index == moveIn.Index)
                {
                    CommitMailboxMoveIn(moveIn);
                }
                PublishPendingReception();
            }
        }

        private void CommitMailboxMoveIn(MailboxMoveIn moveIn)
        {
            var (offset, index, header, data, timestamp) = moveIn;
            if(data.Length != 0)
            {
                messageBuffers.WriteBytes((long)(offset + MessageBufferStructure.MetaSize), data, 0, data.Length);
            }
            header.StoreMetadata(messageBuffers, offset);
            if(timestamp is { } capture)
            {
                mailboxTimestamps[index] = capture;
            }
            servicedReceiveMailboxes[index] = false;
            if(timerSyncEnabled.Value && index == FirstApplicationMailbox)
            {
                AdvanceFrameCounter();
                timerCount = 0;
                lastTimerSyncAt = timerUpdatedAt;
            }
            messageBufferInterrupt[index].Value = true;
            UpdateInterrupts();
        }

        private void TransmitRemoteAnswer(CANMessageFrame request, ulong? transmittingMailbox)
        {
            var first = FirstApplicationMailbox;
            var injectionBurst = InternalInjectionBurst;
            foreach(var offset in MessageBufferOffsetsIterator.Skip(first).Take(LastApplicationMailbox - first + 1))
            {
                if(offset == transmittingMailbox)
                {
                    continue;
                }
                ulong dataXor = 0;
                if(offset == injectionBurst && !TryGetReceiveReadXor(offset, MemoryAccessSource.ReceiveMatching, out dataXor))
                {
                    return;
                }
                var control = messageBuffers.ReadDoubleWord((long)offset) ^ (uint)dataXor;
                if((control & MessageBufferCodeMask) != (uint)RxMessageBufferCode.RAnswer << 24)
                {
                    continue;
                }
                var candidate = MessageBufferStructure.FetchMetadata(messageBuffers, offset, dataXor);
                if(!candidate.ExtendedDataLength && candidate.IdExtendedBit == request.ExtendedFormat && candidate.Id == request.Id)
                {
                    messageBuffers.WriteDoubleWord((long)offset,
                        (control & ~MessageBufferCodeMask) | ((uint)TxMessageBufferCode.TAnswer << 24));
                    TryTransmitFromMessageBuffer(offset);
                    return;
                }
            }
        }

        protected void HandleReceivedFrame(CANMessageFrame frame, FrameTimestamps timestamps, ulong? transmittingMailbox = null,
            Action<Action> scheduleMoveIn = null, bool timedMailboxMoveIn = false)
        {
            if(frame.FDFormat && !fdOperationEnabled.Value)
            {
                return;
            }
            var staged = timedMailboxMoveIn && scheduleMoveIn != null;
            if(staged && EnhancedFifoEnabled)
            {
                scheduleMoveIn(() => HandleReceivedFrame(frame, timestamps, transmittingMailbox, timedMailboxMoveIn: true));
                return;
            }
            var serial = staged ? (SerialReception?)null : StoreReceiveSerialBuffer(frame, timestamps);
            var respondToRequest = frame.RemoteFrame && !remoteRequestStoring.Value;
            var mailboxFirst = !respondToRequest && messageBuffersReceptionPriority.Value;
            (ulong Offset, int Index, bool Free)? mailbox = null;
            if(mailboxFirst && !TryFindReceiveMailbox(frame, out mailbox))
            {
                return;
            }
            if(mailbox is { } first && (first.Free || !individualMaskingAndQueue.Value || EnhancedFifoEnabled))
            {
                MoveIntoMailbox(first.Offset, first.Index);
                return;
            }

            var fifoHandled = EnhancedFifoEnabled
                ? HandleEnhancedFifoFrame(frame, serial.Value, timestamps.Legacy, out var fifoFull)
                : HandleLegacyRxFifoFrame(frame, serial, timestamps, out fifoFull, scheduleMoveIn);
            if(fifoHandled)
            {
                return;
            }

            if(!mailboxFirst && !respondToRequest && !TryFindReceiveMailbox(frame, out mailbox))
            {
                return;
            }
            if(mailbox is { } fallback)
            {
                MoveIntoMailbox(fallback.Offset, fallback.Index);
                return;
            }

            if(staged)
            {
                scheduleMoveIn(() =>
                {
                    StoreReceiveSerialBuffer(frame, timestamps);
                    if(fifoFull)
                    {
                        messageBufferInterrupt[LegacyRxFifoInterruptOverflow].Value = true;
                        UpdateInterrupts();
                    }
                });
                return;
            }

            if(fifoFull)
            {
                if(EnhancedFifoEnabled)
                {
                    enhancedFlags |= EnhancedOverflow;
                }
                else
                {
                    messageBufferInterrupt[LegacyRxFifoInterruptOverflow].Value = true;
                }
                UpdateInterrupts();
                return;
            }

            if(respondToRequest && !ListenOnly)
            {
                TransmitRemoteAnswer(frame, transmittingMailbox);
            }

            void MoveIntoMailbox(ulong offset, int index)
            {
                if(serial is { } stored)
                {
                    ReceiveIntoMailbox(offset, index, stored, timedMailboxMoveIn);
                    return;
                }

                matchedWireMailbox = offset;
                scheduleMoveIn(() =>
                {
                    if(matchedWireMailbox == offset)
                    {
                        matchedWireMailbox = null;
                        ReceiveIntoMailbox(offset, index, StoreReceiveSerialBuffer(frame, timestamps), timed: true);
                    }
                });
            }
        }

        private uint MailboxBusyMask(ulong offset) => mailboxMoveIn?.Offset == offset ? 1u << 24 : 0u;

        private void ReadMailboxControlStatus(ulong offset, uint control)
        {
            if(IsResetHeld || lockedReceiveMailbox?.Offset == offset || !TryGetMailboxControlStatusIndex(offset, out var index))
            {
                return;
            }
            UnlockReceiveMailbox();
            var code = (RxMessageBufferCode)((control >> 24) & 0xf);
            if((Ready || Freeze) && (code is RxMessageBufferCode.Full or RxMessageBufferCode.Overrun
                || (code == RxMessageBufferCode.Empty && !individualMaskingAndQueue.Value)))
            {
                lockedReceiveMailbox = (offset, index);
            }
        }

        private void WriteMailboxControl(ulong offset, int index, uint value, YuntuCortexM timedCpu)
        {
            var abort = false;
            if(abortEnable.Value)
            {
                var control = messageBuffers.ReadDoubleWord((long)offset);
                abort = (value & MessageBufferCodeMask) == ((uint)TxMessageBufferCode.Abort << 24);
                if(((control & (1u << 27)) != 0 && messageBufferInterrupt[index].Value) || (abort && DeferMailboxAbort(offset)))
                {
                    return;
                }
            }
            var previousTransmit = activeTransmit;
            var moveInWasRunning = mailboxMoveInTimer.Enabled;
            transmitPriorityStatus &= ~PriorityStatusValid;
            servicedReceiveMailboxes[index] = false;
            if(lockedReceiveMailbox?.Offset == offset)
            {
                lockedReceiveMailbox = null;
            }
            if(pendingReception?.Offset == offset)
            {
                pendingReception = null;
            }
            var newCode = (byte)((value & MessageBufferCodeMask) >> 24);
            if(matchedWireMailbox == offset && (newCode == (byte)RxMessageBufferCode.Inactive || newCode == (byte)TxMessageBufferCode.Inactive))
            {
                matchedWireMailbox = null;
            }
            var canceled = CancelMailboxMoveIn(offset);
            messageBuffers.WriteDoubleWord((long)offset, value);
            if(canceled)
            {
                PublishPendingReception();
            }
            if(abort)
            {
                CompleteMailboxAbort(offset);
            }
            else
            {
                TryTransmitFromMessageBuffer(offset);
            }
            if(timedCpu != null && (activeTransmit != previousTransmit || (!moveInWasRunning && mailboxMoveInTimer.Enabled)))
            {
                timedCpu.RequestTranslationBlockRestart(quiet: true);
            }
        }

        private static bool IsControlWord(ulong regionOffset, uint mailboxSize)
            => regionOffset % mailboxSize == 0 && regionOffset + mailboxSize <= MessageBufferRegionSize;

        private bool TryGetMailboxControlStatusIndex(ulong offset, out int index)
        {
            index = -1;
            var regionOffset = offset % MessageBufferRegionSize;
            var mailboxSize = GetMessageBufferSizeByRegion(GetMessageBufferRegionByOffset(offset));
            if(!IsControlWord(regionOffset, mailboxSize))
            {
                return false;
            }
            index = GetMessageBufferIndexByOffset(offset);
            return index >= FirstApplicationMailbox && index <= LastApplicationMailbox;
        }

        private void UnlockReceiveMailbox()
        {
            if(lockedReceiveMailbox is { } locked)
            {
                servicedReceiveMailboxes[locked.Index] = true;
                lockedReceiveMailbox = null;
            }
            if(!pendingReception.HasValue)
            {
                return;
            }
            var moveInWasRunning = mailboxMoveInTimer.Enabled;
            PublishPendingReception();
            // TIMER and C/S of a different mailbox can both unblock a timed move-in.
            if(!moveInWasRunning && mailboxMoveInTimer.Enabled
                && machine.GetSystemBus(this).TryGetTransactionInitiator(out var initiator)
                && initiator is YuntuCortexM cpu && cpu.OnPossessedThread)
            {
                cpu.RequestTranslationBlockRestart(quiet: true);
            }
        }

        private void PublishPendingReception()
        {
            if(pendingReception is not { } pending || lockedReceiveMailbox?.Offset == pending.Offset || mailboxMoveIn.HasValue
                || !(Ready || Freeze) || !BusClockEnabled)
            {
                return;
            }
            pendingReception = null;
            if(TryGetMailboxControlStatusIndex(pending.Offset, out var index) && index == pending.Index)
            {
                PublishReception(pending.Offset, index, pending.Serial, pending.Timed);
            }
        }

        private bool TryGetMailboxReceiveMask(int index, out uint mask)
        {
            if(individualMaskingAndQueue.Value)
            {
                return TryReadReceiveRAMWord(IndividualMaskInjectionBase + (uint)index * sizeof(uint), individualMaskBits[index],
                    MemoryAccessSource.ReceiveMatching, out mask);
            }

            var (raw, physical) = index switch
            {
                14 => (rxMessageBuffer14Mask.Value, GlobalMaskInjectionBase + 8),
                15 => (rxMessageBuffer15Mask.Value, GlobalMaskInjectionBase + 12),
                _ => (rxMessageBuffersGlobalMask.Value, GlobalMaskInjectionBase),
            };
            return TryReadReceiveRAMWord(physical, (uint)raw, MemoryAccessSource.ReceiveMatching, out mask);
        }

        private int GetMessageBufferRegionByOffset(ulong offset)
        {
            return (int)(offset / MessageBufferRegionSize);
        }

        private uint GetMessageBufferSizeByRegion(int regionIndex)
        {
            if(regionIndex > MessageBufferRegionsCount)
            {
                throw new ArgumentException($"regionIndex should be between 0 and {MessageBufferRegionsCount - 1}", "regionIndex");
            }

            return GetMessageBufferSize(messageBufferSize[regionIndex].Value);
        }

        private static uint GetMessageBufferSize(MessageBufferSize size)
        {
            switch(size)
            {
            case MessageBufferSize._8bytes:
                return 8 + 8;
            case MessageBufferSize._16bytes:
                return 8 + 16;
            case MessageBufferSize._32bytes:
                return 8 + 32;
            case MessageBufferSize._64bytes:
                return 8 + 64;
            default:
                throw new UnreachableException();
            }
        }

        private int GetMessageBufferIndexByOffset(ulong offset)
        {
            var messageBufferRegion = 0;
            var messageBufferIndex = 0;
            while(offset >= MessageBufferRegionSize)
            {
                offset -= MessageBufferRegionSize;
                messageBufferIndex += MessageBufferRegionSize / (int)GetMessageBufferSizeByRegion(messageBufferRegion);
                messageBufferRegion += 1;
            }
            return messageBufferIndex + (int)offset / (int)GetMessageBufferSizeByRegion(messageBufferRegion);
        }

        private uint GetMessageBufferOffsetByIndex(int messageBufferIndex)
        {
            var currentRegion = 0U;
            var currentOffset = 0U;
            for(var i = 0; i < MessageBufferRegionsCount; ++i)
            {
                var currentRegionSize = GetMessageBufferSizeByRegion(i);
                if(messageBufferIndex * currentRegionSize < MessageBufferRegionSize)
                {
                    return currentOffset + (uint)messageBufferIndex * currentRegionSize;
                }

                currentRegion += 1;
                currentOffset += currentRegionSize;
                messageBufferIndex -= MessageBufferRegionSize / (int)currentRegionSize;
            }
            return 0;
        }

        private IEnumerable<ulong> MessageBufferOffsetsIteratorForRegion(int regionIndex) =>
            Enumerable.Range(0, MessageBufferRegionSize / (int)GetMessageBufferSizeByRegion(regionIndex))
                .Select(index => (ulong)(MessageBufferRegionSize * regionIndex + index * GetMessageBufferSizeByRegion(regionIndex)))
                .Where(offset => offset < messageBufferRange.Size);

        private void SendFrame(CANMessageFrame frame, FrameTimestamps timestamps, ulong mailboxOffset, uint generation)
        {
            this.Log(LogLevel.Noisy, "Transmitted frame: {0}", frame);
            if(ListenOnly)
            {
                this.Log(LogLevel.Debug, "Transmission is disabled, listen-only enabled");
                return;
            }

            if(!LoopBack)
            {
                FrameSent?.Invoke(frame);
                this.Log(LogLevel.Debug, "Transmission succeeded");
            }

            if(generation == transmitGeneration && !selfReceptionDisable.Value)
            {
                if(LoopBack)
                {
                    ReportSuccessfulReception(frame);
                }
                this.Log(LogLevel.Debug, "Transmission loopbacked");
                HandleReceivedFrame(frame, new FrameTimestamps(timestamps.Legacy, timestamps.SelfReceive ?? timestamps.HighResolution), mailboxOffset);
            }
        }

        private void RegisterMessageBufferInterruptFlags(DoubleWordRegister flagRegister, DoubleWordRegister maskRegister, int start, int fieldStart = 0, int fieldMax = 32)
        {
            var flags = Math.Min(fieldMax, (int)numberOfMessageBuffers - start);
            if(fieldMax - flags > 0)
            {
                flagRegister.WithReservedBits(fieldStart + flags, fieldMax - flags);
                maskRegister.WithReservedBits(fieldStart + flags, fieldMax - flags);
            }

            flagRegister.WithChangeCallback((_, __) => UpdateInterrupts());
            maskRegister.WithChangeCallback((_, __) => UpdateInterrupts());

            for(var i = 0; i < flags; ++i)
            {
                var index = i + start;

                maskRegister
                    .WithFlag(i + fieldStart, out messageBufferInterruptEnable[index], name: $"Buffer MB{index} Mask (IMASK{index / 32}.BUF{index}M)");

                flagRegister
                    .WithFlag(i + fieldStart, out messageBufferInterrupt[index], FieldMode.WriteOneToClear | FieldMode.Read, name: $"Buffer MB{index} Interrupt (IFLAG{index / 32}.BUF{index}I)");
            }
        }

        private Action<T, T> GetFreezeModeOnlyWritableChangeCallback<T>(Func<IRegisterField<T>> getField, string fieldName)
        {
            return (previousValue, _) =>
            {
                if(!Freeze)
                {
                    this.Log(LogLevel.Debug, "Write to {0} blocked, not in Freeze mode", fieldName);
                    getField().Value = previousValue;
                }
            };
        }

        private void RunArbitrationProcess()
        {
            if(!Ready || ListenOnly)
            {
                return;
            }

            var index = FirstApplicationMailbox;
            foreach(var offset in MessageBufferOffsetsIterator.Skip(index).Take(LastApplicationMailbox - index + 1))
            {
                QueueTransmission(offset);
            }
            TriggerTransmit();
            if(Ready && !activeTransmit.HasValue)
            {
                ScanTransmitPriorityStatus();
            }
        }

        protected virtual void UpdateInterrupts()
        {
            var lowMailboxMask = LegacyFifoInterruptMask;
            var enabled = BusClockEnabled;
            var interrupt = enabled && Enumerable.Range(0, (int)numberOfMessageBuffers).Any(i =>
                (i >= 32 || (lowMailboxMask & (1u << i)) != 0)
                && messageBufferInterrupt[i].Value && messageBufferInterruptEnable[i].Value);

            if(interrupt != IRQ.IsSet)
            {
                this.Log(LogLevel.Debug, "IRQ: {0}", interrupt);
            }
            IRQ.Set(interrupt);
            UpdateFifoSignals(enabled);
        }

        private void UpdateWakeUpIRQ() => WakeUp.Set((wakeUpInterruptMask.Value && selfWakeUpEnable.Value && selfWakeUpPending)
            || (networkingStatus & networkingControl & NetworkingWakeFlags) != 0);

        private void RequestSoftReset()
        {
            if(LowPower || !BusClockEnabled || softResetPhase != SoftResetPhase.Idle)
            {
                return;
            }
            SynchronizeBusTime();
            StartSoftResetPhase(SoftResetPhase.Protocol);
        }

        private void AdvanceSoftReset()
        {
            var phase = softResetPhase;
            // Renode batches expired callbacks. An earlier callback can cancel this request,
            // arm another one, or stop its clock before this one-shot reaches the handler.
            if(phase == SoftResetPhase.Idle || softResetTimer.Enabled || LowPower || !BusClockEnabled
                || (phase == SoftResetPhase.Protocol ? ProtocolEngineClock : HostClock).Frequency == 0)
            {
                return;
            }
            if(phase == SoftResetPhase.Protocol)
            {
                StartSoftResetPhase(SoftResetPhase.Acknowledge);
                return;
            }
            ResetController(software: true);
        }

        private void StartSoftResetPhase(SoftResetPhase phase)
        {
            // The DFP specifies a clock-domain handshake without a cycle count. Model one
            // protocol cycle to process the request, then one host cycle to publish the acknowledgement.
            softResetPhase = phase;
            UpdateSoftResetClock(1);
        }

        private void UpdateSoftResetClock(ulong newCycles = 0)
        {
            if(softResetPhase == SoftResetPhase.Idle)
            {
                return;
            }
            var clock = softResetPhase == SoftResetPhase.Protocol ? ProtocolEngineClock : HostClock;
            UpdateTimedOperationClock(softResetTimer, clock, ref softResetClockDivider, newCycles);
        }

        private void DelayFaultConfinement(bool previousPassive)
        {
            // Use the DFP's one-bit propagation bound for the host-visible status.
            // The protocol still uses the current counters.
            if(previousPassive == ConfiguredErrorPassive)
            {
                faultConfinementBeforeUpdate = null;
                faultConfinementTimer.Enabled = false;
                return;
            }
            faultConfinementBeforeUpdate = previousPassive;
            UpdateFaultConfinementClock(NominalBitCycles);
        }

        private void UpdateFaultConfinementClock(ulong newCycles = 0)
        {
            if(faultConfinementBeforeUpdate.HasValue)
            {
                UpdateTimedOperationClock(faultConfinementTimer, ProtocolEngineClock, ref faultConfinementClockDivider, newCycles);
            }
        }

        private void UpdateTimedOperationClock(YuntuCycleTimer timer, (ulong Frequency, ulong Divider) clock,
            ref ulong activeDivider, ulong newCycles)
        {
            if(newCycles != 0)
            {
                activeDivider = clock.Divider;
                timer.SetNextInterval(newCycles * activeDivider);
                timer.RestartPhase();
            }
            if(LowPower || !BusClockEnabled || clock.Frequency == 0)
            {
                timer.Enabled = false;
                return;
            }
            if(activeDivider != clock.Divider)
            {
                const ulong scale = TimeInterval.TicksPerSecond;
                var pending = (UInt128)timer.Value * scale - timer.CyclePhase;
                pending = (pending * clock.Divider + activeDivider - 1) / activeDivider;
                var cycles = (ulong)((pending + scale - 1) / scale);
                activeDivider = clock.Divider;
                timer.SetFrequency(clock.Frequency);
                timer.StartOneShot(cycles, (ulong)((UInt128)cycles * scale - pending));
                return;
            }
            if(timer.Frequency != clock.Frequency)
            {
                if(newCycles == 0)
                {
                    timer.SetFrequencyPreservingPhase(clock.Frequency);
                }
                else
                {
                    timer.SetFrequency(clock.Frequency);
                }
            }
            timer.Enabled = true;
        }

        private TranslationCPU SynchronizeBusTime()
        {
            var cpu = machine.SystemBus.TryGetCurrentCPU(out var currentCPU) ? currentCPU : null;
            cpu?.SyncTime();
            return cpu as TranslationCPU;
        }

        protected YuntuCortexM SynchronizeTimedWrite(long offset)
            => (GetTimedRegisterAccess(offset) & Access.Write) != 0 || IsMailboxControlStatusAddress(offset)
                ? YuntuCortexM.SyncTimedAccess(machine.GetSystemBus(this)) : null;

        protected YuntuCortexM SynchronizeMailboxByteWrite(long offset)
            => IsMailboxControlStatusAddress(offset & ~3L) ? YuntuCortexM.SyncTimedAccess(machine.GetSystemBus(this)) : null;

        private bool IsMailboxControlStatusAddress(long offset) => messageBufferRange.Contains(offset)
            && TryGetMailboxControlStatusIndex((ulong)offset - messageBufferRange.StartAddress, out _);

        private void SetState(State requestedState)
        {
            // It's possible to enter freeze mode directly after exiting Disable mode
            if(requestedState == State.Normal && ((halt.Value && freezeEnable.Value) || MemoryErrorRequestsFreeze))
            {
                requestedState = State.Freeze;
            }
            if(moduleState == requestedState)
            {
                awaitingStateRequest = null;
                return;
            }

            var waitingForStopExit = Stop && requestedState is (State.Normal or State.Freeze);
            if(waitingForStopExit || (moduleState == State.Normal && requestedState != State.Normal && ModeTransitionBusy))
            {
                this.Log(LogLevel.Debug, "Deferring mode change to: {0}", requestedState);
                awaitingStateRequest = requestedState;
                return;
            }
            else
            {
                awaitingStateRequest = null;
            }

            this.Log(LogLevel.Debug, "Changed state: {0} -> {1}", moduleState, requestedState);

            var previousState = moduleState;
            if(requestedState == State.Freeze)
            {
                frozenTransmitWarning = VisibleTransmitErrorCount >= ErrorWarningThreshold;
                frozenReceiveWarning = receiveErrorCounter.Value >= ErrorWarningThreshold;
            }
            moduleState = requestedState;
            if(previousState == State.Freeze && requestedState == State.Normal)
            {
                OnFreezeExited();
            }
            else if(previousState == State.Normal)
            {
                OnProtocolSuspended();
            }
            UpdateSoftResetClock();
            UpdateFaultConfinementClock();
            UpdatePretendedNetworking();
            UpdateCounterClock();
            UpdateMailboxMoveInClock();
            PublishPendingReception();
            if(Ready)
            {
                if(previousState == State.Freeze && !TransmissionBusOff)
                {
                    LatchTransmitWarning(frozenTransmitWarning);
                    LatchReceiveWarning(frozenReceiveWarning);
                    UpdateErrorInterrupts();
                }
                RunArbitrationProcess();
                OnProtocolResumed();
            }
        }

        private void DefineRegisters()
        {
            Registers.ModuleConfiguration.Define(this, 0xD890000F)
                .WithValueField(0, 7, out lastMessageBufferIndex, name: "Number of the Last Message Buffer (MCR.MAXMB)")
                .WithReservedBits(7, 1)
                .WithEnumField(8, 2, out legacyFilterFormat, name: "ID Acceptance Mode (MCR.IDAM)",
                    changeCallback: GetFreezeModeOnlyWritableChangeCallback(() => legacyFilterFormat, "MCR.IDAM"))
                .WithReservedBits(10, 1)
                .WithFlag(11, out fdOperationEnabled, name: "CAN FD Operation Enable (MCR.FDEN)",
                    changeCallback: (previous, _) =>
                    {
                        if(!Freeze)
                        {
                            fdOperationEnabled.Value = previous;
                        }
                    })
                .WithFlag(12, out abortEnable, name: "Abort Enable (MCR.AEN)",
                    changeCallback: GetFreezeModeOnlyWritableChangeCallback(() => abortEnable, "MCR.AEN"))
                .WithFlag(13, out localPriorityEnabled, name: "Local Priority Enable (MCR.LPRIOEN)")
                .WithFlag(14, out networkingEnabled, name: "Pretended Networking Enable (MCR.PNET_EN)")
                .WithFlag(15, out receiveDMAEnable, name: "DMA Enable (MCR.DMA)", changeCallback: (previous, _) =>
                {
                    if(!Freeze)
                    {
                        receiveDMAEnable.Value = previous;
                    }
                    else if(LegacyFifoUsesDMA)
                    {
                        messageBufferInterrupt[LegacyRxFifoInterruptFramesAvailable].Value = legacyRxFifo.Count != 0;
                    }
                    UpdateInterrupts();
                })
                .WithFlag(16, out individualMaskingAndQueue, name: "Individual RX Masking and Queue Enable (MCR.IRMQ)",
                    changeCallback: (previous, _) =>
                    {
                        if(!Freeze) individualMaskingAndQueue.Value = previous;
                    })
                .WithFlag(17, out selfReceptionDisable, name: "Self-Reception Disable (MCR.SRXDIS)",
                    changeCallback: (previous, _) =>
                    {
                        if(!Freeze) selfReceptionDisable.Value = previous;
                    })
                .WithFlag(18, valueProviderCallback: _ => Doze || awaitingStateRequest == State.Doze, writeCallback: (_, value) =>
                {
                    if(value && !Disable)
                    {
                        SetState(State.Doze);
                    }
                    else if(Doze || awaitingStateRequest == State.Doze)
                    {
                        SetState(State.Normal);
                    }
                }, name: "Doze Mode Enable (MCR.DOZE)")
                .WithFlag(19, out wakeUpFromFilteredInput, name: "Wake Up Source (MCR.WAKSRC)")
                .WithFlag(20, FieldMode.Read, valueProviderCallback: _ => LowPower, name: "Low-Power Mode Acknowledge (MCR.LPMACK)")
                .WithFlag(21, out warningEnable,
                    changeCallback: (previous, _) =>
                    {
                        if(!Freeze)
                        {
                            warningEnable.Value = previous;
                        }
                        UpdateErrorInterrupts();
                    }, name: "Warning Interrupt Enable (MCR.WRNEN)")
                .WithFlag(22, out selfWakeUpEnable, changeCallback: (_, __) => UpdateWakeUpIRQ(),
                    name: "Self Wake Up (MCR.SLFWAK)")
                .WithFlag(23, name: "Supervisor Mode (MCR.SUPV)")
                .WithFlag(24, FieldMode.Read, valueProviderCallback: _ => Freeze, name: "Freeze Mode Acknowledge (MCR.FRZACK)")
                .WithFlag(25, valueProviderCallback: _ => softResetPhase != SoftResetPhase.Idle,
                    writeCallback: (_, value) => { if(value) RequestSoftReset(); }, name: "Soft Reset (MCR.SOFTRST)")
                .WithFlag(26, out wakeUpInterruptMask, changeCallback: (_, __) => UpdateWakeUpIRQ(),
                    name: "Wake Up Interrupt Mask (MCR.WAKMSK)")
                .WithFlag(27, FieldMode.Read, valueProviderCallback: _ => !Ready, name: "FlexCAN Not Ready (MCR.NOTRDY)")
                .WithFlag(28, out halt, name: "Halt FlexCAN (MCR.HALT)")
                .WithFlag(29, out legacyFifoEnable, name: "Legacy RX FIFO Enable (MCR.RFEN)", changeCallback: (previous, _) =>
                {
                    if(!Freeze)
                    {
                        legacyFifoEnable.Value = previous;
                        return;
                    }
                    if(EnhancedFifoEnabled)
                    {
                        legacyFifoEnable.Value = false;
                        return;
                    }
                    // IFLAG1[4:1] become reserved when RFEN remaps the low mailboxes.
                    for(var index = 1; index < LegacyRxFifoInterruptFramesAvailable; index++)
                    {
                        messageBufferInterrupt[index].Value = false;
                    }
                    messageBufferInterrupt[LegacyRxFifoInterruptWarning].Value = false;
                    messageBufferInterrupt[LegacyRxFifoInterruptOverflow].Value = false;
                    ClearLegacyRxFifo(clearFramesAvailable: true);
                })
                .WithFlag(30, out freezeEnable, name: "Freeze Enable (MCR.FRZ)")
                .WithFlag(31, valueProviderCallback: _ => Disable || awaitingStateRequest == State.Disable, writeCallback: (_, value) =>
                {
                    if(value != Disable || awaitingStateRequest == State.Disable)
                    {
                        SetState(value ? State.Disable : State.Normal);
                    }
                }, name: "Module Disable (MCR.MDIS)")
                .WithWriteCallback((_, __) =>
                {
                    if(moduleState is (State.Normal or State.Freeze) && awaitingStateRequest is not (State.Disable or State.Doze))
                    {
                        SetState(State.Normal);
                    }
                })
            ;

            Registers.Control1.Define(this, softResettable: false)
                .WithValueField(0, 3, name: "Propagation Segment (CTRL1.PROPSEG)")
                .WithFlag(3, out listenOnlyEnabled, changeCallback: (previous, _) =>
                {
                    if(!Freeze) listenOnlyEnabled.Value = previous;
                }, name: "Listen-Only Mode (CTRL1.LOM)")
                .WithFlag(4, out lowestBufferTransmittedFirst, name: "Lowest Buffer Transmitted First (CTRL1.LBUF)")
                .WithFlag(5, out timerSyncEnabled, name: "Timer Sync (CTRL1.TSYN)", changeCallback: (previous, _) =>
                {
                    if(!Freeze) timerSyncEnabled.Value = previous;
                })
                .WithFlag(6, out busOffRecoveryDisabled,
                    changeCallback: (_, __) => OnRecoveryPolicyChanged(), name: "Bus Off Recovery (CTRL1.BOFFREC)")
                .WithFlag(7, name: "CAN Bit Sampling (CTRL1.SMP)")
                .WithReservedBits(8, 2)
                .WithValueField(10, 2, out warningMasks,
                    changeCallback: (previous, _) =>
                    {
                        if(!warningEnable.Value)
                        {
                            warningMasks.Value = previous;
                        }
                        UpdateErrorInterrupts();
                    }, name: "Warning Interrupt Masks (CTRL1.RWRNMSK, CTRL1.TWRNMSK)")
                .WithFlag(12, out loopbackEnabled, changeCallback: (previous, _) =>
                {
                    if(!Freeze) loopbackEnabled.Value = previous;
                }, name: "Loopback Mode (CTRL1.LPB)")
                .WithFlag(13, out peripheralClockSelect, name: "Protocol Engine Clock Source (CTRL1.CLKSRC)",
                    changeCallback: (previous, _) =>
                    {
                        if(!Disable)
                        {
                            peripheralClockSelect.Value = previous;
                        }
                    })
                .WithFlag(14, out errorInterruptMask,
                    changeCallback: (_, __) => UpdateErrorInterrupts(), name: "Error Interrupt Mask (CTRL1.ERRMSK)")
                .WithFlag(15, out busOffMask,
                    changeCallback: (_, __) => UpdateErrorInterrupts(), name: "Bus Off Interrupt Mask (CTRL1.BOFFMSK)")
                .WithValueField(16, 3, name: "Phase Segment 2 (CTRL1.PSEG2)")
                .WithValueField(19, 3, name: "Phase Segment 1 (CTRL1.PSEG1)")
                .WithValueField(22, 2, name: "Resync Jump Width (CTRL1.RJW)")
                .WithValueField(24, 8, name: "Prescaler Division Factor (CTRL1.PRESDIV)")
                .WithChangeCallback((_, __) => UpdateCounterClock())
            ;

            Registers.FreeRunningTimer.Define(this)
                .WithValueField(0, 16, valueProviderCallback: _ =>
                {
                    UnlockReceiveMailbox();
                    return CaptureFrameTimestamp();
                }, writeCallback: (_, value) =>
                {
                    AdvanceFrameCounter();
                    // A simultaneous TSYN reset wins over the CPU write.
                    if(lastTimerSyncAt != timerUpdatedAt)
                    {
                        timerCount = (ushort)value;
                    }
                }, name: "Timer Value (TIMER.TIMER)")
                .WithReservedBits(16, 16)
            ;

            Registers.RxMessageBuffersGlobalMask.Define(this, softResettable: false)
                .WithValueField(0, 32, out rxMessageBuffersGlobalMask, name: "Global Mask for RX Message Buffers (RXMGMASK.MG)",
                    changeCallback: GetFreezeModeOnlyWritableChangeCallback(() => rxMessageBuffersGlobalMask, "RXMGMASK"))
            ;

            Registers.Receive14Mask.Define(this, softResettable: false)
                .WithValueField(0, 32, out rxMessageBuffer14Mask, name: "RX Buffer 14 Mask Bits (RX14MASK.RX14M)",
                    changeCallback: GetFreezeModeOnlyWritableChangeCallback(() => rxMessageBuffer14Mask, "RX14MASK"))
            ;

            Registers.Receive15Mask.Define(this, softResettable: false)
                .WithValueField(0, 32, out rxMessageBuffer15Mask, name: "RX Buffer 15 Mask Bits (RX15MASK.RX15M)",
                    changeCallback: GetFreezeModeOnlyWritableChangeCallback(() => rxMessageBuffer15Mask, "RX15MASK"))
            ;

            Registers.ErrorCounter.Define(this)
                .WithValueField(0, 8, out transmitErrorCounter, name: "Transmit Error Counter (ECR.TXERRCNT)",
                    changeCallback: GetFreezeModeOnlyWritableChangeCallback(() => transmitErrorCounter, "ECR.TXERRCNT"))
                .WithValueField(8, 8, out receiveErrorCounter, name: "Receive Error Counter (ECR.RXERRCNT)",
                    changeCallback: GetFreezeModeOnlyWritableChangeCallback(() => receiveErrorCounter, "ECR.RXERRCNT"))
                .WithValueField(16, 8, out fastTransmitErrorCounter, name: "Transmit Error Counter for Fast Bits (ECR.TXERRCNT_FAST)",
                    changeCallback: (previous, value) =>
                    {
                        if(!Freeze || value != 0)
                        {
                            fastTransmitErrorCounter.Value = previous;
                        }
                    })
                .WithValueField(24, 8, out fastReceiveErrorCounter, name: "Receive Error Counter for Fast Bits (ECR.RXERRCNT_FAST)",
                    changeCallback: (previous, value) =>
                    {
                        if(!Freeze || value != 0)
                        {
                            fastReceiveErrorCounter.Value = previous;
                        }
                    })
            ;

            Registers.ErrorAndStatus1.Define(this)
                .WithFlag(0, valueProviderCallback: _ => selfWakeUpEnable.Value && selfWakeUpPending,
                    writeCallback: (_, value) =>
                    {
                        if(value && selfWakeUpEnable.Value)
                        {
                            selfWakeUpPending = false;
                            UpdateWakeUpIRQ();
                        }
                    }, name: "Wake-Up Interrupt Flag (ESR1.WAKINT)")
                .WithFlag(1, out errorInterrupt, FieldMode.Read | FieldMode.WriteOneToClear,
                    changeCallback: (_, __) => UpdateErrorInterrupts(), name: "Error Interrupt Flag (ESR1.ERRINT)")
                .WithFlag(2, out busOffInterrupt,
                    FieldMode.Read | FieldMode.WriteOneToClear, changeCallback: (_, __) => UpdateErrorInterrupts(),
                    name: "Bus Off Interrupt Flag (ESR1.BOFFINT)")
                .WithFlag(3, FieldMode.Read, valueProviderCallback: _ => BusSynchronized && IsReceiving, name: "FlexCAN in Reception Flag (ESR1.RX)")
                .WithValueField(4, 2, mode: FieldMode.Read,
                    valueProviderCallback: _ => TransmissionBusOff ? 2u : ((faultConfinementBeforeUpdate ?? ConfiguredErrorPassive) ? 1u : 0u),
                    name: "Fault Confinement State (ESR1.FLTCONF)")
                .WithFlag(6, FieldMode.Read, valueProviderCallback: _ => BusSynchronized && IsTransmitting, name: "FlexCAN In Transmission (ESR1.TX)")
                .WithFlag(7, FieldMode.Read, valueProviderCallback: _ => BusSynchronized && IsBusIdle, name: "Idle (ESR1.IDLE)")
                .WithFlag(8, FieldMode.Read,
                    valueProviderCallback: _ => moduleState == State.Freeze ? frozenReceiveWarning : receiveErrorCounter.Value >= ErrorWarningThreshold,
                    name: "RX Error Warning Flag (ESR1.RXWRN)")
                .WithFlag(9, FieldMode.Read,
                    valueProviderCallback: _ => moduleState == State.Freeze ? frozenTransmitWarning : VisibleTransmitErrorCount >= ErrorWarningThreshold,
                    name: "TX Error Warning Flag (ESR1.TXWRN)")
                .WithFlag(10, out stuffingError, FieldMode.ReadToClear, name: "Stuffing Error Flag (ESR1.STFERR)")
                .WithFlag(11, out formError, FieldMode.ReadToClear, name: "Form Error Flag (ESR1.FRMERR)")
                .WithFlag(12, out crcError, FieldMode.ReadToClear, name: "Cyclic Redundancy Check Error Flag (ESR1.CRCERR)")
                .WithFlag(13, out acknowledgementError, FieldMode.ReadToClear,
                    name: "Acknowledge Error Flag (ESR1.ACKERR)")
                .WithFlag(14, out dominantBitError, FieldMode.ReadToClear,
                    name: "Bit0 Error Flag (ESR1.BIT0ERR)")
                .WithFlag(15, out recessiveBitError, FieldMode.ReadToClear,
                    name: "Bit1 Error Flag (ESR1.BIT1ERR)")
                .WithFlag(16, out receiveWarningInterrupt, FieldMode.Read | FieldMode.WriteOneToClear,
                    changeCallback: (_, __) => UpdateErrorInterrupts(), name: "RX Warning Interrupt Flag (ESR1.RWRNINT)")
                .WithFlag(17, out transmitWarningInterrupt, FieldMode.Read | FieldMode.WriteOneToClear,
                    changeCallback: (_, __) => UpdateErrorInterrupts(), name: "TX Warning Interrupt Flag (ESR1.TWRNINT)")
                .WithFlag(18, FieldMode.Read, valueProviderCallback: _ => BusSynchronized, name: "CAN Synchronization Status Flag (ESR1.SYNCH)")
                .WithFlag(19, out busOffDoneInterrupt,
                    FieldMode.Read | FieldMode.WriteOneToClear, changeCallback: (_, __) => UpdateErrorInterrupts(),
                    name: "Bus Off Done Interrupt Flag (ESR1.BOFFDONEINT)")
                .WithFlag(20, out fastErrorInterrupt, FieldMode.Read | FieldMode.WriteOneToClear,
                    changeCallback: (_, __) => UpdateErrorInterrupts(), name: "Fast Error Interrupt Flag (ESR1.ERRINT_FAST)")
                .WithFlag(21, out errorOverrun, FieldMode.Read | FieldMode.WriteOneToClear, name: "Error Overrun Flag (ESR1.ERROVR)")
                .WithReservedBits(22, 4)
                .WithFlag(26, out fastStuffingError, FieldMode.ReadToClear, name: "Fast Stuffing Error Flag (ESR1.STFERR_FAST)")
                .WithFlag(27, out fastFormError, FieldMode.ReadToClear, name: "Fast Form Error Flag (ESR1.FRMERR_FAST)")
                .WithFlag(28, out fastCRCError, FieldMode.ReadToClear, name: "Fast Cyclic Redundancy Check Error Flag (ESR1.CRCERR_FAST)")
                .WithReservedBits(29, 1)
                .WithFlag(30, out fastDominantBitError, FieldMode.ReadToClear, name: "Fast Bit0 Error Flag (ESR1.BIT0ERR_FAST)")
                .WithFlag(31, out fastRecessiveBitError, FieldMode.ReadToClear, name: "Fast Bit1 Error Flag (ESR1.BIT1ERR_FAST)")
            ;

            var interruptMask1 = Registers.InterruptMasks1.Define(this)
                .WithFlag(0, out messageBufferInterruptEnable[0], name: "Buffer MB0 Mask (IMASK1.BUF0M)")
                .WithFlag(1, out messageBufferInterruptEnable[1], name: "Buffer MB1 Mask (IMASK1.BUF1M)")
                .WithFlag(2, out messageBufferInterruptEnable[2], name: "Buffer MB2 Mask (IMASK1.BUF2M)")
                .WithFlag(3, out messageBufferInterruptEnable[3], name: "Buffer MB3 Mask (IMASK1.BUF3M)")
                .WithFlag(4, out messageBufferInterruptEnable[4], name: "Buffer MB4 Mask (IMASK1.BUF4M)")
                .WithFlag(5, out messageBufferInterruptEnable[5], name: "Buffer MB5 Mask (IMASK1.BUF5M)")
                .WithFlag(6, out messageBufferInterruptEnable[6], name: "Buffer MB6 Mask (IMASK1.BUF6M)")
                .WithFlag(7, out messageBufferInterruptEnable[7], name: "Buffer MB7 Mask (IMASK1.BUF7M)")
            ;

            var interruptFlag1 = Registers.InterruptFlags1.Define(this)
                .WithFlag(0, out messageBufferInterrupt[0], FieldMode.WriteOneToClear | FieldMode.Read,
                    name: "Buffer MB0 Interrupt or Clear Legacy FIFO bit (IFLAG1.BUF0I)", writeCallback: (_, value) =>
                    {
                        if(value && legacyFifoEnable.Value && Freeze)
                        {
                            ClearLegacyRxFifo(clearFramesAvailable: LegacyFifoUsesDMA);
                        }
                    })
                .WithFlag(1, out messageBufferInterrupt[1], FieldMode.WriteOneToClear | FieldMode.Read, name: "Buffer MB1 Interrupt (IFLAG1.BUF1M)")
                .WithFlag(2, out messageBufferInterrupt[2], FieldMode.WriteOneToClear | FieldMode.Read, name: "Buffer MB2 Interrupt (IFLAG1.BUF2M)")
                .WithFlag(3, out messageBufferInterrupt[3], FieldMode.WriteOneToClear | FieldMode.Read, name: "Buffer MB3 Interrupt (IFLAG1.BUF3M)")
                .WithFlag(4, out messageBufferInterrupt[4], FieldMode.WriteOneToClear | FieldMode.Read, name: "Buffer MB4 Interrupt (IFLAG1.BUF4M)")
                .WithFlag(5, out messageBufferInterrupt[5], FieldMode.WriteOneToClear | FieldMode.Read,
                    name: "Buffer MB5 Interrupt or Frames available in Legacy RX FIFO (IFLAG1.BUF5I)", writeCallback: (_, value) =>
                    {
                        if(value && legacyFifoEnable.Value && !LegacyFifoUsesDMA)
                        {
                            ConsumeLegacyRxFifo();
                        }
                    })
                .WithFlag(6, out messageBufferInterrupt[6], FieldMode.WriteOneToClear | FieldMode.Read, name: "Buffer MB6 Interrupt or Legacy RX FIFO Warning (IFLAG1.BUF6I)")
                .WithFlag(7, out messageBufferInterrupt[7], FieldMode.WriteOneToClear | FieldMode.Read, name: "Buffer MB7 Interrupt or Legacy RX FIFO Overflow (IFLAG1.BUF7I)")
            ;

            var interruptMask2 = Registers.InterruptMasks2.Define(this);
            var interruptFlag2 = Registers.InterruptFlags2.Define(this);

            RegisterMessageBufferInterruptFlags(interruptFlag1, interruptMask1, 8, 8, 24);
            RegisterMessageBufferInterruptFlags(interruptFlag2, interruptMask2, 32);

            Registers.Control2.Define32(this, Control2ResetValue, false)
                .WithReservedBits(0, 6)
                .WithEnumField(6, 2, out timestampCapturePoint, name: "CTRL2.TSTAMPCAP",
                    changeCallback: (previous, _) => { if(!Freeze) timestampCapturePoint.Value = previous; })
                .WithValueField(8, 2, out mailboxTimestampBase, name: "CTRL2.MBTSBASE",
                    changeCallback: GetFreezeModeOnlyWritableChangeCallback(() => mailboxTimestampBase, "CTRL2.MBTSBASE"))
                .WithReservedBits(10, 1)
                .WithFlag(11, out integrationEdgeFilterDisabled, name: "Edge Filter Disable (CTRL2.EDFLTDIS)")
                .WithFlag(12, out isoCanFDEnabled, name: "ISO CAN FD Enable (CTRL2.ISOCANFDEN)",
                    changeCallback: (previous, _) =>
                    {
                        if(!Freeze)
                        {
                            isoCanFDEnabled.Value = previous;
                        }
                    })
                .WithFlag(13, out bitTimingExpansion, name: "Bit Timing Expansion Enable (CTRL2.BTE)",
                    changeCallback: (previous, _) =>
                    {
                        if(!Freeze)
                        {
                            bitTimingExpansion.Value = previous;
                        }
                        UpdateCounterClock();
                    })
                .WithFlag(14, out protocolExceptionEnabled, name: "Protocol Exception Enable (CTRL2.PREXCEN)")
                .WithFlag(15, out externalTimerSource, name: "Timer Source (CTRL2.TIMER_SRC)", changeCallback: (previous, _) =>
                {
                    if(!Freeze)
                    {
                        externalTimerSource.Value = previous;
                    }
                    UpdateCounterClock();
                })
                .WithFlag(16, out entireArbitrationFieldComparison, name: "Entire Arbitration Field Comparison (CTRL2.EACEN)",
                    changeCallback: (previous, _) =>
                    {
                        if(!Freeze) entireArbitrationFieldComparison.Value = previous;
                    })
                .WithFlag(17, out remoteRequestStoring, name: "Remote Request Storing (CTRL2.RRS)",
                    changeCallback: GetFreezeModeOnlyWritableChangeCallback(() => remoteRequestStoring, "CTRL2.RRS"))
                .WithFlag(18, out messageBuffersReceptionPriority, name: "Message Buffers Reception Priority (CTRL2.MRP)",
                    changeCallback: (previous, _) =>
                    {
                        if(!Freeze) messageBuffersReceptionPriority.Value = previous;
                    })
                .WithValueField(19, 5, out transmissionArbitrationStartDelay, name: "Transmission Arbitration Start Delay (CTRL2.TASD)",
                    changeCallback: (previous, _) =>
                    {
                        if(!Freeze) transmissionArbitrationStartDelay.Value = previous;
                    })
                .WithValueField(24, 4, out numberOfLegacyRxFifoFilters, name: "Number of Legacy Receive FIFO Filters (CTRL2.RFFN)",
                    changeCallback: GetFreezeModeOnlyWritableChangeCallback(() => numberOfLegacyRxFifoFilters, "CTRL2.RFFN"))
                .WithFlag(28, out writeMemoryInFreeze, name: "Write Access to Memory in Freeze Mode (CTRL2.WRMFRZ)",
                    changeCallback: GetFreezeModeOnlyWritableChangeCallback(() => writeMemoryInFreeze, "CTRL2.WRMFRZ"))
                .WithFlag(29, out errorConfigWriteEnable, name: "Error Correction Configuration Register Write Enable (CTRL2.ECRWRE)",
                    changeCallback: (_, enabled) =>
                    {
                        if(enabled)
                        {
                            memoryErrorControl.Value |= ErrorConfigLock;
                        }
                    })
                .WithFlag(30, out busOffDoneMask,
                    changeCallback: (_, __) => UpdateErrorInterrupts(), name: "Bus Off Done Interrupt Mask (CTRL2.BOFFDONEMSK)")
                .WithFlag(31, out fastErrorInterruptMask, changeCallback: (_, __) => UpdateErrorInterrupts(),
                    name: "Error Interrupt Mask for Errors Detected in the Data Phase of Fast CAN FD Frames (CTRL2.ERRMSK_FAST)")
            ;

            Registers.ErrorAndStatus2.Define(this)
                .WithReservedBits(0, 13)
                .WithFlag(13, FieldMode.Read, valueProviderCallback: _ => (transmitPriorityStatus & InactiveMailboxFound) != 0, name: "ESR2.IMB")
                .WithFlag(14, FieldMode.Read, valueProviderCallback: _ => (transmitPriorityStatus & PriorityStatusValid) != 0, name: "ESR2.VPS")
                .WithReservedBits(15, 1)
                .WithValueField(16, 7, FieldMode.Read, valueProviderCallback: _ => transmitPriorityStatus >> 16, name: "ESR2.LPTM")
                .WithReservedBits(23, 9)
            ;

            Registers.CyclicRedundancyCheck.Define(this)
                .WithValueField(0, 15, FieldMode.Read, name: "TXCRC",
                    valueProviderCallback: _ => lastTransmitCRC & 0x7FFF)
                .WithReservedBits(15, 1)
                .WithValueField(16, 7, FieldMode.Read, name: "MBCRC",
                    valueProviderCallback: _ => transmittedCRCMailbox.Value)
                .WithReservedBits(23, 9)
            ;

            Registers.LegacyRxFifoGlobalMask.Define(this, softResettable: false)
                .WithValueField(0, 32, out legacyRxFifoGlobalMask, name: "Legacy RX FIFO Global Mask Bits (RXFGMASK.FGM)",
                    changeCallback: GetFreezeModeOnlyWritableChangeCallback(() => legacyRxFifoGlobalMask, "RXFGMASK"))
            ;

            Registers.LegacyRxFifoInformation.Define(this)
                .WithValueField(0, 9, name: "Identifier Acceptance Filter Hit Indicator (RXFIR.IDHIT)",
                    valueProviderCallback: _ => legacyRxFifo.Count > 0 ? (ulong)legacyRxFifo.Peek().FilterIndex : 0)
                .WithReservedBits(9, 23)
            ;

            Registers.CanBitTiming.Define(this, softResettable: false)
                // NOTE: Zephyr requires this for initialization
                .WithValueField(0, 5, name: "Extended Phase Segment 2 (CBT.EPSEG2)")
                .WithValueField(5, 5, name: "Extended Phase Segment 1 (CBT.EPSEG1)")
                .WithValueField(10, 6, name: "Extended Propagation Segment (CBT.EPROPSEG)")
                .WithValueField(16, 5, name: "Extended Resync Jump Width (CBT.ERJW)")
                .WithValueField(21, 10, name: "Extended Prescaler Division Factor (CBT.EPRESDIV)")
                .WithFlag(31, out extendedTimingEnabled, name: "Bit Timing Format Enable (CBT.BTF)")
                .WithChangeCallback((_, __) => UpdateCounterClock())
            ;

            if(numberOfMessageBuffers > 64)
            {
                var interruptMask3 = Registers.InterruptMasks3.Define(this);
                var interruptFlag3 = Registers.InterruptFlags3.Define(this);
                RegisterMessageBufferInterruptFlags(interruptFlag3, interruptMask3, 64);
            }

            Registers.ReceiveIndividualMask.Define32Many(this, numberOfMessageBuffers, (register, index) =>
            {
                register
                    .WithValueField(0, 32, name: $"Individual Mask Bits (RXIMR{index}.MI)",
                        valueProviderCallback: _ => Freeze ? individualMaskBits[index] : 0,
                        writeCallback: (_, value) =>
                        {
                            if(Freeze)
                            {
                                individualMaskBits[index] = (uint)value;
                            }
                        })
                ;
            });

            DefineMemoryErrorRegisters();
            DefineReceiveInitializationRAM();
            DefineSerialMessageBuffers();

            Registers.EnhancedCanBitTimingPrescalers.Define32Many(this, (uint)expandedTiming.Length, (register, index) =>
                register.WithValueField(0, 32, valueProviderCallback: _ => bitTimingExpansion.Value ? expandedTiming[index] : 0,
                    writeCallback: (_, value) =>
                    {
                        if(Freeze && bitTimingExpansion.Value)
                        {
                            expandedTiming[index] = (uint)value & ExpandedTimingMasks[index];
                        }
                    }));

            Registers.EnhancedTransceiverDelayCompensation.Define(this, 1u << 16)
                .WithValueField(0, 8, out enhancedDelayValue, name: "Enhanced Transceiver Delay Compensation Value (ETDC.ETDCVAL)")
                .WithReservedBits(8, 7)
                .WithFlag(15, FieldMode.Read | FieldMode.WriteOneToClear, name: "Transceiver Delay Compensation Fail (ETDC.ETDCFAIL)")
                .WithValueField(16, 7, out enhancedDelayOffset, name: "Enhanced Transceiver Delay Compensation Offset (ETDC.ETDCOFF)")
                .WithReservedBits(23, 7)
                .WithFlag(30, out enhancedDelayMeasurementDisabled, name: "Transceiver Delay Measurement Disable (ETDC.TDMDIS)")
                .WithFlag(31, out enhancedDelayEnabled, name: "Transceiver Delay Compensation Enable (ETDC.ETDCEN)")
            ;

            Registers.CanFdControl.Define(this, softResettable: false)
                .WithValueField(0, 6, out legacyDelayValue, FieldMode.Read, name: "Transceiver Delay Compensation Value (FDCTRL.TDCVAL)")
                .WithReservedBits(6, 2)
                .WithValueField(8, 5, out legacyDelayOffset, name: "Transceiver Delay Compensation Offset (FDCTRL.TDCOFF)")
                .WithReservedBits(13, 1)
                .WithFlag(14, FieldMode.Read | FieldMode.WriteOneToClear, name: "Transceiver Delay Compensation Fail (FDCTRL.TDCFAIL)")
                .WithFlag(15, out legacyDelayEnabled, name: "Transceiver Delay Compensation Enable (FDCTRL.TDCEN)")
                .WithEnumField(16, 2, out messageBufferSize[0], name: "Message Buffer Data Size for Region 0 (FDCTRL.MBDSR0)",
                    changeCallback: GetFreezeModeOnlyWritableChangeCallback(() => messageBufferSize[0], "FDCTRL.MBDSR0"))
                .WithReservedBits(18, 1)
                .WithEnumField(19, 2, out messageBufferSize[1], name: "Message Buffer Data Size for Region 1 (FDCTRL.MBDSR1)",
                    changeCallback: GetFreezeModeOnlyWritableChangeCallback(() => messageBufferSize[1], "FDCTRL.MBDSR1"))
                .WithReservedBits(21, 1)
                .WithEnumField(22, 2, out messageBufferSize[2], name: "Message Buffer Data Size for Region 2 (FDCTRL.MBDSR2)",
                    valueProviderCallback: _ => numberOfMessageBuffers <= 64 ? 0 : messageBufferSize[2].Value,
                    changeCallback: (previousValue, value) =>
                    {
                        if(numberOfMessageBuffers <= 64)
                        {
                            this.Log(LogLevel.Warning, "This peripheral configuration doesn't allow to modify FDCTRL.MBDSR2 field, ignoring");
                            return;
                        }
                        GetFreezeModeOnlyWritableChangeCallback(() => messageBufferSize[2], "FDCTRL.MBDSR2")(previousValue, value);
                    })
                .WithReservedBits(24, 7)
                .WithFlag(31, out fdBitRateSwitchEnabled, name: "Bit Rate Switch Enable (FDCTRL.FDRATE)")
            ;

            Registers.CanFdBitTiming.Define(this, softResettable: false)
                .WithValueField(0, 3, name: "Fast Phase Segment 2 (FDCBT.FPSEG2)")
                .WithReservedBits(3, 2)
                .WithValueField(5, 3, name: "Fast Phase Segment 1 (FDCBT.FPSEG1)")
                .WithReservedBits(8, 2)
                .WithValueField(10, 5, name: "Fast Propagation Segment (FDCBT.FPROPSEG)")
                .WithReservedBits(15, 1)
                .WithValueField(16, 3, name: "Fast Resync Jump Width (FDCBT.FRJW)")
                .WithReservedBits(19, 1)
                .WithValueField(20, 10, name: "Fast Prescaler Division Factor (FDCBT.FPRESDIV)")
                .WithReservedBits(30, 2)
            ;

            Registers.CanFdCrc.Define(this)
                .WithValueField(0, 21, FieldMode.Read, name: "FD_TXCRC",
                    valueProviderCallback: _ => lastTransmitCRC)
                .WithReservedBits(21, 3)
                .WithValueField(24, 7, out transmittedCRCMailbox, name: "FD_MBCRC")
                .WithReservedBits(31, 1)
            ;

            DefineEnhancedFifo();

            DefineHighResolutionTimestamps();

        }

        private IEnumerable<ulong> MessageBufferOffsetsIterator =>
            MessageBufferOffsetsIteratorForRegion(0)
                .Concat(MessageBufferOffsetsIteratorForRegion(1))
                .Concat(MessageBufferOffsetsIteratorForRegion(2));

        private uint Control2ResetValue => numberOfMessageBuffers > 64 ? 0x00600000U : 0x00800000U;

        // The legacy FIFO area includes the output, internal storage and filter table.
        private int FirstApplicationMailbox => legacyFifoEnable.Value ? 8 + 2 * (int)numberOfLegacyRxFifoFilters.Value : 0;

        private int LastApplicationMailbox => (int)Math.Min(lastMessageBufferIndex.Value, numberOfMessageBuffers - 1);

        private bool Freeze => moduleState == State.Freeze && !Stop;

        private bool Disable => moduleState == State.Disable;

        private bool Doze => moduleState == State.Doze;

        private bool Stop => GlobalStopAcknowledged && !Disable;
        private bool LowPower => Disable || Doze || Stop;

        protected bool ListenOnly => Ready && listenOnlyEnabled.Value;

        private bool Normal => moduleState == State.Normal && !Stop;

        protected enum ReceiveError
        {
            CRC,
            Form,
            Stuff,
        }

        private const uint ErrorWarningThreshold = 96;
        private const uint ReceiveWarningMask = 1u << 0, TransmitWarningMask = 1u << 1;
        private const uint WarningMaskBits = 3u << 10, WarningFlagBits = 3u << 16;
        private const uint ErrorPassiveThreshold = 128;
        private const uint BusOffThreshold = 256;
        private const uint MessageBufferCodeMask = 0xfu << 24;
        private IValueRegisterField transmitErrorCounter, receiveErrorCounter, warningMasks;
        private IValueRegisterField fastTransmitErrorCounter, fastReceiveErrorCounter;
        private bool frozenTransmitWarning, frozenReceiveWarning;
        private IFlagRegisterField acknowledgementError, recessiveBitError, dominantBitError, errorOverrun, errorInterrupt, errorInterruptMask;
        private IFlagRegisterField crcError, formError, stuffingError;
        private IFlagRegisterField fastCRCError, fastFormError, fastStuffingError;
        private IFlagRegisterField fastRecessiveBitError, fastDominantBitError, fastErrorInterrupt, fastErrorInterruptMask;
        private IFlagRegisterField transmitWarningInterrupt, receiveWarningInterrupt, warningEnable;
        private IFlagRegisterField busOffInterrupt, busOffMask, busOffDoneInterrupt, busOffDoneMask, busOffRecoveryDisabled;
        private IFlagRegisterField integrationEdgeFilterDisabled, protocolExceptionEnabled;

        private bool Ready => Normal;
        private bool BusSynchronized => ProtocolPrescalerRunning && !TransmissionBusOff && !BusIntegrationPending;
        private bool ConfiguredErrorPassive => TransmissionErrorPassive || listenOnlyEnabled.Value;

        private uint VisibleTransmitErrorCount => TransmissionBusOff ? BusRecoveryProgress : (uint)transmitErrorCounter.Value;

        private IValueRegisterField lastMessageBufferIndex;
        private IEnumRegisterField<LegacyFilterFormat> legacyFilterFormat;
        private IFlagRegisterField selfReceptionDisable;
        private IFlagRegisterField loopbackEnabled, listenOnlyEnabled;
        private IFlagRegisterField abortEnable;
        private IFlagRegisterField legacyFifoEnable;
        private IFlagRegisterField fdOperationEnabled;
        private IFlagRegisterField receiveDMAEnable;
        private IFlagRegisterField peripheralClockSelect, externalTimerSource, bitTimingExpansion, extendedTimingEnabled;
        private IFlagRegisterField timerSyncEnabled;
        private IFlagRegisterField isoCanFDEnabled, fdBitRateSwitchEnabled;
        private IFlagRegisterField entireArbitrationFieldComparison, remoteRequestStoring;
        private IFlagRegisterField writeMemoryInFreeze;
        private IFlagRegisterField freezeEnable;
        private IFlagRegisterField selfWakeUpEnable, wakeUpInterruptMask, wakeUpFromFilteredInput;
        private IFlagRegisterField halt;
        private IValueRegisterField transmissionArbitrationStartDelay;
        private IValueRegisterField numberOfLegacyRxFifoFilters;
        private IFlagRegisterField individualMaskingAndQueue;
        private IValueRegisterField legacyRxFifoGlobalMask;
        private IFlagRegisterField messageBuffersReceptionPriority;
        private IFlagRegisterField lowestBufferTransmittedFirst, localPriorityEnabled;
        private IValueRegisterField rxMessageBuffersGlobalMask;
        private IValueRegisterField rxMessageBuffer14Mask;
        private IValueRegisterField rxMessageBuffer15Mask;
        private bool selfWakeUpPending;
        private ulong? activeTransmit;
        private (ulong Offset, int Index)? lockedReceiveMailbox;
        private (ulong Offset, int Index, SerialReception Serial, bool Timed)? pendingReception;
        private ulong? matchedWireMailbox;
        private MailboxMoveIn? mailboxMoveIn;
        private ulong mailboxMoveInClockDivider = 1;
        private State? awaitingStateRequest = null;

        private State moduleState = State.Freeze;

        // classic CAN rx -> legacy fifo or message buffer
        // CAN FD rx -> message buffer or enhanced fifo
        private readonly IFlagRegisterField[] messageBufferInterruptEnable;
        private readonly IFlagRegisterField[] messageBufferInterrupt;
        private readonly uint[] individualMaskBits;
        private readonly bool[] servicedReceiveMailboxes;
        private readonly IEnumRegisterField<MessageBufferSize>[] messageBufferSize;

        private readonly uint numberOfMessageBuffers;
        private readonly uint enhancedRxFifoSize;
        private readonly uint baudRate;
        private readonly Range messageBufferRange;

        private readonly ArrayMemory messageBuffers;
        private readonly Queue<LegacyRxFifoStructure> legacyRxFifo;
        private readonly List<ulong> transmitFrames;
        private readonly YuntuCycleTimer softResetTimer;
        private ulong softResetClockDivider = 1, faultConfinementClockDivider = 1;
        private readonly YuntuCycleTimer faultConfinementTimer;
        private readonly YuntuCycleTimer mailboxMoveInTimer;
        private SoftResetPhase softResetPhase;
        private bool? faultConfinementBeforeUpdate;
        private IValueRegisterField transmittedCRCMailbox;
        private uint lastTransmitCRC;
        private uint transmitPriorityStatus;
        private uint transmitGeneration;
        private ushort timerCount;
        private ulong timerUpdatedAt, timerFrequency, timerPeriod, timerPhase;
        private ulong timerClockDivider = 1;
        private ulong? lastTimerSyncAt;
        private (int Bits, ulong BitDuration)[] timerRuns;
        private ulong timerRunScale;
        private int timerRun, timerBitsRemaining;

        private const int NumberOfLegacyMessageBuffers = 38;
        private const int MessageBufferRegionsCount = 3;
        private const int MessageBufferRegionSize = 0x200;
        private const int LegacyRxFifoSize = 6;
        private const int LegacyRxFifoReservedMailboxes = 6;
        private const int LegacyRxFifoBufferSize = 16;
        private const int LegacyRxFifoFiltersOffset = LegacyRxFifoReservedMailboxes * LegacyRxFifoBufferSize;
        private const int LegacyRxFifoFilterSize = 4;
        private const int LegacyRxFifoLastWordOffset = 0xC;
        private const uint ClassicTimingMask = 0xffff0007;
        private const uint LastMessageBufferMask = 0x7f;
        private const uint WakeSourceMask = 1u << 19, SelfWakeEnableMask = 1u << 22;
        private const uint SupervisorModeMask = 1u << 23;
        private const uint TripleSamplingMask = 1u << 7;
        private const uint EdgeFilterDisableMask = 1u << 11, ProtocolExceptionEnableMask = 1u << 14;
        private const uint SoftResetMask = 1u << 25;
        private const uint FlexibleDataRateEnableMask = 1u << 11, LegacyRxFifoEnableMask = 1u << 29;
        private const uint LocalPriorityEnableMask = 1u << 13, LowestBufferFirstMask = 1u << 4;
        private const uint InactiveMailboxFound = 1u << 13, PriorityStatusValid = 1u << 14;
        private const uint ExtendedTimingMask = 0x7fffffff;
        private const uint LegacyDelayConfigurationMask = 0x00009f00, LegacyDelayFailMask = 1u << 14;
        private const uint EnhancedDelayConfigurationMask = 0x807f0000, EnhancedDelayFailMask = 1u << 15;
        private IValueRegisterField enhancedDelayOffset, enhancedDelayValue, legacyDelayOffset, legacyDelayValue;
        private IFlagRegisterField enhancedDelayEnabled, enhancedDelayMeasurementDisabled, legacyDelayEnabled;
        private static readonly uint[] ExpandedTimingMasks = { 0x03ff03ff, 0x1fc7f0ff, 0x03c0f01f };
        private readonly uint[] expandedTiming = new uint[ExpandedTimingMasks.Length];
        private const uint LegacyFifoInterrupts = (1u << LegacyRxFifoInterruptFramesAvailable)
            | (1u << LegacyRxFifoInterruptWarning) | (1u << LegacyRxFifoInterruptOverflow);

        private const int LegacyRxFifoInterruptFramesAvailable = 5;
        private const int LegacyRxFifoInterruptWarning = 6;
        private const int LegacyRxFifoInterruptOverflow = 7;

        private enum SoftResetPhase
        {
            Idle,
            Protocol,
            Acknowledge
        }

        enum State
        {
            Normal,
            Freeze,
            Doze,
            Disable = 4 // Preserve the state value stored by existing Renode snapshots.
        }

        public enum Registers
        {
            ModuleConfiguration = 0x0, // (MCR) D890_000Fh
            Control1 = 0x4, // (CTRL1) 0000_0000h
            FreeRunningTimer = 0x8, // (TIMER) 0000_0000h
            RxMessageBuffersGlobalMask = 0x10, // (RXMGMASK) RW
            Receive14Mask = 0x14, // (RX14MASK) RW
            Receive15Mask = 0x18, // (RX15MASK) RW
            ErrorCounter = 0x1C, // (ECR) 0000_0000h
            ErrorAndStatus1 = 0x20, // (ESR1) 0000_0000h
            InterruptMasks2 = 0x24, // (IMASK2) RW 0000_0000h
            InterruptMasks1 = 0x28, // (IMASK1) RW 0000_0000h
            InterruptFlags2 = 0x2C, // (IFLAG2) 0000_0000h
            InterruptFlags1 = 0x30, // (IFLAG1) 0000_0000h
            Control2 = 0x34, // (CTRL2) 32
            ErrorAndStatus2 = 0x38, // (ESR2) 0000_0000h
            CyclicRedundancyCheck = 0x44, // (CRCR) 0000_0000h
            LegacyRxFifoGlobalMask = 0x48, // (RXFGMASK) RW
            LegacyRxFifoInformation = 0x4C, // (RXFIR) 32
            CanBitTiming = 0x50, // (CBT) RW 0000_0000h
            InterruptMasks3 = 0x6C, // (IMASK3) RW 0000_0000h
            InterruptFlags3 = 0x74, // (IFLAG3) 0000_0000h
            MessageBuffer = 0x80, // - 0x67F 96 128-bit message buffers
            ReceiveIndividualMask = 0x880, // - 0x9FC (RXIMR0 - RXIMR95) RW
            LegacyFifoFilterHitRAM = 0xA80, // RXFIR_0 through RXFIR_5
            ReceiveGlobalMaskRAM = 0xAA0,
            LegacyFifoGlobalMaskRAM = 0xAA4,
            Receive14MaskRAM = 0xAA8,
            Receive15MaskRAM = 0xAAC,
            ClassicSerialBufferRAM = 0xAB0,
            MemoryErrorControl = 0xAE0, // (MECR) 800C_0080h
            ErrorInjectionAddress = 0xAE4, // (ERRIAR) 0000_0000h
            ErrorInjectionDataPattern = 0xAE8, // (ERRIDPR) RW 0000_0000h
            ErrorInjectionParityPattern = 0xAEC, // (ERRIPPR) 0000_0000h
            ErrorReportAddress = 0xAF0, // (RERRAR) 0000_0000h
            ErrorReportData = 0xAF4, // (RERRDR) RO 0000_0000h
            ErrorReportSyndrome = 0xAF8, // (RERRSYNR) 0000_0000h
            ErrorStatus = 0xAFC, // (ERRSR) 0000_0000h
            NetworkingControl1 = 0xB00, // CTRL1_PN
            NetworkingControl2 = 0xB04, // CTRL2_PN
            NetworkingWakeMatch = 0xB08, // WU_MTC
            NetworkingFilters = 0xB0C, // FLT_ID1 through PL2_PLMASK_HI
            NetworkingWakeBuffers = 0xB40, // WMB0 through WMB3
            EnhancedCanBitTimingPrescalers = 0xBF0, // (EPRS) 0000_0000h
            EnhancedNominalCanBitTiming = 0xBF4, // (ENCBT) 0000_0000h
            EnhancedDataPhaseCanBitTiming = 0xBF8, // (EDCBT) 0000_0000h
            EnhancedTransceiverDelayCompensation = 0xBFC, // (ETDC) 0000_0000h
            CanFdControl = 0xC00, // (FDCTRL) 0000_0000h
            CanFdBitTiming = 0xC04, // (FDCBT) 0000_0000h
            CanFdCrc = 0xC08, // (FDCRC) 0000_0000h
            EnhancedRxFifoControl = 0xC0C, // (ERFCR) 0000_0000h
            EnhancedRxFifoInterruptEnable = 0xC10, // (ERFIER) 0000_0000h
            EnhancedRxFifoStatus = 0xC14, // (ERFSR) 0000_0000h
            ReceiveSerialTimestampRAM = 0xC20,
            HighResolutionTimestamp = 0xC30, // - 0xDAC (HR_TIME_STAMP0 - HR_TIME_STAMP95) RW
            FlexibleSerialBufferRAM = 0xF28,
            EnhancedRxFifo = 0x2000,
            EnhancedRxFifoFilterElement = 0x3000 // - 0x31FC (ERFFEL0 - ERFFEL127) RW
        }
    }
}

namespace Antmicro.Renode.Peripherals.CAN
{
    public partial class IPKFlexCAN
    {
        protected static uint GetFrameDLC(CANMessageFrame frame)
            => frame is ClassicFrameWithRawDLC classic ? classic.DLC : PacketLengthToDataLengthCode((uint)frame.Data.Length);

        protected sealed class ClassicFrameWithRawDLC : CANMessageFrame
        {
            public ClassicFrameWithRawDLC(uint id, byte[] data, bool extended, bool remote, byte dlc)
                : base(id, data, extendedFormat: extended, remoteFrame: remote)
            {
                DLC = dlc;
            }

            public byte DLC { get; }
        }

        protected static uint PacketLengthToDataLengthCode(uint length)
        {
            if(CANDataLengthCode.TryFromPayloadLength((int)length, out var dataLengthCode))
            {
                return dataLengthCode;
            }

            Logger.Log(LogLevel.Error, "{0} is invalid data length for CAN message", length);
            return 0;
        }

        protected static uint DataLengthCodeToPacketLength(uint dataLengthCode)
        {
            return CANDataLengthCode.TryToPayloadLength((int)dataLengthCode, out var packetLength)
                ? (uint)packetLength
                : dataLengthCode;
        }

        private struct MessageBufferMatcher
        {
            public MessageBufferMatcher(ulong mask)
            {
                RawMask = mask;
            }

            public bool IsMatching(CANMessageFrame frame, MessageBufferStructure messageBuffer, bool compareArbitrationField)
            {
                if(compareArbitrationField && MatchRTR && !frame.FDFormat && frame.RemoteFrame != messageBuffer.RemoteTransmissionRequest)
                {
                    return false;
                }

                if((!compareArbitrationField || MatchIDE) && frame.ExtendedFormat != messageBuffer.IdExtendedBit)
                {
                    return false;
                }

                var comparedMask = Mask & (frame.ExtendedFormat ? 0x1fffffffu : 0x1ffc0000u);
                return (frame.ExtendedId & comparedMask) == (messageBuffer.ExtendedId & comparedMask);
            }

            public ulong RawMask { get; }

            public ulong Mask => RawMask & AddressMask;

            public bool MatchRTR => (RawMask & MatchRTRMask) > 0;

            public bool MatchIDE => (RawMask & MatchIDEMask) > 0;

            private const ulong AddressMask = 0x3FFFFFFF;
            private const ulong MatchRTRMask = 0x80000000;
            private const ulong MatchIDEMask = 0x40000000;
        }

        private readonly record struct MailboxMoveIn(ulong Offset, int Index, MessageBufferStructure Header, byte[] Data, uint? Timestamp);

        [LeastSignificantByteFirst]
        private struct MessageBufferStructure
        {
            public static MessageBufferStructure FetchMetadata(IMultibyteWritePeripheral buffer, ulong offset, ulong dataXor = 0)
            {
                var data = buffer.ReadBytes((long)offset, (int)MetaSize);
                if(dataXor != 0)
                {
                    BinaryPrimitives.WriteUInt64LittleEndian(data, BinaryPrimitives.ReadUInt64LittleEndian(data) ^ dataXor);
                }
                var structure = Packet.Decode<MessageBufferStructure>(data);
                return structure;
            }

            public override string ToString()
            {
                return PrettyString;
            }

            public CANMessageFrame ToCANMessageFrame()
            {
                var payload = Data.ToArray();
                if(!ExtendedDataLength && DataLength > 8)
                {
                    var id = IdExtendedBit ? (StandardId << 18) | ExtensionId : StandardId;
                    return new ClassicFrameWithRawDLC(id, payload, IdExtendedBit, RemoteTransmissionRequest, DataLength);
                }
                var frame = new CANMessageFrame(StandardId, ExtensionId, payload, IdExtendedBit, RemoteTransmissionRequest, ExtendedDataLength, BitRateSwitch);
                return ExtendedDataLength && ErrorStateIndicator ? new ErrorPassiveFDFrame(frame, frame.BitRateSwitch) : frame;
            }

            public int StoreReceivedFrame(IMultibyteWritePeripheral buffer, ulong offset, CANMessageFrame frame, int capacity)
            {
                StandardId = frame.StandardIdPart;
                ExtensionId = frame.ExtendedFormat ? frame.ExtendedId & 0x3ffff : 0;
                IdExtendedBit = SubstituteRemoteRequest = frame.ExtendedFormat;
                RemoteTransmissionRequest = frame.RemoteFrame;
                ExtendedDataLength = frame.FDFormat;
                BitRateSwitch = frame.BitRateSwitch;
                ErrorStateIndicator = frame is ErrorPassiveFDFrame;
                DataLength = (byte)GetFrameDLC(frame);
                MessageBufferCode = (byte)RxMessageBufferCode.Full;

                StoreMetadata(buffer, offset);
                if(frame.RemoteFrame)
                {
                    return 0;
                }
                var length = Math.Min(frame.Data.Length, capacity);
                var payload = new byte[(length + 3) & ~3];
                for(var i = 0; i < length; i++)
                {
                    payload[i ^ 3] = frame.Data[i];
                }
                buffer.WriteBytes((long)offset + MetaSize, payload, 0, payload.Length);
                return payload.Length;
            }

            public void StoreTransmitSerialBuffer(IMultibyteWritePeripheral buffer, int capacity)
            {
                StoreMetadata(buffer, 0);
                if(!RemoteTransmissionRequest)
                {
                    buffer.WriteBytes(MetaSize, data, 0, Math.Min(data.Length, capacity));
                }
            }

            public void StoreMetadata(IMultibyteWritePeripheral buffer, ulong offset)
            {
                var bytes = Packet.Encode<MessageBufferStructure>(this);
                buffer.WriteBytes((long)offset, bytes, 0, (int)MetaSize);
            }

            public Span<byte> FetchData(IMultibyteWritePeripheral buffer, ulong offset, int capacity)
            {
                var length = (int)(PacketDataLength + 3) & ~3; // Data is stored in doublewords.
                var available = Math.Min(length, capacity);
                data = buffer.ReadBytes((long)offset + MetaSize, available);
                if(available < length)
                {
                    // Fill the remaining CAN FD payload when the DLC exceeds the mailbox size.
                    Array.Resize(ref data, length);
                    data.AsSpan(available).Fill(0xcc);
                }
                return data.AsSpan(0, available);
            }

            public void Finalize(IMultibyteWritePeripheral buffer, ulong offset)
            {
                switch(TxMessageCode)
                {
                case TxCode.Data:
                    MessageBufferCode = (byte)TxMessageBufferCode.Inactive;
                    break;
                case TxCode.Remote:
                    MessageBufferCode = (byte)RxMessageBufferCode.Empty;
                    break;
                case TxCode.TAnswer:
                    MessageBufferCode = (byte)RxMessageBufferCode.RAnswer;
                    break;
                default:
                    throw new UnreachableException();
                }
                StoreMetadata(buffer, offset);
            }

            public string PrettyString => $@"{nameof(MessageBufferStructure)} {{
    {nameof(Timestamp)}: 0x{Timestamp:X},
    {nameof(DataLength)}: {DataLength},
    {nameof(RemoteTransmissionRequest)}: {RemoteTransmissionRequest},
    {nameof(IdExtendedBit)}: {IdExtendedBit},
    {nameof(SubstituteRemoteRequest)}: {SubstituteRemoteRequest},
    {nameof(MessageBufferCode)}: {TxMessageCode?.ToString() ?? RxMessageCode.ToString()} (0x{MessageBufferCode:X}),
    {nameof(ErrorStateIndicator)}: {ErrorStateIndicator},
    {nameof(BitRateSwitch)}: {BitRateSwitch},
    {nameof(ExtendedDataLength)}: {ExtendedDataLength},
    {nameof(ExtensionId)}: {ExtensionId},
    {nameof(StandardId)}: {StandardId},
    {nameof(LocalPriority)}: {LocalPriority},
    {nameof(data)}: {DataString}
}}";

            public string DataString => data != null ? Misc.PrettyPrintCollectionHex(data) : "<data not fetched>";

            public RxCode? RxMessageCode
            {
                get
                {
                    if((MessageBufferCode & 0b1) != 0)
                    {
                        return RxCode.Busy;
                    }
                    switch((RxMessageBufferCode)MessageBufferCode)
                    {
                    case RxMessageBufferCode.Inactive:
                        return RxCode.Inactive;
                    case RxMessageBufferCode.Empty:
                        return RxCode.Empty;
                    case RxMessageBufferCode.Full:
                        return RxCode.Full;
                    case RxMessageBufferCode.Overrun:
                        return RxCode.Overrun;
                    case RxMessageBufferCode.RAnswer:
                        return RxCode.RAnswer;
                    default:
                        return null;
                    }
                }
            }

            public TxCode? TxMessageCode
            {
                get
                {
                    switch((TxMessageBufferCode)MessageBufferCode)
                    {
                    case TxMessageBufferCode.Inactive:
                        return TxCode.Inactive;
                    case TxMessageBufferCode.Abort:
                        return TxCode.Abort;
                    case TxMessageBufferCode.Data: // or TxMessageBufferCode.Remote
                        return RemoteTransmissionRequest ? TxCode.Remote : TxCode.Data;
                    case TxMessageBufferCode.TAnswer:
                        return TxCode.TAnswer;
                    default:
                        return null;
                    }
                }
            }

            public static bool IsTransmitCode(uint control) => IsActiveTransmitCode((TxMessageBufferCode)((control & MessageBufferCodeMask) >> 24));

            public bool ReadyForTransmission => IsActiveTransmitCode((TxMessageBufferCode)MessageBufferCode);

            private static bool IsActiveTransmitCode(TxMessageBufferCode code) => code is TxMessageBufferCode.Data or TxMessageBufferCode.TAnswer;

            public static bool IsReceiveCode(byte code) =>
                (RxMessageBufferCode)code == RxMessageBufferCode.Empty ||
                (RxMessageBufferCode)code == RxMessageBufferCode.Full ||
                (RxMessageBufferCode)code == RxMessageBufferCode.Overrun;

            public uint ExtendedId => StandardId << StandardIdOffset | ExtensionId;

            public uint Id => IdExtendedBit ? ExtendedId : StandardId;

            public uint PacketDataLength => ExtendedDataLength ? DataLengthCodeToPacketLength(DataLength) : Math.Min(DataLength, (byte)8);

            public uint Size => MetaSize + PacketDataLength;

            public uint Priority => LocalPriority;

            // Payload is stored in big-endian double words.
            public IEnumerable<byte> Data => data.Chunk(4).SelectMany(chunk => chunk.Reverse()).Take((int)PacketDataLength);

#pragma warning disable 649
            [PacketField, Offset(doubleWords: 0, bits:  0), Width(bits: 16)] // TIMESTAMP
            public ushort Timestamp; // Free-Running Counter Timestamp
            [PacketField, Offset(doubleWords: 0, bits: 16), Width(bits:  4)] // DLC
            public byte DataLength; // Length of Data in Bytes
            [PacketField, Offset(doubleWords: 0, bits: 20), Width(bits:  1)] // RTR
            public bool RemoteTransmissionRequest;
            [PacketField, Offset(doubleWords: 0, bits: 21), Width(bits:  1)] // IDE
            public bool IdExtendedBit;
            [PacketField, Offset(doubleWords: 0, bits: 22), Width(bits:  1)] // SRR
            public bool SubstituteRemoteRequest;
            // bit 23 of 1st double word is reserved
            [PacketField, Offset(doubleWords: 0, bits: 24), Width(bits:  4)] // CODE
            public byte MessageBufferCode;
            // bit 28 of 1st double word is reserved
            [PacketField, Offset(doubleWords: 0, bits: 29), Width(bits:  1)] // ESI
            public bool ErrorStateIndicator;
            [PacketField, Offset(doubleWords: 0, bits: 30), Width(bits:  1)] // BRS
            public bool BitRateSwitch;
            [PacketField, Offset(doubleWords: 0, bits: 31), Width(bits:  1)] // EDL
            public bool ExtendedDataLength;
            [PacketField, Offset(doubleWords: 1, bits:  0), Width(bits: 18)] // ID (extended)
            public uint ExtensionId;
            [PacketField, Offset(doubleWords: 1, bits: 18), Width(bits: 11)] // ID (standard/extended)
            public uint StandardId;
            [PacketField, Offset(doubleWords: 1, bits: 29), Width(bits:  3)] // PRIO
            public byte LocalPriority;
#pragma warning restore 649
            private byte[] data;

            public const uint MetaSize = 0x8;
            public const byte StandardIdOffset = 18;
        }

        [LeastSignificantByteFirst]
        private struct LegacyRxFifoStructure
        {
            public static LegacyRxFifoStructure FromSerialReception(MessageBufferStructure header, byte[] payload, int filterIndex)
            {
                Array.Resize(ref payload, PayloadCapacity);
                return new LegacyRxFifoStructure
                {
                    Timestamp = header.Timestamp,
                    RemoteFrame = header.RemoteTransmissionRequest,
                    ExtendedFrame = header.IdExtendedBit,
                    SubstituteRemoteRequest = header.SubstituteRemoteRequest,
                    FilterIndex = (ushort)filterIndex,
                    ExtendedId = header.ExtensionId,
                    StandardId = header.StandardId,
                    DataLength = header.DataLength,
                    Data = payload,
                };
            }

            public void CommitToMemory(IMultibyteWritePeripheral buffer, uint offset)
            {
                var dataToBeWritten = Packet.Encode<LegacyRxFifoStructure>(this);
                buffer.WriteBytes((long)offset, dataToBeWritten, 0, (int)MetaSize);
                buffer.WriteBytes((long)offset + MetaSize, Data, 0, (int)Data.Length);
            }

            public override string ToString()
            {
                return PrettyString;
            }

            public string PrettyString => $@"{nameof(LegacyRxFifoStructure)} {{
    {nameof(Timestamp)}: 0x{Timestamp:X},
    {nameof(DataLength)}: {DataLength},
    {nameof(RemoteFrame)}: {RemoteFrame},
    {nameof(ExtendedFrame)}: {ExtendedFrame},
    {nameof(SubstituteRemoteRequest)}: {SubstituteRemoteRequest},
    {nameof(FilterIndex)}: {FilterIndex},
    {nameof(ExtendedId)}: {ExtendedId},
    {nameof(StandardId)}: {StandardId},
    {nameof(Data)}: {Misc.PrettyPrintCollectionHex(Data)}
}}";

#pragma warning disable 649
            [PacketField, Offset(doubleWords: 0, bits:  0), Width(bits: 16)] // TIMESTAMP
            public ushort Timestamp; // Free-Running Counter Timestamp
            [PacketField, Offset(doubleWords: 0, bits: 16), Width(bits:  4)] // DLC
            public byte DataLength; // Length of Data in Bytes
            [PacketField, Offset(doubleWords: 0, bits: 20), Width(bits:  1)] // RTR
            public bool RemoteFrame;
            [PacketField, Offset(doubleWords: 0, bits: 21), Width(bits:  1)] // IDE
            public bool ExtendedFrame;
            [PacketField, Offset(doubleWords: 0, bits: 22), Width(bits:  1)] // SRR
            public bool SubstituteRemoteRequest;
            [PacketField, Offset(doubleWords: 0, bits: 23), Width(bits:  9)] // IDHIT
            public ushort FilterIndex;
            [PacketField, Offset(doubleWords: 1, bits:  0), Width(bits: 18)] // ID (extended)
            public uint ExtendedId;
            [PacketField, Offset(doubleWords: 1, bits: 18), Width(bits: 11)] // ID (standard/extended)
            public uint StandardId;
            // bits 29:31 of 2nd double word are reserved
            [PacketField, Offset(doubleWords: 2), Width(bytes: PayloadCapacity)] // Data bytes
            public byte[] Data;
            // double words from 4th to 23th are reserved
            // There is a table of ID filters with 128 double words elements starting at 24th
#pragma warning restore 649

            public const uint MetaSize = 0x8;
            public const int PayloadCapacity = 8;
        }

        private enum MessageBufferSize
        {
            _8bytes,
            _16bytes,
            _32bytes,
            _64bytes
        }

        private enum TxCode
        {
            Inactive,
            Abort,
            Data,
            Remote,
            TAnswer,
        }

        private enum RxCode
        {
            Inactive,
            Empty,
            Full,
            Overrun,
            RAnswer,
            Busy,
        }

        private enum LegacyFilterFormat
        {
            A = 0b00, // One full ID (standard and extended) per ID filter table element
            B = 0b01, // Two full standard IDs or two partial 14-bit (standard and extended) IDs per ID filter table element
            C = 0b10, // Four partial 8-bit standard IDs per ID filter table element
            D = 0b11, // All frames rejected
        }

        private enum RxMessageBufferCode : byte
        {
            Inactive = 0b0000,
            Empty    = 0b0100,
            Full     = 0b0010,
            Overrun  = 0b0110,
            RAnswer  = 0b1010,
            Busy     = 0b0001, // 0bxxx1
        }

        private enum TxMessageBufferCode : byte
        {
            Inactive = 0b1000,
            Abort    = 0b1001,
            Data     = 0b1100, // RTR = 0
            Remote   = 0b1100, // RTR = 1
            TAnswer  = 0b1110,
        }
    }
}
