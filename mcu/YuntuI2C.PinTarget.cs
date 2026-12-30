using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.Timers;

namespace Antmicro.Renode.Peripherals.I2C
{
    public sealed partial class YuntuI2C
    {
        internal event Action TargetPadDriveChanged;
        internal bool TargetPadClockLow { get; private set; }
        internal bool TargetPadDataLow { get; private set; }

        // An unfiltered target can run from the external SCL while the IPC gate is enabled.
        private bool PinTargetListening => TargetEnabled && targetController == null && !active && !startInProgress
            && !clocks.IsPowerDown && clocks.ClockEnabled(clockIndex)
            && (!PinTargetTimingEnabled || clocks.FunctionalClockRatio(clockIndex).Frequency != 0);
        private bool PinTargetTimingEnabled => (targetControl & TargetFilterEnable) != 0 && !targetHighSpeed;

        private void ObservePinTargetCondition(bool start)
        {
            if(!PinTargetListening)
            {
                return;
            }
            if(start)
            {
                pinTargetGeneration++;
                if(pinTargetPhase != PinTargetPhase.Idle && targetSelected)
                {
                    targetFlags |= RepeatStart;
                    TargetTrigger.Set();
                }
                targetSelected = targetAckRequested = false;
                pinHighSpeedCodePending = pinTenBitAddressPending = false;
                SetPinPayloadPhase(pinHasHighSpeedCode && !targetHighSpeed ? PinTargetPhase.Ignore : PinTargetPhase.Address);
            }
            else if(pinTargetPhase != PinTargetPhase.Idle)
            {
                ResetPinTarget();
                CompleteTargetTransfer(stop: true);
            }
        }

        private void ObservePinTargetClock(bool high, ulong sourceOffset = 0)
        {
            if(!PinTargetListening || TargetPadClockLow)
            {
                return;
            }
            if(high)
            {
                SamplePinTargetBit();
                return;
            }

            if(PinTargetTimingEnabled && pinTargetPhase is PinTargetPhase.AckSetup or PinTargetPhase.AfterAck
                or PinTargetPhase.Transmit or PinTargetPhase.ReleaseTransmit)
            {
                // The edge has already paid FILTSCL + 1 cycles when the input filter is active.
                var synchronizerCycles = (targetFilter & (0xfu << 24)) != 0 ? 2u : 3u;
                SchedulePinTargetTiming(PinTargetTiming.DataValid, (targetTiming >> 8) + synchronizerCycles, sourceOffset);
            }

            switch(pinTargetPhase)
            {
            case PinTargetPhase.Address when pinBitCount == 0:
                TargetTrigger.Unset();
                break;
            case PinTargetPhase.AckSetup:
                pinTargetPhase = PinTargetPhase.Ack;
                UpdatePinTargetWait();
                break;
            case PinTargetPhase.AfterAck:
                if(pinHighSpeedCodePending)
                {
                    // The controller code and its NACK both use the standard/fast-mode filters.
                    pinHighSpeedCodePending = false;
                    pinHasHighSpeedCode = true;
                    targetHighSpeed = TargetHighSpeedEnabled;
                }
                SetPinPayloadPhase(pinNextPhase);
                break;
            case PinTargetPhase.Transmit:
                UpdatePinTargetWait();
                break;
            case PinTargetPhase.ReleaseTransmit:
                pinTargetPhase = PinTargetPhase.ControllerAck;
                DrivePinTarget(false, false);
                break;
            }
        }

        private void SamplePinTargetBit()
        {
            var dataLow = (externalLines & DataLine) != 0;
            switch(pinTargetPhase)
            {
            case PinTargetPhase.Address:
            case PinTargetPhase.AddressLow:
            case PinTargetPhase.Receive:
                pinByte = (byte)((pinByte << 1) | (dataLow ? 0 : 1));
                if(++pinBitCount == DataBits)
                {
                    var completedPhase = pinTargetPhase;
                    pinTargetPhase = PinTargetPhase.AckSetup;
                    pinNextPhase = PinTargetPhase.Ignore;
                    if(completedPhase == PinTargetPhase.Receive)
                    {
                        ReceiveTargetByte(pinByte);
                        pinNextPhase = PinTargetPhase.Receive;
                        RequestPinTargetAck();
                    }
                    else if(completedPhase == PinTargetPhase.AddressLow)
                    {
                        var address = pinAddressPrefix | pinByte;
                        if(WillMatchTenBitTargetAddress(address, address))
                        {
                            pinTenBitAddressPending = true;
                            MatchPinAddress((ushort)(address << 1), tenBit: true);
                        }
                    }
                    else
                    {
                        DecodePinAddress();
                    }
                }
                break;
            case PinTargetPhase.Ack:
                pinHighSpeedCodePending &= !dataLow;
                var wasDataActive = TargetDataActive;
                if(!TargetPadDataLow)
                {
                    if(pinTenBitAddressPending || (pinNextPhase == PinTargetPhase.TransmitLoad && pinTenBitAddress >= 0))
                    {
                        pinTenBitAddress = -1;
                        targetReadEnded = true;
                    }
                    if(dataLow && pinNextPhase != PinTargetPhase.Ignore)
                    {
                        LosePinTargetArbitration();
                        break;
                    }
                    if(targetSelected && pinNextPhase != PinTargetPhase.Ignore)
                    {
                        targetReadEnded = true;
                    }
                    pinNextPhase = PinTargetPhase.Ignore;
                }
                else if(pinTenBitAddressPending)
                {
                    pinTenBitAddress = pinAddressPrefix | pinByte;
                }
                pinTenBitAddressPending = false;
                pinTargetPhase = PinTargetPhase.AfterAck;
                if(wasDataActive && targetReadEnded)
                {
                    UpdateSignals();
                }
                break;
            case PinTargetPhase.Transmit:
                if(dataLow && !TargetPadDataLow)
                {
                    LosePinTargetArbitration();
                }
                else if(++pinBitCount == DataBits)
                {
                    pinTargetPhase = PinTargetPhase.ReleaseTransmit;
                }
                break;
            case PinTargetPhase.ControllerAck:
                pinNextPhase = SampleControllerAck(dataLow) ? PinTargetPhase.TransmitLoad : PinTargetPhase.Ignore;
                pinTargetPhase = PinTargetPhase.AfterAck;
                break;
            }
        }

