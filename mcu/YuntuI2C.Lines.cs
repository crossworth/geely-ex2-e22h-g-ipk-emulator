using Antmicro.Renode.Peripherals.Timers;

namespace Antmicro.Renode.Peripherals.I2C
{
    public sealed partial class YuntuI2C
    {
        internal void SetExternalBusLines(bool clockLow, bool dataLow)
        {
            var sampled = (clockLow ? ClockLine : 0) | (dataLow ? DataLine : 0);
            if(sampled == rawExternalLines)
            {
                return;
            }
            SyncTime();
            var changed = sampled ^ rawExternalLines;
            rawExternalLines = sampled;
            var qualified = externalLines;
            var inputFilter = UseTargetLineFilter
                ? (PinTargetTimingEnabled ? targetFilter : 0)
                : MasterEnabled && !MasterOutputOnly ? filter : 0;
            var useHighSpeedFilter = (UseTargetLineFilter && targetController == null && targetHighSpeed)
                || (masterUsesPins && masterPinHighSpeed && !MasterOutputOnly);
            var updateHighSpeedFilter = useHighSpeedFilter || (highSpeedLinesPending & changed) != 0;
            var now = machine.ClockSource.CurrentValue.Ticks;
            for(var line = 0; line < lineFilters.Length; line++)
            {
                var bit = 1u << line;
                if((changed & bit) == 0)
                {
                    continue;
                }
                CancelLineFilter(line);
                highSpeedLinesPending &= ~bit;
                if(useHighSpeedFilter)
                {
                    if(((qualified ^ sampled) & bit) != 0)
                    {
                        // Use the next virtual tick to reject a pulse exactly as wide as the Hs limit.
                        highSpeedLineDeadlines[line] = now + HighSpeedSpikeNanoseconds + 1;
                        highSpeedLinesPending |= bit;
                    }
                    continue;
                }
                var cycles = (inputFilter >> (24 - line * 8)) & 15;
                if(cycles == 0)
                {
                    qualified = (qualified & ~bit) | (sampled & bit);
                }
                else if(((qualified ^ sampled) & bit) != 0)
                {
                    // Pulses at or below the programmed width are rejected.
                    StartLineFilter(line, cycles + 1);
                }
            }
            if(updateHighSpeedFilter)
            {
                UpdateHighSpeedLineFilter(now);
            }
            ApplyExternalLines(qualified);
            UpdateMaster();
        }

        private void UpdateHighSpeedLineFilter(ulong now)
        {
            if(highSpeedLinesPending == 0)
            {
                highSpeedLineFilter.Enabled = false;
                return;
            }

            var deadline = ulong.MaxValue;
            for(var line = 0; line < highSpeedLineDeadlines.Length; line++)
            {
                if((highSpeedLinesPending & (1u << line)) != 0 && highSpeedLineDeadlines[line] < deadline)
                {
                    deadline = highSpeedLineDeadlines[line];
                }
            }
            if(deadline > now)
            {
                highSpeedLineFilter.Limit = deadline - now;
                highSpeedLineFilter.Enabled = true;
            }
        }

        private void CompleteHighSpeedLineFilter()
        {
            var now = machine.ClockSource.CurrentValue.Ticks;
            var qualified = 0u;
            for(var line = 0; line < highSpeedLineDeadlines.Length; line++)
            {
                var bit = 1u << line;
                if((highSpeedLinesPending & bit) != 0 && highSpeedLineDeadlines[line] <= now)
                {
                    qualified |= bit;
                }
            }
            highSpeedLinesPending &= ~qualified;
            UpdateHighSpeedLineFilter(now);
            if(qualified != 0)
            {
                // Deliver coincident SDA and SCL transitions as one observation.
                ApplyExternalLines((externalLines & ~qualified) | (rawExternalLines & qualified));
                UpdateMaster();
            }
        }

        private void CancelHighSpeedLineFilter()
        {
            highSpeedLineFilter.Enabled = false;
            highSpeedLinesPending = 0;
        }

        private void StartLineFilter(int line, uint cycles, ulong sourceOffset = 0)
        {
            var timer = lineFilters[line];
            var (source, divider) = clocks.FunctionalClockRatio(clockIndex);
            SetFunctionalFrequency(timer, source);
            lineFiltersPending |= 1u << line;
            if(source != 0)
            {
                StartClockInterval(timer, (ulong)cycles * divider, sourceOffset);
            }
            else
            {
                timer.RestartPhase();
                timer.SetNextInterval((ulong)cycles * divider);
            }
        }

        private void CancelLineFilter(int line)
        {
            lineFiltersPending &= ~(1u << line);
            lineFilters[line].Enabled = false;
        }

