using Antmicro.Renode.Core;

namespace Antmicro.Renode.Peripherals.I2C
{
    public sealed partial class YuntuI2C
    {
        // A peer exchanges timed bytes and address/STOP events. Generic II2CPeripheral attachments use bulk transfers.
        public YuntuI2C TargetPeer { get; set; }
        public GPIO SlaveIRQ { get; } = new GPIO();
        public GPIO TargetTrigger { get; } = new GPIO();

        private uint ReadTargetRegister(long offset)
        {
            switch(offset)
            {
            case SlaveControl: return targetControl;
            case SlaveClock: return targetTiming;
            case SlaveFilter: return targetFilter;
            case SlaveStatus: return SlaveStatusValue;
            case SlaveInterrupts: return targetInterrupts;
            case SlaveData:
                if(targetAddressValid && (targetControl & TargetAddressInData) != 0)
                {
                    return ConsumeTargetAddress() & 0xff;
                }
                var data = targetRxBuffer.HasValue ? targetRxBuffer.Value : Empty;
                targetRxBuffer = null;
                RefreshTarget();
                return data;
            case SlaveAck: return targetNack ? 1u : 0;
            case SlaveAddresses: return targetAddresses;
            case SlaveReceivedAddress: return ConsumeTargetAddress();
            default: return 0;
            }
        }

        private bool WriteTargetRegister(long offset, uint value)
        {
            var dmaBecameReady = false;
            switch(offset)
            {
            case SlaveControl:
                var previousRequests = TargetDMARequests(SlaveStatusValue);
                var nextControl = value & TargetControlMask;
                if(TargetEnabled && (nextControl & TargetEnable) != 0)
                {
                    // The target filter cannot be changed while SEN remains set.
                    nextControl = (nextControl & ~TargetFilterEnable) | (targetControl & TargetFilterEnable);
                }
                targetControl = nextControl;
                if(targetHighSpeed && !TargetHighSpeedEnabled)
                {
                    targetHighSpeed = false;
                    // Seed the new mode from the pins without delivering edges from the old mode.
                    externalLines = (externalLines & ~highSpeedLinesPending) | (rawExternalLines & highSpeedLinesPending);
                    CancelHighSpeedLineFilter();
                }
                if((targetControl & TargetAckStall) != 0)
                {
                    targetControl |= TargetAddressStall | TargetRxStall;
                }
                if((value & TargetTxReset) != 0)
                {
                    targetTxBuffer = null;
                }
                if((value & TargetRxReset) != 0)
                {
                    targetRxBuffer = null;
                }
                if(!TargetEnabled)
                {
                    targetController?.ReleasePeerReceiveData();
                    targetSelected = targetAddressValid = targetAckRequested = targetReadEnded = false;
                    targetObservedStart = false;
                    targetMatch = 0;
                    TargetTrigger.Unset();
                    ResetPinTarget();
                }
                // RefreshTarget can service the new DMA request and clear RXIF or TXIF immediately.
                dmaBecameReady = (TargetDMARequests(SlaveStatusValue) & ~previousRequests) != 0;
                break;
            case SlaveClock:
                targetTiming = value & 0x3f0f;
                break;
            case SlaveFilter when !TargetEnabled:
                targetFilter = value & 0x0f0f0000;
                break;
            case SlaveStatus:
                targetFlags &= ~(value & TargetClearableFlags);
                break;
            case SlaveInterrupts:
                targetInterrupts = value & TargetInterruptMask;
                break;
            case SlaveData:
                targetTxBuffer = (byte)value;
                break;
            case SlaveAck:
                targetNack = (value & 1) != 0;
                targetAckRequested = false;
                break;
            case SlaveAddresses:
                targetAddresses = value & 0x07ff07ff;
                break;
            default:
                return false;
            }
            RefreshTarget();
            return dmaBecameReady;
        }

        private uint TargetDMARequests(uint status)
        {
            if(!TargetEnabled)
            {
                return 0;
            }
            var rx = (targetControl & RxDmaEnable) != 0 ? RxReady : 0;
            var tx = (targetControl & TxDmaEnable) != 0 ? TxReady : 0;
            return status & (rx | tx);
        }

        private bool WillMatchTargetAddress(byte addressByte)
            => TargetEnabled && (addressByte & 0xf8) != 0xf0 && MatchTargetAddress(addressByte) != 0;

        private void RequestTargetAck()
        {
            targetAckRequested = ManualAcknowledgement;
            UpdateSignals();
        }