        private void LosePinTargetArbitration()
        {
            MarkTargetArbitrationLost();
            pinTenBitAddressPending = false;
            CancelPinTargetTiming();
            SetPinPayloadPhase(PinTargetPhase.Ignore);
            UpdateSignals();
        }

        private void DecodePinAddress()
        {
            if(IsHighSpeedControllerCode(pinByte))
            {
                pinHighSpeedCodePending = !pinHasHighSpeedCode;
                pinTenBitAddress = -1;
                return;
            }
            if(IsTenBitHeader(pinByte))
            {
                var prefix = TenBitPrefix(pinByte);
                if((pinByte & 1) == 0)
                {
                    pinTenBitAddress = -1;
                    if(WillMatchTenBitTargetAddress(prefix, prefix | 0xff))
                    {
                        pinAddressPrefix = prefix;
                        pinNextPhase = PinTargetPhase.AddressLow;
                    }
                }
                else if(pinTenBitAddress >= 0 && (pinTenBitAddress & TenBitPrefixMask) == prefix &&
                        WillMatchTenBitTargetAddress(pinTenBitAddress, pinTenBitAddress))
                {
                    MatchPinAddress((ushort)((pinTenBitAddress << 1) | 1), tenBit: true);
                }
                else
                {
                    pinTenBitAddress = -1;
                }
                return;
            }
            pinTenBitAddress = -1;
            if(WillMatchTargetAddress(pinByte))
            {
                MatchPinAddress(pinByte, tenBit: false);
            }
        }

        private void MatchPinAddress(ushort address, bool tenBit)
        {
            AcceptTargetAddress(address, tenBit);
            pinNextPhase = targetReading ? PinTargetPhase.TransmitLoad : PinTargetPhase.Receive;
            RequestPinTargetAck();
        }

        private void RequestPinTargetAck()
        {
            // Hs targets can stretch SCL after the ninth clock, once the ACK has already been driven.
            if(!targetHighSpeed)
            {
                RequestTargetAck();
            }
        }

        private void SetPinPayloadPhase(PinTargetPhase phase)
        {
            pinTargetPhase = phase;
            pinBitCount = 0;
            pinByte = 0;
            UpdatePinTargetWait();
        }

        private void UpdatePinTargetWait()
        {
            switch(pinTargetPhase)
            {
            case PinTargetPhase.Ack:
                var matching = pinNextPhase != PinTargetPhase.Ignore;
                var prefixOnly = pinNextPhase == PinTargetPhase.AddressLow;
                DrivePinTarget(matching && !prefixOnly && !targetHighSpeed && (AcknowledgementStalled || AddressStalled),
                    prefixOnly || (matching && !targetNack && !AcknowledgementStalled));
                break;
            case PinTargetPhase.TransmitLoad:
                if(TransmitStalled || (targetHighSpeed && AddressStalled))
                {
                    DrivePinTarget(true, false);
                    return;
                }
                pinByte = SendTargetByte();
                pinTargetPhase = PinTargetPhase.Transmit;
                DrivePinTarget(false, (pinByte & 0x80) == 0);
                UpdateSignals();
                break;
            case PinTargetPhase.Transmit:
                DrivePinTarget(false, (pinByte & (0x80 >> pinBitCount)) == 0);
                break;
            case PinTargetPhase.Receive:
                DrivePinTarget(pinBitCount == 0 && (ReceiveStalled || (targetHighSpeed && AddressStalled)), false);
                break;
            default:
                DrivePinTarget(false, false);
                break;
            }
        }

        private void DrivePinTarget(bool sclLow, bool sdaLow)
        {
            pinTargetDriveClockLow = sclLow;
            pinTargetDriveDataLow = sdaLow;
            ApplyPinTargetDrive();
        }

