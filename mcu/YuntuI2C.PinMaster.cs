using System;

namespace Antmicro.Renode.Peripherals.I2C
{
    public sealed partial class YuntuI2C
    {
        internal event Action MasterPadDriveChanged;
        internal bool? MasterPadClockDrive => MasterPadClockLow ? false : masterPadsPushPull && !masterPadClockInput ? true : (bool?)null;
        internal bool? MasterPadDataDrive => MasterPadDataLow ? false : masterPadsPushPull && !masterPadDataInput ? true : (bool?)null;

        internal void SetMasterPinRouting(bool connected)
        {
            masterPinsRouted = connected;
            RefreshMasterPadDrive();
        }

        // The command remains pending across all of its pin phases. The same timer advances both.
        private bool TryScheduleMasterPinStep(Step step, bool useHighSpeedTiming, ulong sourceOffset)
        {
            tx.TryPeek(out var word);
            var command = Decode(word);
            var start = step == Step.Command && IsStartCommand(command);
            if(!masterUsesPins)
            {
                if(!start || active || !MasterPinBusAvailable || useHighSpeedTiming ||
                    (control & MasterPinConfigMask) == OutputOnly)
                {
                    return false;
                }
                masterUsesPins = true;
            }

            pendingStep = step;
            masterPinHighSpeed = useHighSpeedTiming;
            masterPinTiming = useHighSpeedTiming ? highSpeedTiming : timing;
            masterPinTransmitByte = (byte)word;
            masterPinReceiveByte = 0;
            masterPinBit = 0;
            if(step == Step.AutomaticStop || (step == Step.Command && command == Command.Stop))
            {
                masterPinOperation = MasterPinOperation.Stop;
            }
            else if(start && active)
            {
                masterPinOperation = MasterPinOperation.RepeatedStart;
            }
            else
            {
                masterPinOperation = step == Step.ReceiveByte ? MasterPinOperation.Receive : MasterPinOperation.Transmit;
            }
            if(start && !active)
            {
                BeginMasterPinStart(sourceOffset);
            }
            else
            {
                BeginMasterPinLow(sourceOffset);
            }
            return true;
        }

        private void BeginMasterPinStart(ulong sourceOffset)
        {
            masterPinOperation = MasterPinOperation.Transmit;
            BeginStart(masterPinHighSpeed, sourceOffset);
            ScheduleMasterPinPhase(MasterPinPhase.StartHold, MasterPinSetupCycles, sourceOffset, sclLow: false, sdaLow: true);
        }

        private void BeginMasterPinLow(ulong sourceOffset)
        {
            ScheduleMasterPinPhase(MasterPinPhase.DataHold, MasterPinDataHoldCycles, sourceOffset,
                sclLow: true, sdaLow: MasterPadDataLow, sdaInput: masterPadDataInput);
        }

        private void BeginMasterPinHigh(bool dataLow, bool dataInput, ulong sourceOffset)
        {
            var condition = MasterPinGeneratesBusCondition;
            var highCycles = condition ? MasterPinSetupCycles : ((masterPinTiming >> 24) & 0x3f) + 1;
            // The normal-mode SDK includes the SCL rising-edge detector in the high/setup interval.
            var riseCycles = masterPinHighSpeed ? 0 : (2 + ((filter >> 24) & 0xf)) >> (int)(filter & 7);
            // In Hs mode the pull-up waits for SCL at byte and condition boundaries.
            masterPinWaitForSclHigh = masterPinHighSpeed && (condition || masterPinBit == 0);
            // The analogous LPI2C drives SCL push-pull except during the ninth clock.
            var clockInput = MasterBidirectionalPushPull && !condition && masterPinBit == DataBits;
            ScheduleMasterPinPhase(MasterPinPhase.High, highCycles + riseCycles, sourceOffset,
                sclLow: false, sdaLow: dataLow, sclInput: clockInput, sdaInput: dataInput);
        }

        private bool MasterClockCanAdvance()
        {
            // A low level already present at the byte boundary can still be awaiting Hs qualification.
            var waitingForClockRelease = !MasterOutputOnly && masterPinWaitForSclHigh && (rawExternalLines & ClockLine) != 0;
            if(MasterPadClockDrive == true || ((MasterExternalLines & ClockLine) == 0 && !waitingForClockRelease))
            {
                masterPinWaitForSclHigh = false;
                return true;
            }
            return MasterPadClockLow || (masterUsesPins && masterPinHighSpeed && !masterPinWaitForSclHigh);
        }