        private void ObserveTargetStart(YuntuI2C controller)
        {
            ResetPinTarget();
            if(targetController != controller)
            {
                targetHighSpeed = false;
            }
            else if(targetSelected)
            {
                targetFlags |= RepeatStart;
                TargetTrigger.Set();
            }
            targetController = controller;
            targetBusBusy = true;
            targetObservedStart = TargetEnabled;
            if(!MasterOutputOnly && pendingStep == Step.BusIdle)
            {
                CancelStep();
            }
            UpdateSignals();
        }

        private bool AcceptTargetAddress(ushort addressByte, bool tenBit = false)
        {
            if(!TargetEnabled)
            {
                return false;
            }
            var matchFlags = tenBit ? MatchTargetAddressRange(addressByte >> 1, addressByte >> 1, true)
                : MatchTargetAddress(addressByte);
            if(matchFlags == 0)
            {
                return false;
            }
            targetSelected = true;
            targetReadEnded = false;
            targetReading = (addressByte & 1) != 0;
            if(targetAddressValid)
            {
                targetFlags |= TargetOperationError;
            }
            else
            {
                lastTargetAddress = addressByte;
                targetMatch = matchFlags;
                targetAddressValid = true;
            }
            UpdateSignals();
            return !targetNack;
        }

        private uint MatchTargetAddress(ushort addressByte)
        {
            var address = addressByte >> 1;
            var reading = (addressByte & 1) != 0;
            if(address == 0)
            {
                // A set direction bit encodes the reserved START byte.
                return !reading && (targetControl & TargetGeneralCallEnable) != 0 ? TargetGeneralCall : 0;
            }
            if(address == 0x0c && reading && (targetControl & TargetAlertEnable) != 0)
            {
                return TargetAlert;
            }
            return MatchTargetAddressRange(address, address, false);
        }

        private uint MatchTargetAddressRange(int first, int last, bool tenBit)
        {
            var mask = tenBit ? TenBitAddressMask : SevenBitAddressMask;
            var addressA = (int)(targetAddresses >> 1) & mask;
            var addressB = (int)(targetAddresses >> 17) & mask;
            var mode = (targetControl >> 16) & 7;
            if(mode >= 6)
            {
                return tenBit == (mode == 7) && addressA <= addressB && last >= addressA && first <= addressB
                    ? TargetMatchedB : 0;
            }
            var slotAUsesTenBits = (mode & 1) != 0;
            var slotBUsesTenBits = mode == 3 || mode == 4;
            return (tenBit == slotAUsesTenBits && addressA >= first && addressA <= last ? TargetMatchedA : 0)
                | (mode >= 2 && tenBit == slotBUsesTenBits && addressB >= first && addressB <= last ? TargetMatchedB : 0);
        }

        private bool WillMatchTenBitTargetAddress(int first, int last)
            => TargetEnabled && MatchTargetAddressRange(first, last, true) != 0;

        private uint ConsumeTargetAddress()
        {
            var address = (uint)lastTargetAddress | (targetAddressValid ? 1u << 15 : 0);
            targetAddressValid = false;
            targetMatch = 0;
            RefreshTarget();
            return address;
        }

        private bool ReceiveTargetByte(byte data)
        {
            if(targetRxBuffer.HasValue)
            {
                targetFlags |= TargetOperationError;
            }
            else
            {
                targetRxBuffer = data;
            }
            UpdateSignals();
            return !targetNack;
        }

        private byte SendTargetByte()
        {
            var data = targetTxBuffer ?? byte.MaxValue;
            if(!targetTxBuffer.HasValue)
            {
                targetFlags |= TargetOperationError;
            }
            targetTxBuffer = null;
            return data;
        }

        private bool SampleControllerAck(bool acknowledged)
        {
            targetReadEnded = !acknowledged && (targetControl & TargetIgnoreNack) == 0;
            UpdateSignals();
            return !targetReadEnded;
        }

        private void MarkTargetArbitrationLost()
        {
            targetFlags |= ArbitrationLost;
            // STOP and repeated START still refer to the last matched address.
            targetReadEnded = true;
        }

        private void FinishTargetTransfer(bool stop)
        {
            CompleteTargetTransfer(stop);
            if(stop && !MasterOutputOnly)
            {
                QualifyIdleBus();
            }
            UpdateMaster();
        }

        private void CompleteTargetTransfer(bool stop)
        {
            if(stop && targetSelected)
            {
                targetFlags |= StopFlag;
                TargetTrigger.Set();
            }
            targetController = null;
            targetSelected = targetBusBusy = targetAckRequested = targetHighSpeed = targetReadEnded = false;
            targetObservedStart = false;
        }

