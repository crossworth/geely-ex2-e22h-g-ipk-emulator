using System;
using System.Collections.Generic;
using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.DMA;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.I2C
{
    public sealed partial class YuntuI2C : SimpleContainer<II2CPeripheral>, IDoubleWordPeripheral, IBytePeripheral, IKnownSize
    {
        public YuntuI2C(IMachine machine, YuntuIPC clocks, int clockIndex, YuntuDMA dma,
            int rxRequest, int txRequest) : base(machine)
        {
            this.clocks = clocks;
            this.clockIndex = clockIndex;
            this.dma = dma;
            this.rxRequest = rxRequest;
            this.txRequest = txRequest;
            transferTimer = new YuntuCycleTimer(machine.ClockSource, this, "I2C master", 1, workMode: WorkMode.OneShot);
            transferTimer.LimitReached += CompleteStep;
            masterTriggerTimer = new YuntuCycleTimer(machine.ClockSource, this, "I2C master trigger", 1, workMode: WorkMode.OneShot);
            masterTriggerTimer.LimitReached += MasterTrigger.Unset;
            startHoldTimer = new YuntuCycleTimer(machine.ClockSource, this, "I2C START hold", 1, workMode: WorkMode.OneShot);
            startHoldTimer.LimitReached += EndStartHold;
            lineLowTimer = new YuntuCycleTimer(machine.ClockSource, this, "I2C line low timeout", 1, workMode: WorkMode.OneShot);
            lineLowTimer.LimitReached += OnLineLowTimeout;
            arbitrationTimer = new YuntuCycleTimer(machine.ClockSource, this, "I2C arbitration", 1, workMode: WorkMode.OneShot);
            arbitrationTimer.LimitReached += SampleArbitration;
            pinTargetTimer = new YuntuCycleTimer(machine.ClockSource, this, "I2C target pad timing", 1, workMode: WorkMode.OneShot);
            pinTargetTimer.LimitReached += CompletePinTargetTiming;
            for(var index = 0; index < lineFilters.Length; index++)
            {
                var line = index;
                var timer = new YuntuCycleTimer(machine.ClockSource, this, $"I2C line {line} filter", 1, workMode: WorkMode.OneShot);
                timer.LimitReached += () => CompleteLineFilter(line, timer.CycleOffset);
                lineFilters[line] = timer;
            }
            highSpeedLineFilter = new LimitTimer(machine.ClockSource, TimeInterval.TicksPerSecond, this, "I2C Hs input filter",
                limit: HighSpeedSpikeNanoseconds + 1, workMode: WorkMode.OneShot, eventEnabled: true, autoUpdate: true);
            highSpeedLineFilter.LimitReached += CompleteHighSpeedLineFilter;
            clocks.Connect(clockIndex, UpdateMaster, Reset);
        }

        public long Size => 0x124;
        public GPIO MasterIRQ { get; } = new GPIO();
        public GPIO MasterTrigger { get; } = new GPIO();

        public void SynchronizeTimedAccesses() => YuntuCortexM.InstallTimedAccessHooks(machine, this,
            offset => IsRegister(offset) ? Access.ReadAndWrite : 0,
            offset => offset is Data or SlaveData ? SysbusAccessWidth.Byte : 0);

        private static bool IsRegister(long offset) => offset <= HighSpeedClock || offset >= SlaveControl;

        private YuntuCortexM PrepareAccess(long offset)
        {
            var cpu = IsRegister(offset) ? YuntuCortexM.SyncTimedAccess(machine.GetSystemBus(this)) : null;
            clocks.CheckGuestBusClockAccess(this, clockIndex);
            return cpu;
        }

        public byte ReadByte(long offset)
        {
            if(offset is Data or SlaveData)
            {
                return (byte)ReadDoubleWord(offset);
            }
            clocks.CheckGuestBusClockAccess(this, clockIndex);
            return 0;
        }

        public void WriteByte(long offset, byte value)
        {
            if(offset is Data or SlaveData)
            {
                WriteRegister(offset, value);
                return;
            }
            clocks.CheckGuestBusClockAccess(this, clockIndex);
        }

        public override void Reset()
        {
            control = 0;
            EndTransfer(false);
            transferTimer.Reset();
            masterTriggerTimer.Reset();
            startHoldTimer.Reset();
            MasterTrigger.Unset();
            pendingStep = Step.None;
            tx.Clear();
            rx.Clear();
            timing = filter = flags = interrupts = txWater = rxWater = match = timeout = highSpeedTiming = 0;
            timedOutLines = 0;
            externalBusBusy = masterInitialIdlePending = masterPinBusFreePending = false;
            ResetBusLines();
            ResetTarget();
            UpdateSignals();
        }

        public uint ReadDoubleWord(long offset)
        {
            var timedCpu = PrepareAccess(offset);
            switch(offset)
            {
                case Control: return control;
                case Clock: return timing;
                case Filter: return filter;
                case Status: return StatusValue;
                case Interrupts: return interrupts;
                case TxFifo: return FifoSizeField | ((uint)tx.Count << 8) | txWater;
                case RxFifo: return FifoSizeField | ((uint)rx.Count << 8) | rxWater;
                case Data:
                    if(rx.Count == 0)
                    {
                        return Empty;
                    }
                    var transferWasRunning = timedCpu != null && transferTimer.Enabled;
                    var value = rx.Dequeue();
                    var txDmaBecameReady = UpdateMaster(0, watchTxDMA: timedCpu != null);
                    if(timedCpu != null && (txDmaBecameReady || (!transferWasRunning && transferTimer.Enabled)))
                    {
                        // A queued receive can request TX DMA even if a staged byte keeps the RX FIFO full.
                        timedCpu.RequestTranslationBlockRestart(quiet: true);
                    }
                    return value;
                case SlaveData:
                case SlaveReceivedAddress:
                    var targetTimingBeforeRead = timedCpu != null ? CaptureTargetTransferTiming() : default;
                    var targetValue = ReadTargetRegister(offset);
                    RestartAfterTargetAccess(timedCpu, targetTimingBeforeRead);
                    return targetValue;
                case Match: return match;
                case Timeout: return timeout;
                case HighSpeedClock: return highSpeedTiming;
                default: return ReadTargetRegister(offset);
            }
        }

        public void WriteDoubleWord(long offset, uint value) => WriteRegister(offset, value);

        private void WriteRegister(long offset, uint value)
        {
            var timedCpu = PrepareAccess(offset);
            if(clocks.FastBusFrequency(clockIndex) == 0)
            {
                return;
            }
            if(offset >= SlaveControl)
            {
                var targetTimingBeforeWrite = timedCpu != null ? CaptureTargetTransferTiming() : default;
                var dmaBecameReady = WriteTargetRegister(offset, value);
                RestartAfterTargetAccess(timedCpu, targetTimingBeforeWrite, dmaBecameReady);
                return;
            }
            var previousDeadline = timedCpu == null ? UInt128.MaxValue : MasterDeadline;
            var watchMasterDMA = timedCpu != null && (offset is RxFifo or TxFifo or Control) && clocks.FunctionalClockRatio(clockIndex).Frequency != 0;
            var rxDmaWasReady = watchMasterDMA && MasterEnabled && MasterRxDMAReady;
            var txDmaWasReady = watchMasterDMA && MasterEnabled && MasterTxDMAReady;
            switch(offset)
            {
                case Control:
                    var wasEnabled = MasterEnabled;
                    control = value & ControlMask;
                    if(!MasterEnabled)
                    {
                        var preserveTargetFilter = UseTargetLineFilter;
                        masterInitialIdlePending = masterPinBusFreePending = false;
                        EndTransfer(false);
                        CancelStep();
                        MasterTrigger.Unset();
                        masterTriggerTimer.Enabled = false;
                        ResetBusLines(preserveTargetFilter);
                    }
                    else if(!wasEnabled)
                    {
                        // MEN starts bus qualification even when both lines are already high.
                        masterInitialIdlePending = true;
                    }
                    RefreshMasterPadDrive();
                    break;
                case Clock when !MasterEnabled:
                    timing = value & TimingMask;
                    break;
                case Filter when !MasterEnabled:
                    filter = value & FilterMask;
                    break;
                case Status:
                    flags &= ~(value & ClearableFlags);
                    break;
                case Interrupts:
                    interrupts = value & (ClearableFlags | TimeoutFlag | TxReady | RxReady);
                    break;
                case TxFifo:
                    txWater = value & 3;
                    if((value & FifoReset) != 0)
                    {
                        tx.Clear();
                        if(pendingStep == Step.Command || pendingStep == Step.BeforeTargetAck) CancelStep();
                    }
                    break;
                case RxFifo:
                    rxWater = value & 7;
                    if((value & FifoReset) != 0) rx.Clear();
                    break;
                case Data:
                    if(tx.Count < FifoDepth)
                    {
                        tx.Enqueue((ushort)(value & 0xfff));
                    }
                    else
                    {
                        flags |= OperationError;
                    }
                    break;
                case Match:
                    match = value & 0x00ff00ff;
                    break;
                case Timeout:
                    if(((timeout ^ value) & LineLowPeriodMask) != 0)
                    {
                        CancelLineLowTimer();
                    }
                    timeout = value & 0x0fff8fff;
                    break;
                case HighSpeedClock:
                    highSpeedTiming = value & TimingMask;
                    break;
                default:
                    return;
            }
            // A DMA channel can service the raised request synchronously inside UpdateMaster.
            var masterDmaBecameReady = watchMasterDMA && MasterEnabled
                && ((!rxDmaWasReady && MasterRxDMAReady) || (!txDmaWasReady && MasterTxDMAReady));
            UpdateMaster();
            if(timedCpu != null && (masterDmaBecameReady || MasterDeadline < previousDeadline))
            {
                // A transfer, DMA request or line-low timeout can give the machine an earlier deadline.
                timedCpu.RequestTranslationBlockRestart(quiet: true);
            }
        }

        private void UpdateMaster() => UpdateMaster(0);

        private bool UpdateMaster(ulong sourceOffset, bool watchTxDMA = false)
        {
            // Target DMA can access SDATA synchronously while the master's current byte is completing.
            if(completingStep)
            {
                return false;
            }
            var txDmaWasReady = watchTxDMA && MasterTxDMAReady;
            if(pendingReceiveByte.HasValue && rx.Count < FifoDepth)
            {
                rx.Enqueue(pendingReceiveByte.Value);
                pendingReceiveByte = null;
            }
            var (source, divider) = clocks.FunctionalClockRatio(clockIndex);
            var previousDivider = clockDivider;
            clockDivider = divider;
            UpdateBusLineClock(source, previousDivider);
            if(MasterTrigger.IsSet)
            {
                UpdateFunctionalTimer(masterTriggerTimer, source, previousDivider);
            }
            if(startInProgress && PeerListening && transferPeer.TargetTrigger.IsSet)
            {
                UpdateFunctionalTimer(startHoldTimer, source, previousDivider);
            }
            // A scheduled STOP and line qualification continue while an error blocks new commands.
            var commandBlocked = pendingStep is not (Step.AutomaticStop or Step.BusIdle)
                && ((flags & (Nack | ArbitrationLost)) != 0 || OperationErrorBlocksCommand);
            var canRun = MasterEnabled && !commandBlocked && MasterClockCanAdvance();
            if(masterPinPhase is MasterPinPhase.WaitForStop or MasterPinPhase.StopDetected)
            {
                SetFunctionalFrequency(transferTimer, source);
                UpdateMasterPinStop(canRun && source != 0, sourceOffset);
            }
            else if(pendingStep != Step.None)
            {
                UpdateFunctionalTimer(transferTimer, source, previousDivider, canRun);
            }
            else if(source != 0 && (masterInitialIdlePending || canRun))
            {
                SetFunctionalFrequency(transferTimer, source);
                if(masterInitialIdlePending)
                {
                    QualifyIdleBus(sourceOffset);
                }
                if(pendingStep == Step.None && canRun)
                {
                    ScheduleNextCommand(sourceOffset);
                }
            }
            UpdateArbitrationSample(source, canRun);
            UpdateLineLowTimer(source, sourceOffset);
            // Publishing the request can synchronously refill TX and change its readiness.
            var txDmaBecameReady = watchTxDMA && !txDmaWasReady && MasterEnabled && source != 0 && MasterTxDMAReady;
            UpdateSignals();
            return txDmaBecameReady;
        }

        private void ScheduleNextCommand(ulong sourceOffset)
        {
            if(ClockStalled)
            {
                return;
            }
            if(pendingTargetAck.HasValue)
            {
                ScheduleStep(Step.TargetAck, 1, pendingTargetAck.Value.UseHighSpeedTiming, sourceOffset);
                return;
            }
            if(receiveRemaining == 0 && tx.Count > 0)
            {
                var word = tx.Peek();
                var command = Decode(word);
                var isStart = IsStartCommand(command);
                if(isStart && !active && (MasterBusIsBusy || MasterExternalLines != 0))
                {
                    return;
                }
                txUnderflow = false;
                if(IsReceiveCommand(command))
                {
                    // The receive command changes the local controller. Only the returned bytes consume bus clocks.
                    ProcessCommand(tx.Dequeue());
                    if(ClockStalled)
                    {
                        return;
                    }
                }
                else
                {
                    var useHighSpeedTiming = highSpeed || (word & HighSpeedCommandBit) != 0;
                    if(NeedsManualTargetAck(word, command))
                    {
                        ScheduleStep(Step.BeforeTargetAck, 8, !isStart && useHighSpeedTiming, sourceOffset);
                    }
                    else
                    {
                        ScheduleStep(Step.Command, command == Command.Stop ? 1 : 9, useHighSpeedTiming, sourceOffset);
                    }
                    if(isStart && !masterUsesPins)
                    {
                        BeginStart(useHighSpeedTiming, sourceOffset);
                    }
                    return;
                }
            }
            if(receiveRemaining > 0)
            {
                ScheduleStep(Step.ReceiveByte, 9, highSpeed, sourceOffset);
                if(PeerTransferring)
                {
                    // The shift register consumes SDATA before the controller sends ACK or NACK.
                    peerReceiveByte = transferPeer.SendTargetByte();
                    transferPeer.UpdateSignals();
                }
            }
            else if(active && (flags & OperationError) == 0)
            {
                if((control & AutoStop) != 0)
                {
                    ScheduleStep(Step.AutomaticStop, 1, highSpeed, sourceOffset);
                }
                else if(!txUnderflow)
                {
                    txUnderflow = true;
                    flags |= OperationError;
                }
            }
        }

        private void BeginStart(bool useHighSpeedTiming, ulong sourceOffset)
        {
            startInProgress = true;
            if(active)
            {
                PulseMasterTrigger(sourceOffset);
            }
            else
            {
                transferPeer = TargetPeer;
            }
            transferPeer?.ObserveTargetStart(this);
            if(PeerListening && transferPeer.TargetTrigger.IsSet)
            {
                // The first falling SCL edge follows the START hold interval.
                var clockTiming = useHighSpeedTiming ? highSpeedTiming : timing;
                StartTriggerTimer(startHoldTimer, (clockTiming & 0x3f) + 1, sourceOffset);
            }
        }

        private void EndStartHold()
        {
            if(PeerListening)
            {
                transferPeer.TargetTrigger.Unset();
            }
        }

        private void PulseMasterTrigger(ulong sourceOffset)
        {
            StartTriggerTimer(masterTriggerTimer, 1, sourceOffset);
            MasterTrigger.Set();
        }

        private void StartTriggerTimer(YuntuCycleTimer timer, uint dividedCycles, ulong sourceOffset)
        {
            var (source, divider) = clocks.FunctionalClockRatio(clockIndex);
            SetFunctionalFrequency(timer, source);
            StartClockInterval(timer, (ulong)dividedCycles * divider << (int)(filter & 7), sourceOffset);
        }

        private void UpdateFunctionalTimer(YuntuCycleTimer timer, ulong frequency, uint previousDivider, bool canRun = true)
        {
            if(clockDivider != previousDivider)
            {
                // Reclock the remaining whole protocol cycles, independent of the carrier representation.
                var remaining = (timer.Value + previousDivider - 1) / previousDivider;
                timer.RestartPhase();
                timer.SetNextInterval(remaining * clockDivider);
            }
            SetFunctionalFrequency(timer, frequency);
            timer.Enabled = frequency != 0 && canRun;
        }

        private static void SetFunctionalFrequency(YuntuCycleTimer timer, ulong frequency)
        {
            if(frequency != 0 && timer.Frequency != frequency)
            {
                timer.SetFrequency(frequency);
            }
        }

        private static void StartClockInterval(YuntuCycleTimer timer, ulong cycles, ulong sourceOffset)
        {
            if(sourceOffset != 0)
            {
                timer.StartOneShot(cycles, sourceOffset);
            }
            else
            {
                timer.StartOneShot(cycles);
            }
        }

        private bool NeedsManualTargetAck(ushort word, Command command)
        {
            if(MasterOutputOnly)
            {
                return false;
            }
            if(highSpeed)
            {
                // Hs stretches SCL between bytes, after the ninth clock.
                return false;
            }
            var addressByte = (byte)word;
            if(command == Command.Transmit)
            {
                if(addressPrefix >= 0)
                {
                    var address = addressPrefix | addressByte;
                    return transferPeer?.ManualAcknowledgement == true
                        && transferPeer.WillMatchTenBitTargetAddress(address, address) && FindTenBitTarget(address) == null;
                }
                return PeerTransferring && !reading && transferPeer.ManualAcknowledgement;
            }
            var peer = active ? transferPeer : TargetPeer;
            if(command == Command.Start && IsTenBitHeader(addressByte))
            {
                return (addressByte & 1) != 0 && PeerSelected && peer.ManualAcknowledgement
                    && MatchesSelectedTenBitPrefix(addressByte)
                    && peer.WillMatchTenBitTargetAddress(tenBitAddress, tenBitAddress);
            }
            return (command == Command.Start || command == Command.StartNack)
                && !IsHighSpeedControllerCode(addressByte)
                && peer?.ManualAcknowledgement == true && peer.WillMatchTargetAddress(addressByte)
                && !TryGetByAddress(addressByte >> 1, out _);
        }

        private void ScheduleStep(Step step, int sclPeriods, bool useHighSpeedTiming, ulong sourceOffset = 0)
        {
            if(TryScheduleMasterPinStep(step, useHighSpeedTiming, sourceOffset))
            {
                return;
            }
            var periods = useHighSpeedTiming ? highSpeedTiming : timing;
            var high = (periods >> 24) & 0x3f;
            var low = (periods >> 16) & 0x3f;
            var divider = (int)(filter & 7);
            var sclFilterCycles = (filter >> 24) & 0xf;
            // The ME0 SDK truncates normal-mode overhead to divided clocks. The virtual lines have no rise delay.
            var overhead = useHighSpeedTiming ? 0 : (2 + sclFilterCycles) >> divider;
            var cyclesPerPeriod = (ulong)(high + low + 2 + overhead) << divider;
            sclPeriodCycles = cyclesPerPeriod;
            sclHighCycles = (ulong)(high + 1) << divider;
            sclCyclesAfterSample = (ulong)((high + 2) / 2) << divider;
            ScheduleStep(step, cyclesPerPeriod * (ulong)sclPeriods, sourceOffset);
        }

        private void ScheduleStep(Step step, ulong cycles, ulong sourceOffset = 0)
        {
            pendingStep = step;
            StartClockInterval(transferTimer, cycles * clockDivider, sourceOffset);
        }

        private void CancelStep()
        {
            pendingStep = Step.None;
            transferTimer.Enabled = false;
            if(masterUsesPins)
            {
                CancelMasterPinStep();
            }
            if(!startInProgress)
            {
                return;
            }
            startHoldTimer.Enabled = false;
            startInProgress = false;
            if(active)
            {
                if(PeerListening)
                {
                    transferPeer.UpdateSignals();
                }
                return;
            }
            if(PeerListening)
            {
                transferPeer.FinishTargetTransfer(false);
            }
            transferPeer = null;
        }

        private void CompleteStep()
        {
            var sourceOffset = transferTimer.CycleOffset;
            CompleteStep((MasterExternalLines & DataLine) != 0, sourceOffset);
            UpdateMaster(sourceOffset);
        }

        private void CompleteStep(bool dataLow, ulong sourceOffset)
        {
            completingStep = true;
            try
            {
                if(masterPinPhase != MasterPinPhase.None && AdvanceMasterPinStep(dataLow, sourceOffset))
                {
                    return;
                }
                if(!masterUsesPins && dataLow && !highSpeed && !MasterPushPull
                    && (pendingStep == Step.AutomaticStop
                        || (pendingStep == Step.Command && tx.TryPeek(out var word) && Decode(word) == Command.Stop)))
                {
                    // A standard STOP must release SDA high, including when the bus clocks are modeled in aggregate.
                    LoseArbitration(busBusy: true);
                    return;
                }
                var completedStep = pendingStep;
                pendingStep = Step.None;
                CommitStep(completedStep, dataLow, sourceOffset);
                masterPinAcknowledge = null;
            }
            finally
            {
                completingStep = false;
            }
        }

        private void CommitStep(Step completedStep, bool dataLow, ulong sourceOffset)
        {
            switch(completedStep)
            {
            case Step.ReceiveByte:
                CompleteReceiveByte();
                break;
            case Step.Command:
                ProcessCommand(tx.Dequeue(), sourceOffset: sourceOffset);
                break;
            case Step.BeforeTargetAck:
                ProcessCommand(tx.Dequeue(), deferAck: true);
                break;
            case Step.TargetAck:
                var acknowledgement = pendingTargetAck.Value;
                pendingTargetAck = null;
                // An open-drain ACK is sampled on the ninth clock, after any external SCL hold.
                var peer = PeerSelected ? transferPeer : null;
                var targetAcknowledged = peer == null ? acknowledgement.FallbackAck : !peer.targetNack;
                if(dataLow && peer != null && !targetAcknowledged)
                {
                    peer.MarkTargetArbitrationLost();
                    peer.UpdateSignals();
                }
                CheckAcknowledgement(dataLow || targetAcknowledged, acknowledgement.ExpectNack, tenBitSelection: acknowledgement.TenBitSelection);
                break;
            case Step.AutomaticStop:
                Stop(sourceOffset);
                break;
            case Step.BusIdle:
                masterInitialIdlePending = masterPinBusFreePending = false;
                break;
            }
        }

        private void CompleteReceiveByte()
        {
            var value = ReadShiftedByte();
            if(PeerSelected && peerReceiveByte.HasValue)
            {
                transferPeer.SampleControllerAck(AcknowledgesReceivedByte);
            }
            peerReceiveByte = null;
            receiveRemaining--;
            Receive(value);
        }

        private byte ReadShiftedByte()
            => masterUsesPins ? masterPinReceiveByte
                : peerReceiveByte ?? (PeerSelected ? byte.MaxValue : ReadAttachedDeviceByte());

        private void ReleasePeerReceiveData()
        {
            if(pendingStep != Step.ReceiveByte || peerReceiveByte is not { } value)
            {
                return;
            }

            // Count back from the ACK sample. Only the bits not sampled yet see released SDA.
            var remaining = transferTimer.Value;
            var afterAckSample = sclCyclesAfterSample * clockDivider;
            var unsampledBits = remaining <= afterAckSample ? 0 : Math.Min((ulong)DataBits,
                (remaining - afterAckSample - 1) / (sclPeriodCycles * clockDivider));
            peerReceiveByte = (byte)(value | ((1u << (int)unsampledBits) - 1));
        }

        private byte ReadAttachedDeviceByte()
        {
            // Native Renode targets return a whole response. Start that read when its first byte reaches the bus.
            receiveData ??= target?.Read(receiveRemaining) ?? Array.Empty<byte>();
            var index = receiveIndexInCommand++;
            return index < receiveData.Length ? receiveData[index] : byte.MaxValue;
        }

        private void ProcessCommand(ushort word, bool deferAck = false, ulong sourceOffset = 0)
        {
            var value = (byte)word;
            var command = Decode(word);
            var useHighSpeedTiming = (word & HighSpeedCommandBit) != 0;
            switch(command)
            {
                case Command.Start:
                case Command.StartHighSpeed:
                case Command.StartNack:
                case Command.StartNackHighSpeed:
                    Start(value, command == Command.StartNack || command == Command.StartNackHighSpeed,
                        command == Command.StartHighSpeed || command == Command.StartNackHighSpeed, deferAck);
                    break;
                case Command.Stop:
                    if(active) Stop(sourceOffset);
                    break;
                case Command.Transmit:
                    if(addressPrefix >= 0)
                    {
                        var address = addressPrefix | value;
                        var selected = FindTenBitTarget(address);
                        var acknowledgedByPeer = selected == null && PeerCanMatchAddress
                            && transferPeer.AcceptTargetAddress((ushort)(address << 1), tenBit: true);
                        addressPrefix = -1;
                        SelectTarget(selected, false, acknowledgedByPeer, deferAck, useHighSpeedTiming, tenBitSelection: address);
                    }
                    else if(active && !reading)
                    {
                        if(masterUsesPins)
                        {
                            CheckAcknowledgement(false, false);
                        }
                        else if(PeerTransferring)
                        {
                            CheckAcknowledgement(transferPeer.ReceiveTargetByte(value), false, deferAck, useHighSpeedTiming);
                        }
                        else if(deferAck)
                        {
                            CheckAcknowledgement(false, false, deferAck: true, useHighSpeedTiming: useHighSpeedTiming);
                        }
                        else if(!PeerSelected)
                        {
                            outgoing.Add(value);
                        }
                    }
                    else
                    {
                        flags |= OperationError;
                    }
                    break;
                case Command.Receive:
                case Command.ReceiveDiscard:
                    if(!active || !reading || MasterOutputOnly)
                    {
                        flags |= OperationError;
                        break;
                    }
                    discardReceive = command == Command.ReceiveDiscard;
                    receiveRemaining = value + 1;
                    receiveIndexInCommand = 0;
                    receiveData = null;
                    break;
                default:
                    flags |= OperationError;
                    break;
            }
        }

        private void Start(byte addressByte, bool expectNack, bool highSpeed, bool deferAck)
        {
            FlushWrites();
            var peerPreviouslySelected = PeerSelected;
            if(PeerListening)
            {
                transferPeer.targetSelected = false;
                transferPeer.UpdateSignals();
            }
            startInProgress = false;
            active = true;
            this.highSpeed |= highSpeed;
            reading = (addressByte & 1) != 0;
            receiveIndex = 0;
            addressPrefix = -1;
            if(MasterOutputOnly && reading)
            {
                tenBitAddress = -1;
                SelectTarget(null, expectNack);
                return;
            }
            if(IsHighSpeedControllerCode(addressByte))
            {
                if(!this.highSpeed && PeerCanMatchAddress)
                {
                    transferPeer.targetHighSpeed = transferPeer.TargetHighSpeedEnabled;
                }
                tenBitAddress = -1;
                SelectTarget(null, expectNack, deferAck: deferAck);
                return;
            }
            if(!IsTenBitHeader(addressByte) || expectNack)
            {
                tenBitAddress = -1;
                TryGetByAddress(addressByte >> 1, out var selected);
                var acknowledgedByPeer = selected == null && PeerCanMatchAddress && transferPeer.AcceptTargetAddress(addressByte);
                SelectTarget(selected, expectNack, acknowledgedByPeer, deferAck);
                return;
            }
            if(reading)
            {
                var prefixMatches = MatchesSelectedTenBitPrefix(addressByte);
                var selected = prefixMatches ? target : null;
                var acknowledgedByPeer = prefixMatches && peerPreviouslySelected && PeerCanMatchAddress
                    && transferPeer.AcceptTargetAddress((ushort)((tenBitAddress << 1) | 1), tenBit: true);
                SelectTarget(selected, false, acknowledgedByPeer, deferAck, tenBitSelection: tenBitAddress);
                return;
            }
            var prefix = TenBitPrefix(addressByte);
            addressPrefix = prefix;
            tenBitAddress = -1;
            // Every 10-bit target in the prefix group can acknowledge the first address byte.
            var peerHasPrefix = PeerCanMatchAddress && transferPeer.WillMatchTenBitTargetAddress(prefix, prefix | 0xff);
            CheckAcknowledgement(peerHasPrefix || HasTenBitPrefix(prefix), false);
        }

        private bool MatchesSelectedTenBitPrefix(byte addressByte)
            => tenBitAddress >= 0 && (tenBitAddress & TenBitPrefixMask) == TenBitPrefix(addressByte);

        private static bool IsTenBitHeader(byte addressByte) => (addressByte & 0xf8) == 0xf0;
        private static bool IsHighSpeedControllerCode(byte addressByte) => (addressByte & 0xf8) == 0x08;
        private static int TenBitPrefix(byte addressByte) => (addressByte & 6) << 7;

        private II2CPeripheral FindTenBitTarget(int address)
        {
            if(TryGetByAddress(TenBitRegistration | address, out var selected))
            {
                return selected;
            }
            return address > SevenBitAddressMask && TryGetByAddress(address, out selected) ? selected : null;
        }

        private bool HasTenBitPrefix(int prefix)
        {
            foreach(var address in ChildCollection.Keys)
            {
                var tenBit = (address & ~TenBitAddressMask) == TenBitRegistration
                    || (address > SevenBitAddressMask && address <= TenBitAddressMask);
                if(tenBit && (address & TenBitPrefixMask) == prefix)
                {
                    return true;
                }
            }
            return false;
        }

        private void SelectTarget(II2CPeripheral selected, bool expectNack, bool acknowledgedByPeer = false,
            bool deferAck = false, bool useHighSpeedTiming = false, int? tenBitSelection = null)
        {
            if(target != selected)
            {
                target?.FinishTransmission();
                target = selected;
            }
            CheckAcknowledgement(selected != null || acknowledgedByPeer, expectNack, deferAck, useHighSpeedTiming, tenBitSelection);
        }

        private void CheckAcknowledgement(bool acknowledged, bool expectNack, bool deferAck = false, bool useHighSpeedTiming = false,
            int? tenBitSelection = null)
        {
            acknowledged = masterPinAcknowledge ?? acknowledged;
            if(deferAck)
            {
                pendingTargetAck = (expectNack, !PeerSelected && acknowledged, highSpeed || useHighSpeedTiming, tenBitSelection);
                if(PeerSelected)
                {
                    transferPeer.RequestTargetAck();
                }
                return;
            }
            if(tenBitSelection.HasValue)
            {
                tenBitAddress = acknowledged ? tenBitSelection.Value : -1;
            }
            if(!acknowledged && PeerSelected)
            {
                transferPeer.targetReadEnded = true;
                transferPeer.UpdateSignals();
            }
            if(acknowledged == expectNack && (control & IgnoreAck) == 0)
            {
                flags |= Nack;
                ScheduleStep(Step.AutomaticStop, 1, highSpeed);
            }
        }

        private void Receive(byte value)
        {
            if(discardReceive)
            {
                return;
            }
            var first = (byte)match;
            var second = (byte)(match >> 16);
            var matchMode = (control >> 16) & 7;
            bool isMatch;
            switch(matchMode)
            {
                case 2: isMatch = receiveIndex == 0 && (value == first || value == second); break;
                case 3: isMatch = value == first || value == second; break;
                case 4: isMatch = receiveIndex == 1 && previous == first && value == second; break;
                case 5: isMatch = receiveIndex > 0 && previous == first && value == second; break;
                case 6: isMatch = receiveIndex == 0 && (value & second) == first; break;
                case 7: isMatch = (value & second) == first; break;
                default: isMatch = false; break;
            }
            if(isMatch)
            {
                flags |= MatchFlag;
            }
            if(StoreReceivedData)
            {
                if(rx.Count < FifoDepth)
                {
                    rx.Enqueue(value);
                }
                else
                {
                    // RDMO can find a match while it is clocking bytes past a full FIFO.
                    pendingReceiveByte = value;
                }
            }
            previous = value;
            receiveIndex++;
        }

        private void FlushWrites()
        {
            if(outgoing.Count != 0)
            {
                target?.Write(outgoing.ToArray());
                outgoing.Clear();
            }
        }

        private void Stop(ulong sourceOffset)
        {
            // A low input may cancel the timer before the post-STOP interval qualifies.
            masterPinBusFreePending = masterUsesPins;
            EndTransfer(true);
            flags |= StopFlag;
            QualifyIdleBus(sourceOffset);
            PulseMasterTrigger(sourceOffset);
        }

        private void QualifyIdleBus(ulong sourceOffset = 0)
        {
            if(!MasterEnabled || MasterBusIsBusy || MasterExternalLines != 0 || pendingStep != Step.None)
            {
                return;
            }
            var minimumBusFreeCycles = masterPinBusFreePending ? ((timing >> 16) & 0x3f) + 1 : 0;
            var idleCycles = Math.Max((timeout >> 16) & 0xfff, minimumBusFreeCycles) << (int)(filter & 7);
            if(idleCycles != 0)
            {
                ScheduleStep(Step.BusIdle, (ulong)idleCycles, sourceOffset);
            }
            else
            {
                masterInitialIdlePending = false;
            }
        }

        private void EndTransfer(bool commitWrites, bool finishAttachedTransfer = true)
        {
            startHoldTimer.Enabled = false;
            if(commitWrites) FlushWrites();
            outgoing.Clear();
            if(finishAttachedTransfer)
            {
                target?.FinishTransmission();
            }
            target = null;
            if(PeerListening)
            {
                transferPeer.FinishTargetTransfer(commitWrites && finishAttachedTransfer);
            }
            transferPeer = null;
            pendingTargetAck = null;
            active = startInProgress = reading = highSpeed = txUnderflow = false;
            receiveRemaining = 0;
            receiveData = null;
            pendingReceiveByte = peerReceiveByte = null;
            addressPrefix = tenBitAddress = -1;
            ResetMasterPinTransfer();
        }

        private void UpdateSignals()
        {
            var enabled = MasterEnabled && clocks.FunctionalClockRatio(clockIndex).Frequency != 0;
            var status = StatusValue;
            var slaveStatus = SlaveStatusValue;
            MasterIRQ.Set(enabled && (status & interrupts) != 0);
            SlaveIRQ.Set(TargetEnabled && (slaveStatus & targetInterrupts) != 0);
            // MCTRL DMA thresholds also request an empty TX FIFO or a full RX FIFO.
            var targetRequests = TargetDMARequests(slaveStatus);
            var txLevel = (enabled && MasterTxDMAReady) || (targetRequests & TxReady) != 0;
            var rxLevel = (enabled && MasterRxDMAReady) || (targetRequests & RxReady) != 0;
            dma.SetRequests(txRequest, txLevel, rxRequest, rxLevel);
        }

        private void SyncTime()
        {
            if(machine.GetSystemBus(this).TryGetCurrentCPU(out var cpu)) cpu.SyncTime();
        }

        private TargetTransferTiming CaptureTargetTransferTiming()
        {
            var peer = targetController;
            return new TargetTransferTiming(TargetPadClockLow, GetTimerDeadline(pinTargetTimer), peer,
                peer?.MasterDeadline ?? UInt128.MaxValue);
        }

        private void RestartAfterTargetAccess(YuntuCortexM cpu, TargetTransferTiming previous, bool dmaBecameReady = false)
        {
            if(cpu != null && (dmaBecameReady || (previous.ClockWasLow && !TargetPadClockLow)
                || GetTimerDeadline(pinTargetTimer) < previous.PinDeadline
                || (previous.Peer is { } peer && peer.MasterDeadline < previous.PeerDeadline)))
            {
                cpu.RequestTranslationBlockRestart(quiet: true);
            }
        }

        // A target can hold SCL and arm the master's timeout while a byte is already scheduled.
        private UInt128 MasterDeadline => UInt128.Min(GetTimerDeadline(transferTimer), GetTimerDeadline(lineLowTimer));

        private readonly record struct TargetTransferTiming(bool ClockWasLow, UInt128 PinDeadline, YuntuI2C Peer, UInt128 PeerDeadline);

        private UInt128 GetTimerDeadline(YuntuCycleTimer timer)
        {
            if(!timer.Enabled)
            {
                return UInt128.MaxValue;
            }
            var frequency = timer.Frequency / timer.Divider;
            var remaining = (UInt128)timer.Value * TimeInterval.TicksPerSecond;
            var phase = timer.CyclePhase;
            var ticks = remaining > phase ? (remaining - phase + frequency - 1) / frequency : 0u;
            return machine.ClockSource.CurrentValue.Ticks + ticks;
        }

        private static Command Decode(ushort word)
            => (word & ~0xff) == HighSpeedCommandBit ? Command.Transmit : (Command)(word >> 8);
        private static bool IsStartCommand(Command command)
            => command is Command.Start or Command.StartNack or Command.StartHighSpeed or Command.StartNackHighSpeed;
        private static bool IsReceiveCommand(Command command) => command is Command.Receive or Command.ReceiveDiscard;
        private bool MasterEnabled => (control & 1) != 0;
        private bool MasterTxDMAReady => (control & TxDmaEnable) != 0 && (tx.Count == 0 || tx.Count < txWater);
        private bool MasterRxDMAReady => (control & RxDmaEnable) != 0 && (rx.Count == FifoDepth || rx.Count > rxWater);
        private bool MasterPushPull => (control & PushPull) != 0;
        private bool MasterOutputOnly => (control & MasterPinConfigMask) == MasterPinConfigMask;
        private uint MasterExternalLines => MasterOutputOnly ? 0 : externalLines;
        private bool MasterBusIsBusy => MasterOutputOnly ? active || startInProgress : BusIsBusy;
        private bool BusIsBusy => active || startInProgress || targetBusBusy || externalBusBusy;
        private bool PeerListening => transferPeer?.targetController == this;
        private bool PeerSelected => PeerListening && transferPeer.targetSelected;
        private bool PeerTransferring => PeerSelected && !transferPeer.targetReadEnded;
        private bool PeerCanMatchAddress => PeerListening && transferPeer.targetObservedStart && (!highSpeed || transferPeer.targetHighSpeed);
        private bool AcknowledgesReceivedByte
            => receiveRemaining > 1 || (tx.TryPeek(out var word) && IsReceiveCommand(Decode(word)));
        private bool StoreReceivedData => !discardReceive && ((control & MatchOnly) == 0 || (flags & MatchFlag) != 0);
        private bool ClockStalled => pendingReceiveByte.HasValue
            || (receiveRemaining > 0 && StoreReceivedData && rx.Count >= FifoDepth)
            || TxUnderflowStalled || TargetClockStalled;
        // The SDK abort resets both FIFOs and queues STOP without clearing OPERRIF.
        private bool OperationErrorBlocksCommand => (flags & OperationError) != 0
            && !(active && receiveRemaining == 0 && !pendingTargetAck.HasValue
                && pendingStep is (Step.None or Step.Command) && tx.TryPeek(out var word) && Decode(word) == Command.Stop);
        private bool TxUnderflowStalled => txUnderflow
            && (OperationErrorBlocksCommand || (tx.Count == 0 && (control & AutoStop) == 0));
        private bool TargetClockStalled
        {
            get
            {
                if(MasterOutputOnly || !PeerTransferring)
                {
                    return false;
                }
                if(transferPeer.AddressStalled)
                {
                    return true;
                }
                if(pendingTargetAck.HasValue)
                {
                    return transferPeer.AcknowledgementStalled;
                }
                // A target can hold SCL at a byte boundary before the master starts its next command.
                return reading ? pendingStep == Step.None && transferPeer.TransmitStalled
                    : pendingStep != Step.AutomaticStop && transferPeer.ReceiveStalled;
            }
        }
        private uint StatusValue => flags | (timedOutLines != 0 ? TimeoutFlag : 0) | (tx.Count <= txWater ? TxReady : 0) |
            (rx.Count > rxWater ? RxReady : 0) | (MasterBusIsBusy || masterInitialIdlePending ? BusBusy : 0)
            | (pendingTargetAck.HasValue || pendingStep is not (Step.None or Step.BusIdle)
                ? MasterActive : 0);

        private enum Step
        {
            None, Command, ReceiveByte, AutomaticStop, BusIdle, BeforeTargetAck, TargetAck,
        }

        private enum Command : byte
        {
            Transmit = 0, Start = 1, Stop = 2, StartNack = 3, Receive = 4, ReceiveDiscard = 6,
            StartHighSpeed = 9, StartNackHighSpeed = 11,
        }

        private const int Control = 0x0, Clock = 0x4, Filter = 0x8, Status = 0xc, Interrupts = 0x10;
        private const int TxFifo = 0x14, RxFifo = 0x18, Data = 0x1c, Match = 0x20, Timeout = 0x24, HighSpeedClock = 0x28;
        private const uint ControlMask = 0x3207c301, TimingMask = 0x3f3f3f3f, FilterMask = 0x0f0f0007;
        private const uint FifoReset = 1 << 15, FifoSizeField = 2 << 24, Empty = 1 << 16;
        private const int FifoDepth = 4;
        private const ushort HighSpeedCommandBit = 1 << 11;
        // Like Linux I2C, 0xA000..0xA3FF distinguishes 10-bit registrations from 7-bit addresses.
        private const int SevenBitAddressMask = 0x7f, TenBitAddressMask = 0x3ff, TenBitPrefixMask = 0x300;
        private const int TenBitRegistration = 0xa000;
        private const uint RxReady = 1, TxReady = 2, StopFlag = 1 << 4, Nack = 1 << 6, ArbitrationLost = 1 << 7;
        private const uint TimeoutFlag = 1 << 8, MatchFlag = 1 << 9, OperationError = 1 << 11;
        private const uint ClearableFlags = StopFlag | MatchFlag | Nack | ArbitrationLost | OperationError;
        private const uint BusBusy = 1 << 16, MasterActive = 1 << 17;
        private const uint PushPull = 1u << 8, OutputOnly = 1u << 9, MasterPinConfigMask = PushPull | OutputOnly;
        private const uint TxDmaEnable = 1 << 29, RxDmaEnable = 1 << 28, MatchOnly = 1 << 25;
        private const uint IgnoreAck = 1 << 15, AutoStop = 1 << 14;

        private readonly YuntuIPC clocks;
        private readonly int clockIndex, rxRequest, txRequest;
        private readonly YuntuDMA dma;
        private readonly YuntuCycleTimer transferTimer, masterTriggerTimer, startHoldTimer;
        private readonly Queue<ushort> tx = new Queue<ushort>();
        private readonly Queue<byte> rx = new Queue<byte>();
        private readonly List<byte> outgoing = new List<byte>();
        private II2CPeripheral target;
        private YuntuI2C transferPeer;
        private (bool ExpectNack, bool FallbackAck, bool UseHighSpeedTiming, int? TenBitSelection)? pendingTargetAck;
        private uint control, timing, filter, flags, interrupts, txWater, rxWater, match, timeout, highSpeedTiming;
        private uint clockDivider = 1;
        private Step pendingStep;
        private bool completingStep;
        private bool masterInitialIdlePending, masterPinBusFreePending;
        private bool active, startInProgress, highSpeed, reading, discardReceive, txUnderflow;
        private int addressPrefix = -1, tenBitAddress = -1, receiveRemaining, receiveIndex;
        private int receiveIndexInCommand;
        private byte previous;
        private byte? pendingReceiveByte, peerReceiveByte;
        private byte[] receiveData;
    }
}