        private void ApplyPinTargetDrive(ulong sourceOffset = 0)
        {
            if(!PinTargetTimingEnabled)
            {
                CancelPinTargetTiming();
            }
            else if(pinTargetTiming == PinTargetTiming.DataValid)
            {
                SetTargetPadDrive(pinTargetDriveClockLow || TargetPadClockLow, TargetPadDataLow);
                return;
            }
            else if(TargetPadClockLow && !pinTargetDriveClockLow)
            {
                if(pinTargetTiming != PinTargetTiming.ClockHold || TargetPadDataLow != pinTargetDriveDataLow)
                {
                    SchedulePinTargetTiming(PinTargetTiming.ClockHold, (targetTiming & 0xf) + 3, sourceOffset);
                    SetTargetPadDrive(true, pinTargetDriveDataLow);
                }
                return;
            }
            else if(pinTargetTiming == PinTargetTiming.ClockHold)
            {
                CancelPinTargetTiming();
            }
            SetTargetPadDrive(pinTargetDriveClockLow, pinTargetDriveDataLow, sourceOffset);
        }

        private void SchedulePinTargetTiming(PinTargetTiming phase, uint cycles, ulong sourceOffset)
        {
            var (source, divider) = clocks.FunctionalClockRatio(clockIndex);
            pinTargetTiming = phase;
            SetFunctionalFrequency(pinTargetTimer, source);
            StartClockInterval(pinTargetTimer, (ulong)cycles * divider, sourceOffset);
            if(source == 0)
            {
                pinTargetTimer.Enabled = false;
            }
        }

        private void CompletePinTargetTiming()
        {
            var completedTiming = pinTargetTiming;
            var sourceOffset = pinTargetTimer.CycleOffset;
            pinTargetTiming = PinTargetTiming.Ready;
            if(completedTiming == PinTargetTiming.DataValid)
            {
                ApplyPinTargetDrive(sourceOffset);
            }
            else
            {
                SetTargetPadDrive(pinTargetDriveClockLow, pinTargetDriveDataLow, sourceOffset);
            }
        }

        private void CancelPinTargetTiming()
        {
            pinTargetTiming = PinTargetTiming.Ready;
            pinTargetTimer.Enabled = false;
        }

        private void SetTargetPadDrive(bool sclLow, bool sdaLow, ulong sourceOffset = 0)
        {
            if(TargetPadClockLow == sclLow && TargetPadDataLow == sdaLow)
            {
                return;
            }
            var clockReleased = TargetPadClockLow && !sclLow;
            var clockRises = clockReleased && (externalLines & ClockLine) == 0;
            var generation = pinTargetGeneration;
            TargetPadClockLow = sclLow;
            TargetPadDataLow = sdaLow;
            var filterRelease = clockReleased && QualifyTargetClockRelease(sourceOffset);
            TargetPadDriveChanged?.Invoke();
            // Pad observers can reset the target or start a new transaction synchronously.
            if(clockRises && !filterRelease && generation == pinTargetGeneration)
            {
                ObservePinTargetClock(true);
            }
        }

        private bool QualifyTargetClockRelease(ulong sourceOffset)
        {
            var filterCycles = (targetFilter >> 24) & 0xf;
            if(filterCycles == 0 || !PinTargetTimingEnabled || !PinTargetListening)
            {
                return false;
            }

            // The effective SCL line was low until the target stopped driving it.
            externalLines |= ClockLine;
            CancelLineFilter(0);
            if((rawExternalLines & ClockLine) == 0)
            {
                StartLineFilter(0, filterCycles + 1, sourceOffset);
            }
            return true;
        }

        private void ResetPinTarget()
        {
            pinTargetGeneration++;
            CancelPinTargetTiming();
            pinTargetDriveClockLow = pinTargetDriveDataLow = false;
            pinHasHighSpeedCode = pinHighSpeedCodePending = pinTenBitAddressPending = false;
            pinBitCount = pinAddressPrefix = 0;
            pinByte = 0;
            pinTenBitAddress = -1;
            pinNextPhase = PinTargetPhase.Ignore;
            pinTargetPhase = PinTargetPhase.Idle;
            SetTargetPadDrive(false, false);
        }

        private PinTargetPhase pinTargetPhase, pinNextPhase;
        private PinTargetTiming pinTargetTiming;
        private readonly YuntuCycleTimer pinTargetTimer;
        private ulong pinTargetGeneration;
        private int pinBitCount;
        private int pinAddressPrefix, pinTenBitAddress = -1;
        private byte pinByte;
        private bool pinHasHighSpeedCode, pinHighSpeedCodePending, pinTenBitAddressPending;
        private bool pinTargetDriveClockLow, pinTargetDriveDataLow;

        private enum PinTargetPhase
        {
            Idle, Address, AddressLow, Receive, AckSetup, Ack, AfterAck, TransmitLoad, Transmit, ReleaseTransmit,
            ControllerAck, Ignore,
        }

        private enum PinTargetTiming
        {
            Ready, DataValid, ClockHold,
        }
    }
}