        private bool SynchronizeMasterPinClockOnFall(bool dataLow, ulong sourceOffset)
        {
            if(!masterUsesPins || !MasterPinArbitrationEnabled || masterPinPhase != MasterPinPhase.High ||
                masterPinOperation is not (MasterPinOperation.Transmit or MasterPinOperation.Receive) ||
                completingStep || !transferTimer.Enabled || transferTimer.Value == 0)
            {
                return false;
            }

            // The first controller to pull SCL low ends the high interval for all controllers.
            transferTimer.Enabled = false;
            CompleteStep(dataLow, sourceOffset);
            return true;
        }

        private bool AdvanceMasterPinStep(bool dataLow, ulong sourceOffset)
        {
            switch(masterPinPhase)
            {
            case MasterPinPhase.StartHold:
                BeginMasterPinLow(sourceOffset);
                return true;
            case MasterPinPhase.DataHold:
                var driveDataLow = masterPinOperation switch
                {
                    MasterPinOperation.Transmit => masterPinBit < DataBits && (masterPinTransmitByte & (0x80 >> masterPinBit)) == 0,
                    MasterPinOperation.Receive => masterPinBit == DataBits && AcknowledgesReceivedByte,
                    MasterPinOperation.Stop => true,
                    _ => false,
                };
                var dataInput = MasterBidirectionalPushPull && (masterPinOperation switch
                {
                    MasterPinOperation.Transmit => masterPinBit == DataBits,
                    MasterPinOperation.Receive => masterPinBit < DataBits,
                    _ => false,
                });
                var remainingLow = MasterPinLowCycles - MasterPinDataHoldCycles;
                if(remainingLow == 0)
                {
                    BeginMasterPinHigh(driveDataLow, dataInput, sourceOffset);
                }
                else
                {
                    ScheduleMasterPinPhase(MasterPinPhase.Low, remainingLow, sourceOffset, sclLow: true, sdaLow: driveDataLow, sdaInput: dataInput);
                }
                return true;
            case MasterPinPhase.Low:
                BeginMasterPinHigh(MasterPadDataLow, masterPadDataInput, sourceOffset);
                return true;
            case MasterPinPhase.High:
                if(MasterPinGeneratesBusCondition && MasterPinArbitrationEnabled && dataLow)
                {
                    // STOP and repeated START both need SDA high on the released line.
                    LoseArbitration(busBusy: true);
                    return true;
                }
                if(masterPinOperation == MasterPinOperation.RepeatedStart)
                {
                    BeginMasterPinStart(sourceOffset);
                    return true;
                }
                if(masterPinOperation == MasterPinOperation.Stop)
                {
                    if(masterPinHighSpeed && !MasterPushPull && MasterPinStopInputLines != 0)
                    {
                        // SDA can remain low after the controller releases it, so the STOP still needs a bus edge.
                        masterPinStopLines = MasterPinStopInputLines;
                        masterPinPhase = MasterPinPhase.WaitForStop;
                        SetMasterPadDrive(false, false);
                        return true;
                    }
                    masterPinPhase = MasterPinPhase.None;
                    SetMasterPadDrive(false, false);
                    return false;
                }
                return FinishMasterPinBit(dataLow, sourceOffset);
            default:
                return false;
            }
        }

        private void UpdateMasterPinStop(bool canRun, ulong sourceOffset)
        {
            if(masterPinPhase == MasterPinPhase.WaitForStop)
            {
                var lines = MasterPinStopInputLines;
                if(masterPinStopLines == DataLine && lines == 0)
                {
                    masterPinPhase = MasterPinPhase.StopDetected;
                }
                masterPinStopLines = lines;
            }
            if(masterPinPhase == MasterPinPhase.StopDetected && canRun)
            {
                masterPinPhase = MasterPinPhase.None;
                CompleteStep(false, sourceOffset);
            }
        }

        private bool FinishMasterPinBit(bool dataLow, ulong sourceOffset)
        {
            var receiving = masterPinOperation == MasterPinOperation.Receive;
            if(MasterPinArbitrates && dataLow)
            {
                LoseArbitration(busBusy: true);
                return true;
            }
            if(masterPinBit == DataBits)
            {
                if(!receiving && !MasterOutputOnly)
                {
                    masterPinAcknowledge = dataLow;
                }
                masterPinPhase = MasterPinPhase.None;
                SetMasterPadDrive(true, MasterPadDataLow, sdaInput: masterPadDataInput);
                return false;
            }
            if(receiving)
            {
                masterPinReceiveByte = (byte)((masterPinReceiveByte << 1) | (dataLow ? 0 : 1));
            }
            masterPinBit++;
            BeginMasterPinLow(sourceOffset);
            return true;
        }