        private void ResetTarget()
        {
            var controller = targetController;
            targetController = null;
            targetControl = targetTiming = targetFilter = targetInterrupts = targetAddresses = targetFlags = targetMatch = 0;
            targetSelected = targetBusBusy = targetReading = targetAddressValid = targetNack = targetAckRequested = false;
            targetHighSpeed = targetReadEnded = targetObservedStart = false;
            lastTargetAddress = 0;
            targetRxBuffer = targetTxBuffer = null;
            TargetTrigger.Unset();
            ResetPinTarget();
            if(controller != null && controller != this)
            {
                controller.ReleasePeerReceiveData();
                controller.UpdateMaster();
            }
        }

        private void RefreshTarget()
        {
            var receiveBoundary = pinTargetPhase == PinTargetPhase.Receive && pinBitCount == 0;
            if(TargetPadClockLow || ((pinTargetPhase == PinTargetPhase.Ack || receiveBoundary) && (externalLines & ClockLine) != 0))
            {
                UpdatePinTargetWait();
            }
            else if(pinTargetTiming != PinTargetTiming.Ready && !PinTargetTimingEnabled)
            {
                ApplyPinTargetDrive();
            }
            UpdateSignals();
            targetController?.UpdateMaster();
        }

        private bool TargetEnabled => (targetControl & TargetEnable) != 0;
        private bool TargetHighSpeedEnabled => TargetEnabled && (targetControl & TargetHighSpeedEnable) != 0;
        private bool ManualAcknowledgement => (targetControl & TargetAckStall) != 0;
        private bool AcknowledgementStalled => targetAckRequested && ManualAcknowledgement;
        private bool AddressStalled => targetAddressValid && (targetControl & TargetAddressStall) != 0;
        private bool ReceiveStalled => targetRxBuffer.HasValue && (targetControl & TargetRxStall) != 0;
        private bool TransmitStalled => !targetTxBuffer.HasValue && (targetControl & TargetTxStall) != 0;
        private bool TargetDataActive => targetSelected && !targetReadEnded && targetController?.startInProgress != true;
        private uint SlaveStatusValue => targetFlags | targetMatch
            | (TargetEnabled && BusIsBusy ? BusBusy : 0) | (TargetDataActive ? MasterActive : 0)
            | (targetAddressValid ? TargetAddressValid : 0)
            | (targetAckRequested ? TargetAckRequested : 0)
            | (targetRxBuffer.HasValue ? RxReady : 0)
            | (!targetTxBuffer.HasValue && ((targetControl & TargetTransmitWhenIdle) != 0 || (TargetDataActive && targetReading))
                ? TxReady : 0);

        private const int SlaveControl = 0x100, SlaveClock = 0x104, SlaveFilter = 0x108, SlaveStatus = 0x10c;
        private const int SlaveInterrupts = 0x110, SlaveData = 0x114, SlaveAck = 0x118, SlaveAddresses = 0x11c, SlaveReceivedAddress = 0x120;
        private const uint TargetControlMask = 0x7c5f8cf5, TargetInterruptMask = 0x3ebf;
        private const uint TargetAckRequested = 1u << 2, TargetAddressValid = 1u << 3, RepeatStart = 1u << 5;
        private const uint TargetMatchedA = 1u << 9, TargetMatchedB = 1u << 10, TargetGeneralCall = 1u << 11;
        private const uint TargetAlert = 1u << 12, TargetOperationError = 1u << 13;
        private const uint TargetClearableFlags = TargetOperationError | ArbitrationLost | RepeatStart | StopFlag;
        private const uint TargetEnable = 1u << 0, TargetFilterEnable = 1u << 2;
        private const uint TargetAddressStall = 1u << 4, TargetAckStall = 1u << 5, TargetRxStall = 1u << 6, TargetTxStall = 1u << 7;
        private const uint TargetGeneralCallEnable = 1u << 10, TargetAlertEnable = 1u << 11;
        private const uint TargetRxReset = 1u << 12, TargetTxReset = 1u << 13;
        private const uint TargetIgnoreNack = 1u << 15;
        private const uint TargetTransmitWhenIdle = 1u << 19, TargetAddressInData = 1u << 20;
        private const uint TargetHighSpeedEnable = 1u << 22;

        private YuntuI2C targetController;
        private uint targetControl, targetTiming, targetFilter, targetInterrupts, targetAddresses, targetFlags, targetMatch;
        private bool targetSelected, targetBusBusy, targetReading, targetAddressValid, targetNack, targetAckRequested, targetHighSpeed;
        private bool targetReadEnded, targetObservedStart;
        private ushort lastTargetAddress;
        private byte? targetRxBuffer, targetTxBuffer;
    }
}