        private void CompleteLineFilter(int line, ulong sourceOffset)
        {
            var qualified = 1u << line;
            // A callback queued before reset must not qualify a replacement edge on a stopped clock.
            if(lineFilterSource == 0 || (lineFiltersPending & qualified) == 0 || lineFilters[line].Enabled)
            {
                return;
            }
            // Renode disables all expiring one-shots before dispatching their callbacks.
            // Deliver coincident edges together and use the SCL timer's phase for clocked work.
            var otherLine = 1 - line;
            var otherBit = 1u << otherLine;
            if((lineFiltersPending & otherBit) != 0 && !lineFilters[otherLine].Enabled)
            {
                if(otherBit == ClockLine)
                {
                    return;
                }
                qualified |= otherBit;
            }
            lineFiltersPending &= ~qualified;
            ApplyExternalLines((externalLines & ~qualified) | (rawExternalLines & qualified), sourceOffset);
            UpdateMaster(sourceOffset);
        }

        private void ApplyExternalLines(uint levels, ulong sourceOffset = 0)
        {
            if(externalLines == levels)
            {
                return;
            }
            var previousLevels = externalLines;
            var changed = previousLevels ^ levels;
            var dataEdgeWithClockHigh = changed == DataLine && (levels & ClockLine) == 0 &&
                !TargetPadClockLow && !TargetPadDataLow && !MasterPadClockLow && !MasterPadDataLow;
            externalLines = levels;
            if(dataEdgeWithClockHigh)
            {
                ObserveExternalCondition((levels & DataLine) != 0);
            }
            else if((changed & ClockLine) != 0)
            {
                var clockHigh = (levels & ClockLine) == 0;
                if(clockHigh || !SynchronizeMasterPinClockOnFall((previousLevels & DataLine) != 0, sourceOffset))
                {
                    ObservePinTargetClock(clockHigh, sourceOffset);
                }
            }
            if(MasterOutputOnly)
            {
                return;
            }
            if(levels != 0 && pendingStep == Step.BusIdle)
            {
                CancelStep();
            }
            else if(levels == 0)
            {
                QualifyIdleBus(sourceOffset);
            }
        }

        private void ObserveExternalCondition(bool start)
        {
            if(!active && !startInProgress)
            {
                // Sampling levels during post-reset pin setup must not latch a START with both roles disabled.
                if(!start || MasterEnabled || TargetEnabled)
                {
                    externalBusBusy = start;
                }
                ObservePinTargetCondition(start);
                return;
            }
            if(masterUsesPins)
            {
                if(masterPinPhase == MasterPinPhase.High && MasterPinArbitrationEnabled)
                {
                    LoseArbitration(busBusy: start);
                }
                return;
            }
            var arbitratedBits = ArbitratedHighBits;
            if(!transferTimer.Enabled || arbitratedBits == 0)
            {
                return;
            }
            var remaining = transferTimer.Value;
            if(remaining == 0)
            {
                return;
            }
            // Count the current bit back from the transfer deadline.
            var period = sclPeriodCycles * clockDivider;
            var bit = (remaining - 1) / period;
            var remainingInBit = (remaining - 1) % period + 1;
            if(bit < (ulong)TransmitPeriods && (arbitratedBits & (1u << (int)bit)) != 0 &&
                remainingInBit <= sclHighCycles * clockDivider)
            {
                LoseArbitration(busBusy: start);
            }
        }

        private void UpdateBusLineClock(ulong frequency, uint previousDivider)
        {
            if(frequency != lineFilterSource || clockDivider != previousDivider)
            {
                lineFilterSource = frequency;
                for(var line = 0; line < lineFilters.Length; line++)
                {
                    if((lineFiltersPending & (1u << line)) != 0)
                    {
                        UpdateFunctionalTimer(lineFilters[line], frequency, previousDivider);
                    }
                }
            }
            if(lineLowPending)
            {
                UpdateFunctionalTimer(lineLowTimer, frequency, previousDivider);
            }
            if(pinTargetTiming != PinTargetTiming.Ready)
            {
                UpdateFunctionalTimer(pinTargetTimer, frequency, previousDivider);
            }
        }

        private void UpdateArbitrationSample(ulong sourceFrequency, bool canRun)
        {
            if(!masterUsesPins && canRun && sourceFrequency != 0 && externalLines == DataLine)
            {
                var remaining = transferTimer.Value;
                var arbitratedBits = ArbitratedHighBits;
                for(var bit = TransmitPeriods - 1; bit >= 0; bit--)
                {
                    if((arbitratedBits & (1u << bit)) == 0)
                    {
                        continue;
                    }
                    // Count back from the byte deadline so a gate or divider change retains the bit position.
                    var afterSample = ((ulong)bit * sclPeriodCycles + sclCyclesAfterSample) * clockDivider;
                    if(remaining > afterSample)
                    {
                        SetFunctionalFrequency(arbitrationTimer, sourceFrequency);
                        StartClockInterval(arbitrationTimer, remaining - afterSample, transferTimer.CyclePhase);
                        return;
                    }
                }
            }
            arbitrationTimer.Enabled = false;
        }