        private void ScheduleMasterPinPhase(MasterPinPhase phase, uint cycles, ulong sourceOffset, bool sclLow, bool sdaLow,
            bool sclInput = false, bool sdaInput = false)
        {
            masterPinPhase = phase;
            ScheduleStep(pendingStep, (ulong)cycles << (int)(filter & 7), sourceOffset);
            SetMasterPadDrive(sclLow, sdaLow, sclInput, sdaInput);
        }

        private void CancelMasterPinStep()
        {
            masterPinPhase = MasterPinPhase.None;
            masterPinWaitForSclHigh = false;
            if(masterUsesPins && active)
            {
                SetMasterPadDrive(true, MasterPadDataLow, sdaInput: masterPadDataInput);
            }
            else
            {
                ResetMasterPinTransfer();
            }
        }

        private void ResetMasterPinTransfer()
        {
            masterUsesPins = masterPinHighSpeed = masterPinWaitForSclHigh = false;
            masterPinPhase = MasterPinPhase.None;
            masterPinAcknowledge = null;
            SetMasterPadDrive(false, false);
        }

        private void RefreshMasterPadDrive()
            => SetMasterPadDrive(MasterPadClockLow, MasterPadDataLow, masterPadClockInput, masterPadDataInput);

        private void SetMasterPadDrive(bool sclLow, bool sdaLow, bool sclInput = false, bool sdaInput = false)
        {
            var pushPull = MasterEnabled && MasterPushPull && (masterUsesPins || MasterPinBusAvailable);
            if(MasterPadClockLow == sclLow && MasterPadDataLow == sdaLow && masterPadsPushPull == pushPull &&
                masterPadClockInput == sclInput && masterPadDataInput == sdaInput)
            {
                return;
            }
            MasterPadClockLow = sclLow;
            MasterPadDataLow = sdaLow;
            masterPadsPushPull = pushPull;
            masterPadClockInput = sclInput;
            masterPadDataInput = sdaInput;
            MasterPadDriveChanged?.Invoke();
        }

        // The first Hs START switches timing after the low interval that follows the controller-code NACK.
        private uint MasterPinLowTiming => masterPinHighSpeed && !highSpeed && masterPinOperation == MasterPinOperation.RepeatedStart
            ? timing : masterPinTiming;
        private uint MasterPinLowCycles => ((MasterPinLowTiming >> 16) & 0x3f) + 1;
        private uint MasterPinSetupCycles => (masterPinTiming & 0x3f) + 1;
        private uint MasterPinDataHoldCycles => Math.Min(((MasterPinLowTiming >> 8) & 0x3f) + 1, MasterPinLowCycles);
        private bool MasterPinBusAvailable => masterPinsRouted && TargetPeer == null && ChildCollection.Count == 0;
        private bool MasterPadClockLow { get; set; }
        private bool MasterPadDataLow { get; set; }
        private bool MasterBidirectionalPushPull => (control & MasterPinConfigMask) == PushPull;
        private bool MasterPinGeneratesBusCondition => masterPinOperation is MasterPinOperation.Stop or MasterPinOperation.RepeatedStart;
        // A raw low can hold SDA through release before it reaches the Hs filter output.
        private uint MasterPinStopInputLines => MasterOutputOnly ? 0 : externalLines | rawExternalLines;
        private bool MasterPinArbitrationEnabled => !masterPinHighSpeed && !MasterPushPull;
        private bool MasterPinArbitrates => MasterPinArbitrationEnabled && !MasterPadDataLow &&
            (masterPinOperation == MasterPinOperation.Transmit && masterPinBit < DataBits ||
                masterPinOperation == MasterPinOperation.Receive && masterPinBit == DataBits);

        private enum MasterPinPhase { None, StartHold, DataHold, Low, High, WaitForStop, StopDetected }
        private enum MasterPinOperation { Transmit, Receive, RepeatedStart, Stop }

        private bool masterPinsRouted, masterUsesPins, masterPadsPushPull;
        private bool masterPadClockInput, masterPadDataInput;
        private bool masterPinHighSpeed, masterPinWaitForSclHigh;
        private MasterPinPhase masterPinPhase;
        private MasterPinOperation masterPinOperation;
        private int masterPinBit;
        private uint masterPinTiming, masterPinStopLines;
        private byte masterPinTransmitByte, masterPinReceiveByte;
        private bool? masterPinAcknowledge;
    }
}