        // Bit zero represents the last clock of the scheduled interval.
        private uint ArbitratedHighBits
        {
            get
            {
                if(highSpeed || (control & MasterPinConfigMask) != 0)
                {
                    return 0;
                }
                if(pendingStep == Step.ReceiveByte)
                {
                    return AcknowledgesReceivedByte ? 0u : 1u;
                }
                if(pendingStep is not (Step.Command or Step.BeforeTargetAck) || !tx.TryPeek(out var word))
                {
                    return 0;
                }
                var command = Decode(word);
                return command == Command.Transmit || IsStartCommand(command)
                    ? (uint)(byte)word << (TransmitPeriods - DataBits)
                    : 0;
            }
        }

        private int TransmitPeriods => pendingStep == Step.BeforeTargetAck ? DataBits : DataBits + 1;

        private void SampleArbitration()
        {
            if(!MasterEnabled || externalLines != DataLine || ArbitratedHighBits == 0)
            {
                return;
            }
            LoseArbitration(busBusy: true);
            UpdateMaster();
        }

        private void LoseArbitration(bool busBusy)
        {
            var receivedByte = pendingStep == Step.ReceiveByte && (!masterUsesPins || masterPinBit == DataBits);
            flags |= ArbitrationLost;
            externalBusBusy = busBusy;
            pendingStep = Step.None;
            transferTimer.Enabled = false;
            if(receivedByte)
            {
                // Arbitration on the ninth clock preserves the eight received bits.
                Receive(ReadShiftedByte());
            }
            EndTransfer(commitWrites: true, finishAttachedTransfer: false);
        }

        private void UpdateLineLowTimer(ulong sourceFrequency, ulong sourceOffset)
        {
            if(!MasterEnabled || MasterOutputOnly)
            {
                CancelLineLowTimer();
                // Disabling the master releases its internal stalls while an external low can remain latched.
                timedOutLines = MasterOutputOnly ? 0 : timedOutLines & externalLines;
                return;
            }
            var lowLines = LowBusLines;
            // Detector settings affect new timeouts. A latched fault follows its line until it rises.
            timedOutLines &= lowLines;
            if((lowLines & TimeoutMonitoredLines) == 0)
            {
                CancelLineLowTimer();
                return;
            }
            var timeoutUnits = timeout & LineLowPeriodMask;
            if(lineLowPending || timedOutLines != 0 || sourceFrequency == 0 || timeoutUnits == 0)
            {
                return;
            }
            SetFunctionalFrequency(lineLowTimer, sourceFrequency);
            lineLowPending = true;
            lineLowStartedAt = machine.ClockSource.CurrentValue.Ticks;
            var duration = ((ulong)timeoutUnits * clockDivider) << (8 + (int)(filter & 7));
            StartClockInterval(lineLowTimer, duration, sourceOffset);
        }

        private void OnLineLowTimeout()
        {
            // A queued expiry can run after software has replaced the countdown and gated its clock.
            if(!lineLowPending || lineLowStartedAt == machine.ClockSource.CurrentValue.Ticks)
            {
                return;
            }
            lineLowPending = false;
            timedOutLines = LowBusLines & TimeoutMonitoredLines;
            UpdateSignals();
        }

        private void CancelLineLowTimer()
        {
            if(lineLowPending)
            {
                lineLowTimer.Enabled = false;
                lineLowPending = false;
            }
        }

        private void ResetBusLines(bool preserveTargetFilter = false)
        {
            if(!preserveTargetFilter)
            {
                for(var line = 0; line < lineFilters.Length; line++)
                {
                    CancelLineFilter(line);
                }
                CancelHighSpeedLineFilter();
                externalLines = rawExternalLines;
            }
            arbitrationTimer.Reset();
            CancelLineLowTimer();
        }

        private bool UseTargetLineFilter => TargetEnabled && !active && !startInProgress;
        private uint LowBusLines => externalLines | (ClockStalled ? ClockLine : 0);
        private uint TimeoutMonitoredLines => ClockLine | ((timeout & MonitorDataLine) != 0 ? DataLine : 0);

        private const uint ClockLine = 1, DataLine = 2;
        private const int DataBits = 8;
        private const ulong HighSpeedSpikeNanoseconds = 10; // UM10204 Table 12, tSP.
        private const uint LineLowPeriodMask = 0xfff, MonitorDataLine = 1u << 15;
        private readonly YuntuCycleTimer[] lineFilters = new YuntuCycleTimer[2];
        private readonly LimitTimer highSpeedLineFilter;
        private readonly ulong[] highSpeedLineDeadlines = new ulong[2];
        private readonly YuntuCycleTimer lineLowTimer;
        private readonly YuntuCycleTimer arbitrationTimer;
        private ulong sclPeriodCycles, sclHighCycles, sclCyclesAfterSample, lineFilterSource, lineLowStartedAt;
        private uint rawExternalLines, externalLines, timedOutLines, highSpeedLinesPending, lineFiltersPending;
        private bool lineLowPending, externalBusBusy;
    }
}
