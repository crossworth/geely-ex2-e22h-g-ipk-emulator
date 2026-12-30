using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.DMA;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;
using Antmicro.Renode.Utilities;

namespace Antmicro.Renode.Peripherals.SPI
{
    public sealed class YuntuSPI : SimpleContainer<ISPIPeripheral>, IDoubleWordPeripheral, IWordPeripheral, IBytePeripheral,
        IKnownSize, ISPIPeripheral
    {
        public YuntuSPI(IMachine machine, YuntuDMA dma, int rxRequest, int txRequest, YuntuIPC clocks, int clockIndex,
            YuntuSPIPads pads, int instance)
            : base(machine)
        {
            this.dma = dma;
            this.rxRequest = rxRequest;
            this.txRequest = txRequest;
            this.clocks = clocks;
            this.clockIndex = clockIndex;
            this.pads = pads;
            this.instance = instance;
            pads.RoutingChanged += OnPadRoutingChanged;
            pads.SlaveInputsChanged += OnSlavePadInputsChanged;
            masterTimer = new YuntuCycleTimer(machine.ClockSource, this, "SPI master", 1, workMode: WorkMode.OneShot);
            masterTimer.LimitReached += AdvanceMaster;
            receiveTriggerTimer = new YuntuCycleTimer(machine.ClockSource, this, "SPI RX data trigger", 1, workMode: WorkMode.OneShot);
            receiveTriggerTimer.LimitReached += EndReceiveTrigger;
            clocks.Connect(clockIndex, UpdateTransfers, Reset);
            Reset();
        }

        public long Size => 0x28;
        public GPIO IRQ { get; } = new GPIO();
        // FRAME asserts on PCS release and stays high until the next selection.
        public GPIO FrameTrigger { get; } = new GPIO();
        public GPIO ReceiveDataTrigger { get; } = new GPIO();

        public override void Dispose()
        {
            pads.RoutingChanged -= OnPadRoutingChanged;
            pads.SlaveInputsChanged -= OnSlavePadInputsChanged;
            base.Dispose();
        }

        public override void Reset()
        {
            if(selected && !slaveSelectedOnPads)
            {
                // Stop RX before the host collects earlier MISO samples, keeping the pin routing intact.
                control &= ~Enable;
                TimedSlaveChanging?.Invoke();
            }
            control = 0;
            lastPadSymbol = null;
            StopMaster();
            masterTimer.Reset();
            receiveTriggerTimer.Reset();
            FrameTrigger.Unset();
            ReceiveDataTrigger.Unset();
            clock = flags = interrupts = match0 = match1 = txWater = rxWater = 0;
            configuration = 31;
            ClearSlaveSelection();
            receivedWords = 0;
            previousReceived = 0;
            tx.Clear();
            rx.Clear();
            RefreshMasterChipSelects();
            RefreshMasterClockOutput();
            RefreshIdleDataOutput();
            UpdateSignals();
        }

        public byte Transmit(byte value) => slaveSelectedOnPads ? byte.MaxValue : TransmitBits(value, 8, 1);

        internal byte TransmitOnChipSelect(byte value, int bits, int pcs, bool selectHigh, TimeInterval? clockPeriod)
            => MatchesChipSelect(pcs, selectHigh) && (!clockPeriod.HasValue || slaveWordBits != 0)
                ? TransmitBits(value, bits, 1, clockPeriod is { } period ? (TimeInterval.TicksPerSecond, period.Ticks) : null)
                : byte.MaxValue;

        internal event Action TimedSlaveClockChanged;
        internal event Action TimedSlaveChanging;
        internal bool HostSlaveClockRunning => SlaveEnabled;
        internal uint SlaveSelectionGeneration => slaveSelectionGeneration;

        internal bool HostOutputLow(int pcs, bool selectHigh, uint? preparedSelection)
        {
            if(!selected || !MatchesChipSelect(pcs, selectHigh) || OutputUsesSIN || (configuration & MaskTransmit) != 0)
            {
                return false;
            }
            // The host can keep sampling PD6 while the slave clock is stopped.
            if(preparedSelection == slaveSelectionGeneration && slaveWordBits != 0)
            {
                var shift = PadSymbolShift(slaveWordOffset, slaveWordBits, 1);
                return (slaveTransmitWord & (1u << shift)) == 0;
            }
            return lastPadSymbol?.Data == 0;
        }

        internal byte CommitClockedSlaveBits(byte value, int count, int pcs, bool selectHigh, TimeInterval clockPeriod)
        {
            // Only retire bits of an existing word. The bridge may be committing a prefix after the clock stopped.
            if(count is < 1 or > 8 || count > slaveWordBits - slaveWordOffset || !selected || !MatchesChipSelect(pcs, selectHigh))
            {
                return byte.MaxValue;
            }
            if(!SlaveConfigured)
            {
                // During reset the shifter is read-only until the host callback returns.
                var shift = PadSymbolShift(slaveWordOffset, slaveWordBits, count);
                return (byte)(OrderPadSymbol(slaveTransmitWord >> shift, count) << (8 - count));
            }
            return TransmitBits(value, count, 1, (TimeInterval.TicksPerSecond, clockPeriod.Ticks), alreadyClocked: true);
        }

        internal void SelectTimedSlave(int pcs, bool selectHigh)
        {
            if(selected || !SlaveEnabled || AutomaticSlaveSelect || !MatchesChipSelect(pcs, selectHigh)
                || DataLanes != 1 || !IsFrameValid((int)(configuration & FrameSizeMask) + 1, 1)) return;
            // Manual PCS starts the selection. Only the leading clock edge consumes TX.
            BeginSlaveSelection();
        }

        internal int LatchOnChipSelect(int pcs, bool selectHigh, int availableBits)
        {
            var selection = slaveSelectionGeneration;
            var startWord = slaveWordBits == 0;
            if(!MatchesChipSelect(pcs, selectHigh) || !PrepareSlaveWord(1))
            {
                return 0;
            }
            if(startWord)
            {
                UpdateSignals();
            }
            return selection == slaveSelectionGeneration ? Math.Min(availableBits, slaveWordBits - slaveWordOffset) : 0;
        }

        private bool MatchesChipSelect(int pcs, bool selectHigh)
            => !slaveSelectedOnPads && ChipSelect(configuration) == pcs && IsChipSelectPin(pcs) && IsChipSelectActiveHigh(pcs) == selectHigh;

        public void FinishTransmission()
        {
            if(!slaveSelectedOnPads) FinishSlaveSelection();
        }

        private bool FinishSlaveSelection(bool completed = true)
        {
            if(!selected) return false;
            var wasSelectedOnPads = slaveSelectedOnPads;
            ClearSlaveSelection();
            // A gated first clock in the next selection must not expose a released MISO bit.
            if((control & DataHighImpedance) != 0) lastPadSymbol = null;
            var selection = slaveSelectionGeneration;
            // A FRAME consumer can assert PCS for a new selection without a reset.
            bool StillReleased() => selection == slaveSelectionGeneration && !selected;
            if(wasSelectedOnPads) RefreshIdleDataOutput();
            else UpdateIdleDataOutput();
            if(!StillReleased()) return false;
            if(completed && SlaveEnabled)
            {
                flags |= TransferComplete;
                FrameTrigger.Set();
                // Reasserting PCS leaves TCIF pending even before the next SCK edge.
                if(selection != slaveSelectionGeneration) return false;
            }
            UpdateSignals();
            return StillReleased();
        }

        public void SynchronizeTimedAccesses() => YuntuCortexM.InstallTimedAccessHooks(machine, this, GetTimedAccess,
            _ => SysbusAccessWidth.Byte | SysbusAccessWidth.Word);

        private static Access GetTimedAccess(long offset) => offset switch
        {
            Control or Configuration or Status or Interrupts or TransmitFifo or ReceiveFifo or Data => Access.ReadAndWrite,
            Clock or Match0 or Match1 => Access.Write,
            _ => 0,
        };

        private YuntuCortexM PrepareAccess(long offset, Access access)
        {
            var cpu = (GetTimedAccess(offset) & access) != 0 ? YuntuCortexM.SyncTimedAccess(machine.GetSystemBus(this)) : null;
            clocks.CheckGuestBusClockAccess(this, clockIndex);
            return cpu;
        }

        public uint ReadDoubleWord(long offset) => ReadRegister(offset, PrepareAccess(offset, Access.Read));

        private uint ReadRegister(long offset, YuntuCortexM timedCpu)
        {
            switch(offset)
            {
                case Control: return control;
                case Configuration: return configuration;
                case Clock: return clock;
                case Status: return StatusValue;
                case Interrupts: return interrupts;
                case Match0: return match0;
                case Match1: return match1;
                case TransmitFifo: return FifoSizeField | ((uint)tx.Count << 8) | txWater;
                case ReceiveFifo: return FifoSizeField | ((uint)rx.Count << 8) | rxWater;
                case Data:
                    var resumeMaster = MasterConfigured && masterPhase == MasterPhase.Idle && rx.Count == FifoDepth;
                    var value = rx.TryDequeue(out var received) ? received.Value : 0;
                    if(resumeMaster)
                    {
                        var masterWasRunning = timedCpu != null && masterTimer.Enabled;
                        var txDMAWasReady = timedCpu != null && TransmitDmaReady;
                        var txDMARequested = UpdateTransfers(0);
                        if(timedCpu is { SupportsMMIOPrefixSync: true } && ((!masterWasRunning && masterTimer.Enabled) || (!txDMAWasReady && txDMARequested)))
                        {
                            // Moving the queued word to a blocked shifter can still start DMA.
                            timedCpu.RequestTranslationBlockRestart(quiet: true);
                        }
                    }
                    else
                    {
                        UpdateSignals();
                    }
                    return value;
                default: return 0;
            }
        }

        public void WriteDoubleWord(long offset, uint value)
            => WriteRegister(offset, value, PrepareAccess(offset, Access.Write));

        private void WriteRegister(long offset, uint value, YuntuCortexM timedCpu)
        {
            if(clocks.IsResetAsserted(clockIndex)) return;
            var masterWasRunning = timedCpu != null && masterTimer.Enabled;
            var admitsSlaveDma = false;
            switch(offset)
            {
                case Control:
                    var previousSlaveDma = SlaveConfigured ? control & DmaEnableMask : 0;
                    // The ME0 SDK requires disabling SPI before changing the bus role or PCS polarity.
                    if((control & Enable) != 0)
                    {
                        const uint protectedFields = MasterMode | ChipSelectPolarityMask;
                        value = (value & ~protectedFields) | (control & protectedFields);
                    }
                    if(SlaveConfigured && ((control ^ value) & (Enable | InputOnSOUT | OutputOnSIN)) != 0)
                    {
                        // Retire host samples using the old routing before changing PINCFG or clearing the shifter.
                        TimedSlaveChanging?.Invoke();
                    }
                    var changed = control ^ value;
                    control = value;
                    admitsSlaveDma = SlaveConfigured && (control & DmaEnableMask & ~previousSlaveDma) != 0;
                    if((changed & (Enable | MasterMode)) != 0)
                    {
                        lastPadSymbol = null;
                        receiveTriggerTimer.Enabled = false;
                        ReceiveDataTrigger.Unset();
                    }
                    if(!SlaveConfigured) ClearSlaveSelection();
                    if(!MasterConfigured) StopMaster();
                    if((changed & (Enable | MasterMode | ChipSelectPolarityMask | ChipSelectAsData)) != 0)
                    {
                        RefreshMasterChipSelects();
                        UpdateMasterTarget();
                    }
                    if((changed & (Enable | MasterMode)) != 0)
                    {
                        RefreshMasterClockOutput();
                    }
                    if((changed & (Enable | MasterMode | DataHighImpedance | OutputOnSIN | ChipSelectAsData)) != 0)
                    {
                        RefreshIdleDataOutput();
                    }
                    break;
                case Configuration:
                    if(tx.Count < FifoDepth) tx.Enqueue((value, true));
                    break;
                case Clock when (control & Enable) == 0: clock = value; break;
                case Status: flags &= ~value; break;
                case Interrupts: interrupts = value & InterruptEnableMask; break;
                case Match0: match0 = value; break;
                case Match1: match1 = value; break;
                case TransmitFifo:
                    var hadTxDmaDemand = TransmitDmaReady;
                    if((value & ResetFifo) != 0) tx.Clear();
                    txWater = value & FifoWatermarkMask;
                    admitsSlaveDma = timedCpu != null && !hadTxDmaDemand && TransmitDmaReady && SlaveEnabled;
                    break;
                case ReceiveFifo:
                    var hadRxDmaDemand = ReceiveDmaReady;
                    if((value & ResetFifo) != 0) rx.Clear();
                    rxWater = value & FifoWatermarkMask;
                    admitsSlaveDma = timedCpu != null && !hadRxDmaDemand && ReceiveDmaReady && SlaveEnabled;
                    break;
                case Data:
                    if(tx.Count < FifoDepth) tx.Enqueue((value, false));
                    break;
            }
            UpdateTransfers();
            if(timedCpu != null && (admitsSlaveDma || (!masterWasRunning && masterTimer.Enabled)))
            {
                // A FIFO store can start an SPI or DMA deadline during the translated block.
                timedCpu.RequestTranslationBlockRestart(quiet: true);
            }
        }

        public ushort ReadWord(long offset) => (ushort)(ReadDoubleWord(offset & ~3L) >> Shift(offset));
        public byte ReadByte(long offset) => (byte)(ReadDoubleWord(offset & ~3L) >> Shift(offset));
        public void WriteWord(long offset, ushort value) => WritePart(offset, value, ushort.MaxValue);
        public void WriteByte(long offset, byte value) => WritePart(offset, value, byte.MaxValue);

        internal bool InputUsesSOUT => (control & InputOnSOUT) != 0;
        internal bool OutputUsesSIN => (control & OutputOnSIN) != 0;

        private byte TransmitSelectedBits(byte value, int bitCount, bool selectHigh, int lanes,
            (ulong Frequency, ulong Cycles) clockPeriod, ulong edgeOffset)
        {
            if(slaveSelectedOnPads) return byte.MaxValue;
            var pcs = ChipSelect(configuration);
            if(!IsChipSelectPin(pcs)) return byte.MaxValue;
            var externalSelect = pads.IsChipSelectSelected(instance, pcs);
            var activeHigh = IsChipSelectActiveHigh(pcs);
            var selectionActive = externalSelect ? activeHigh == selectHigh : CanSelectSlaveInternally(pcs);
            if(!pads.IsClockSelected(instance) || !selectionActive)
            {
                return byte.MaxValue;
            }
            if(lanes != 1)
            {
                return lanes == 2 && WideDataPadsSelected(lanes)
                    ? TransmitBits(value, bitCount, lanes, clockPeriod, edgeOffset) : byte.MaxValue;
            }

            var outputSelected = OutputPadSelected;
            var response = TransmitBits(InputPadSelected ? value : byte.MaxValue, bitCount, lanes, clockPeriod, edgeOffset);
            return outputSelected ? response : byte.MaxValue;
        }

        private byte TransmitBits(byte value, int bitCount, int lanes, (ulong Frequency, ulong Cycles)? clockPeriod = null,
            ulong edgeOffset = 0, bool alreadyClocked = false)
        {
            uint outgoing = byte.MaxValue;
            var wireOffset = 8;
            while(bitCount != 0 && (alreadyClocked ? slaveWordBits != 0 : PrepareSlaveWord(lanes)))
            {
                var selection = slaveSelectionGeneration;
                var maskTransmit = (configuration & MaskTransmit) != 0;

                // With an octet-only peer, a word boundary can fall inside a received octet.
                var bits = Math.Min(bitCount, slaveWordBits - slaveWordOffset);
                wireOffset -= bits;
                var mask = (1u << bits) - 1;
                var leastSignificantBitFirst = (configuration & LeastSignificantBitFirst) != 0;
                var shift = leastSignificantBitFirst ? slaveWordOffset : slaveWordBits - slaveWordOffset - bits;
                var received = ((uint)value >> wireOffset) & mask;
                var transmitted = (slaveTransmitWord >> shift) & mask;
                if(leastSignificantBitFirst)
                {
                    received = ReverseWireBits(received, bits);
                    transmitted = ReverseWireBits(transmitted, bits);
                }
                slaveReceiveWord |= received << shift;
                outgoing = (outgoing & ~(mask << wireOffset)) | (transmitted << wireOffset);
                if(!slaveSelectedOnPads && !maskTransmit && bits >= lanes)
                {
                    lastPadSymbol = (lanes, transmitted & ((1u << lanes) - 1));
                }

                bitCount -= bits;
                slaveFrameBitsRemaining -= bits;
                slaveWordOffset += bits;
                var receiveComplete = false;
                if(slaveWordOffset == slaveWordBits)
                {
                    slaveWordBits = 0;
                    receiveComplete = (configuration & MaskReceive) == 0;
                    if(receiveComplete)
                    {
                        ReceiveWord(slaveReceiveWord);
                    }
                }
                var frameComplete = slaveFrameBitsRemaining == 0;
                if(frameComplete)
                {
                    flags |= FrameComplete;
                }
                if(receiveComplete)
                {
                    PulseReceiveTrigger(clockPeriod, edgeOffset);
                    // A trigger consumer can reset the controller and start a new selection.
                    if(selection != slaveSelectionGeneration) break;
                }
                if(frameComplete && AutomaticSlaveSelect)
                {
                    // FRAME and DMA consumers can reset the controller before the rest of the host octet is shifted.
                    if(!FinishSlaveSelection()) break;
                    continue;
                }
                UpdateSignals();
                if(selection != slaveSelectionGeneration) break;
            }
            return (byte)outgoing;
        }

        private bool PrepareSlaveWord(int lanes)
        {
            if(!SlaveEnabled || lanes != DataLanes)
            {
                return false;
            }
            if(slaveFrameBitsRemaining == 0)
            {
                var frameBits = (int)(configuration & FrameSizeMask) + 1;
                if(!IsFrameValid(frameBits, lanes))
                {
                    return false;
                }
                slaveFrameBitsRemaining = frameBits;
            }
            if(!selected)
            {
                var selection = slaveSelectionGeneration;
                BeginSlaveSelection();
                if(selection != slaveSelectionGeneration) return false;
            }
            if(slaveWordBits == 0)
            {
                StartSlaveWord((configuration & MaskTransmit) != 0);
            }
            return true;
        }

        private void BeginSlaveSelection()
        {
            var selection = slaveSelectionGeneration;
            selected = true;
            receivedWords = 0;
            UpdateIdleDataOutput();
            if(selection == slaveSelectionGeneration) FrameTrigger.Unset();
        }

        private static uint ReverseWireBits(uint value, int bits) => (uint)(BitHelper.ReverseBits((byte)value) >> (8 - bits));

        private void StartSlaveWord(bool maskTransmit)
        {
            slaveWordBits = Math.Min(slaveFrameBitsRemaining, 32);
            slaveWordOffset = 0;
            slaveReceiveWord = 0;
            if(maskTransmit)
            {
                slaveTransmitWord = uint.MaxValue;
            }
            else if(tx.TryPeek(out var entry) && !entry.IsConfiguration)
            {
                slaveTransmitWord = ApplyByteSwap(tx.Dequeue().Value);
            }
            else
            {
                slaveTransmitWord = uint.MaxValue;
                flags |= TransmitUnderflow;
            }
        }

        private void ClearSlaveSelection()
        {
            slaveSelectionGeneration++;
            selected = slaveSelectedOnPads = slavePadBitReady = false;
            slavePadSampleTick = null;
            slaveFrameBitsRemaining = slaveWordBits = 0;
        }

        private void ReceiveWord(uint value)
        {
            value = ApplyByteSwap(value);
            var first = receivedWords == 0;
            var matched = ((control >> 16) & 7) switch
            {
                2 => first && (value == match0 || value == match1),
                3 => value == match0 || value == match1,
                4 => receivedWords == 1 && previousReceived == match0 && value == match1,
                5 => !first && previousReceived == match0 && value == match1,
                6 => first && (value & match1) == (match0 & match1),
                7 => (value & match1) == (match0 & match1),
                _ => false,
            };
            previousReceived = value;
            // The matching modes only distinguish the first, second, and subsequent words.
            if(receivedWords < 2) receivedWords++;
            if(matched) flags |= DataMatched;
            if((control & ReceiveMatchOnly) == 0 || (flags & DataMatched) != 0)
            {
                if(rx.Count < FifoDepth) rx.Enqueue((value, first));
                else flags |= ReceiveOverflow;
            }
        }

        private void PulseReceiveTrigger((ulong Frequency, ulong Cycles)? clockPeriod, ulong initialOffset = 0)
        {
            if(clockPeriod is { } period)
            {
                if(receiveTriggerTimer.Frequency != period.Frequency) receiveTriggerTimer.SetFrequency(period.Frequency);
                if(initialOffset != 0) receiveTriggerTimer.StartOneShot(period.Cycles, initialOffset);
                else receiveTriggerTimer.StartOneShot(period.Cycles);
                if(clocks.FunctionalClock(clockIndex).SourceFrequency == 0) receiveTriggerTimer.Enabled = false;
                ReceiveDataTrigger.Set();
                return;
            }
            // Generic octet peers deliver data without SCK timestamps.
            ReceiveDataTrigger.Set();
            ReceiveDataTrigger.Unset();
        }

        private void EndReceiveTrigger()
        {
            // A replacement pulse can already be gated by the time the old expiry runs.
            if(!receiveTriggerTimer.StartedThisTick) ReceiveDataTrigger.Unset();
        }

        private bool SlaveConfigured => (control & (Enable | MasterMode)) == Enable;
        private bool SlaveEnabled => SlaveConfigured && clocks.FunctionalFrequency(clockIndex) != 0;
        private bool AutomaticSlaveSelect => (control & AutomaticChipSelect) != 0 && (configuration & ClockPhase) != 0;
        private bool MasterConfigured => (control & (Enable | MasterMode)) == (Enable | MasterMode);
        private bool TransmitReady => tx.Count <= txWater;
        private bool TransmitDmaReady => (control & TransmitDmaEnable) != 0 && (tx.Count < txWater || tx.Count == 0);
        private bool ReceiveReady => rx.Count > rxWater;
        private bool ReceiveDmaReady => (control & ReceiveDmaEnable) != 0 && (ReceiveReady || rx.Count == FifoDepth);

        private uint StatusValue => InterruptFlags | (selected || chipSelect >= 0 ? Busy : 0) | ReceiveStatus;
        private uint InterruptFlags => flags | (TransmitReady ? 2u : 0) | (ReceiveReady ? 1u : 0);
        private uint ReceiveStatus => rx.TryPeek(out var received) ? (received.First ? StartOfFrame : 0) : ReceiveEmpty;

        private static int Shift(long offset) => 8 * (int)(offset & 3);

        private void WritePart(long offset, uint value, uint mask)
        {
            var aligned = offset & ~3L;
            var shift = Shift(offset);
            var shiftedValue = value << shift;
            var timedCpu = PrepareAccess(aligned, Access.Write);
            if(aligned == Configuration) return;
            if(aligned == Data || aligned == Status)
            {
                WriteRegister(aligned, shiftedValue, timedCpu);
                return;
            }
            WriteRegister(aligned, (ReadRegister(aligned, timedCpu) & ~(mask << shift)) | shiftedValue, timedCpu);
        }

        private void UpdateTransfers() => UpdateTransfers(0);

        private bool UpdateTransfers(uint shortenFirstCycle, bool completeAfterRelease = false)
        {
            if(MasterConfigured)
            {
                var (frequency, divider) = clocks.FunctionalClockRatio(clockIndex);
                if(frequency == 0)
                {
                    masterTimer.Enabled = false;
                    receiveTriggerTimer.Enabled = false;
                }
                UpdateMasterClock(frequency, divider);
                if(frequency != 0)
                {
                    if(ReceiveDataTrigger.IsSet) receiveTriggerTimer.Enabled = true;
                    if(masterPhase == MasterPhase.Idle)
                    {
                        StartMasterWord(shortenFirstCycle);
                        if(completeAfterRelease && masterPhase == MasterPhase.Idle && tx.Count == 0)
                        {
                            flags |= TransferComplete;
                        }
                    }
                    else masterTimer.Enabled = CanRunMasterPhase;
                }
            }
            var txDMARequested = UpdateSignals();
            if(SlaveConfigured) ObserveSlavePads(captureClock: false);
            return txDMARequested;
        }

        private void NotifyTimedSlaveClockChange()
        {
            var running = HostSlaveClockRunning;
            if(timedSlaveClockRunning == running) return;
            timedSlaveClockRunning = running;
            TimedSlaveClockChanged?.Invoke();
        }

        private void UpdateMasterClock(ulong frequency, uint divider)
        {
            var programmedDivider = clocks.FunctionalClock(clockIndex).Divider;
            var restartPrescaler = programmedDivider != masterProgrammedDivider;
            if(frequency == 0 && !restartPrescaler)
            {
                // Defer carrier-only changes until the gate opens with a live clock.
                return;
            }
            UpdateTimer(masterTimer, masterPhase != MasterPhase.Idle);
            if(ReceiveDataTrigger.IsSet) UpdateTimer(receiveTriggerTimer, pending: true);
            masterClockDivider = divider;
            masterProgrammedDivider = programmedDivider;

            void UpdateTimer(YuntuCycleTimer timer, bool pending)
            {
                if(pending && !restartPrescaler)
                {
                    timer.RetimeCountdown(frequency, masterClockDivider, divider);
                    return;
                }
                if(pending)
                {
                    var remaining = timer.Value;
                    if(remaining != 0)
                    {
                        // Programming a new IPC divider starts a whole functional cycle.
                        var remainingCycles = (remaining + masterClockDivider - 1) / masterClockDivider;
                        timer.RestartPhase();
                        timer.SetNextInterval(remainingCycles * divider);
                    }
                }
                if(frequency != 0 && timer.Frequency != frequency)
                {
                    timer.SetFrequencyPreservingPhase(frequency);
                }
            }
        }

        private bool UpdateSignals()
        {
            while(slaveFrameBitsRemaining == 0 && tx.TryPeek(out var entry) && entry.IsConfiguration && SlaveEnabled)
            {
                configuration = tx.Dequeue().Value;
                if(slaveSelectedOnPads && (configuration & MaskTransmit) != 0) DrivePadSymbol(DataLanes, null);
            }
            // A held PCS must see the queued frame configuration when the slave starts.
            NotifyTimedSlaveClockChange();
            // Releasing SOUT can gate the clock before the completed word reaches DMA.
            var enabled = (control & Enable) != 0 && clocks.FunctionalFrequency(clockIndex) != 0;
            var rxLevel = enabled && ReceiveDmaReady;
            var txLevel = enabled && TransmitDmaReady;
            dma.SetRequests(rxRequest, rxLevel, txRequest, txLevel);
            // The DMA can change the clock gate before request publication returns.
            IRQ.Set((InterruptFlags & interrupts) != 0 && (control & Enable) != 0
                && clocks.FunctionalFrequency(clockIndex) != 0);
            return txLevel;
        }

        private void StartMasterWord(uint shortenFirstCycle)
        {
            var endsIncompleteFrame = frameBitsRemaining != 0 && (configuration & MaskTransmit) == 0
                && NewSelectionCommandPending;
            if(pendingMasterReceive is uint pending && tx.TryPeek(out var nextEntry)
                && (!nextEntry.IsConfiguration || endsIncompleteFrame))
            {
                pendingMasterReceive = null;
                ReceiveWord(pending);
            }
            if(endsIncompleteFrame)
            {
                CompleteMasterFrame(releaseChipSelect: true);
                return;
            }

            // Each MSKTX command starts a frame, even when more commands are already queued.
            while(frameBitsRemaining == 0 && (configuration & MaskTransmit) == 0
                && tx.TryPeek(out var entry) && entry.IsConfiguration)
            {
                var next = entry.Value;
                if(chipSelect >= 0)
                {
                    if((next & ContinuousCommand) == 0)
                    {
                        ScheduleMaster(MasterPhase.Release, ClockDelay(24));
                        return;
                    }
                    next = MergeContinuingCommand(next);
                }
                tx.Dequeue();
                var polarityChanged = ((configuration ^ next) & ClockPolarity) != 0;
                configuration = next;
                if(polarityChanged)
                {
                    // The idle SCK edge can synchronously start a word or reset the controller.
                    var previousWord = masterWordGeneration;
                    RefreshMasterClockOutput();
                    if(previousWord != masterWordGeneration) return;
                }
            }

            var receiveOnly = (configuration & MaskTransmit) != 0;
            if(!receiveOnly && (!tx.TryPeek(out var data) || data.IsConfiguration)) return;
            // Preserve the pending TX word and PCS until a receive slot becomes available.
            if((configuration & MaskReceive) == 0 && rx.Count == FifoDepth) return;
            var frameBits = (int)(configuration & FrameSizeMask) + 1;
            var lanes = DataLanes;
            // The ME0 SPI SDK specifies an eight-bit minimum frame for all transfer widths.
            if(!IsFrameValid(frameBits, lanes)) return;

            var startsSelection = chipSelect < 0;
            ulong setupCycles = 0;
            if(startsSelection)
            {
                chipSelect = ChipSelect(configuration);
                setupCycles = ClockDelay(16);
                receivedWords = 0;
                masterUsesPads = !TryGetByAddress(chipSelect, out _);
            }
            if(frameBitsRemaining == 0) frameBitsRemaining = frameBits;
            shiftBits = Math.Min(frameBitsRemaining, 32);
            shiftData = receiveOnly ? uint.MaxValue : ApplyByteSwap(tx.Dequeue().Value);
            var generation = ++masterWordGeneration;
            var firstEdgeDelay = startsSelection ? setupCycles : IdleHalfPeriod - shortenFirstCycle;
            if(masterUsesPads)
            {
                masterPadOffset = 0;
                masterPadReceiveWord = 0;
                ScheduleMaster(MasterPhase.Shift, firstEdgeDelay);
            }
            else
            {
                // The octet link completes at the same last edge as the pad shifter.
                var remainingCycles = (ulong)(shiftBits / lanes) * ClockPeriod * Prescaler - IdleHalfPeriod;
                ScheduleMaster(MasterPhase.Shift, firstEdgeDelay + remainingCycles);
            }
            if(startsSelection)
            {
                UpdateIdleDataOutput();
                if(masterWordGeneration != generation) return;
                UpdateMasterChipSelect(chipSelect);
                if(masterWordGeneration != generation) return;
                FrameTrigger.Unset();
                if(masterWordGeneration != generation) return;
                UpdateMasterTarget();
            }
            if(masterPadOffset == 0 && ((configuration & ClockPhase) == 0 || receiveOnly)) DriveMasterPadSymbol(lanes);
        }

        private bool AdvanceMasterPadEdge()
        {
            // Publishing a pin level may synchronously trigger DMA that stops or replaces this word.
            var generation = masterWordGeneration;
            var lanes = DataLanes;
            var leading = !masterPadClockActive;
            var sampleOnLeading = (configuration & ClockPhase) == 0;
            if(leading && !sampleOnLeading) DriveMasterPadSymbol(lanes);
            if(masterWordGeneration != generation) return true;

            // Sample the level already on the wire before publishing the edge to GPIO observers.
            if(leading == sampleOnLeading && (configuration & MaskReceive) == 0)
            {
                var data = pads.ReadData(instance, InputUsesSOUT, lanes, requireKnownLevel: true);
                masterPadReceiveWord |= OrderPadSymbol(data, lanes) << PadSymbolShift(masterPadOffset, shiftBits, lanes);
            }
            masterPadClockActive = leading;
            RefreshMasterClockOutput();
            if(masterWordGeneration != generation) return true;

            if(leading)
            {
                ScheduleMaster(MasterPhase.Shift, ClockPeriod * Prescaler - IdleHalfPeriod);
                return true;
            }
            masterPadOffset += lanes;
            if(masterPadOffset == shiftBits)
            {
                masterPadOffset = -1;
                return false;
            }
            ScheduleMaster(MasterPhase.Shift, IdleHalfPeriod);
            if(sampleOnLeading) DriveMasterPadSymbol(lanes);
            return true;
        }

        private void DriveMasterPadSymbol(int lanes)
        {
            var data = shiftData >> PadSymbolShift(masterPadOffset, shiftBits, lanes);
            DrivePadSymbol(lanes, (configuration & MaskTransmit) != 0 ? null : OrderPadSymbol(data, lanes));
        }

        private void AdvanceMaster()
        {
            // A same-tick callback can replace a word before its old one-shot notification runs.
            if(masterPhase == MasterPhase.Idle || masterTimer.StartedThisTick) return;
            var run = masterRunGeneration;
            var completed = masterPhase;
            var shifting = completed == MasterPhase.Shift;
            var padWord = shifting && masterPadOffset >= 0;
            var edgeClock = shifting ? (masterTimer.Frequency, masterClockDivider) : default;
            var edgeOffset = shifting ? masterTimer.CycleOffset : 0;
            if(padWord && AdvanceMasterPadEdge()) return;
            masterPhase = MasterPhase.Idle;
            uint shortenFirstCycle = 0;
            uint receivePulseCycles = 0;
            switch(completed)
            {
                case MasterPhase.Shift:
                    var receivedWordPeriod = MasterPeriodCycles;
                    var incoming = padWord ? masterPadReceiveWord : ExchangeMasterWord(run, edgeOffset);
                    if(masterRunGeneration != run) return;
                    frameBitsRemaining -= shiftBits;
                    if((configuration & MaskReceive) == 0)
                    {
                        // A multiword frame stalled by an empty TX FIFO holds the received word in the shifter.
                        // A data word or a command ending the frame makes it available in the RX FIFO.
                        if(frameBitsRemaining != 0 && (configuration & MaskTransmit) == 0 && tx.Count == 0)
                        {
                            pendingMasterReceive = incoming;
                        }
                        else ReceiveWord(incoming);
                        receivePulseCycles = receivedWordPeriod;
                    }
                    var newSelection = (configuration & MaskTransmit) == 0 && NewSelectionCommandPending;
                    if(frameBitsRemaining == 0 || newSelection)
                    {
                        shortenFirstCycle = CompleteMasterFrame(newSelection || (configuration & Continuous) == 0);
                    }
                    break;
                case MasterPhase.Release:
                    var queueEmpty = tx.Count == 0;
                    ScheduleMaster(queueEmpty ? MasterPhase.Gap : MasterPhase.ReleaseGapWithQueue, ClockDelay(8));
                    EndMasterSelection();
                    if(masterRunGeneration != run) return;
                    if(queueEmpty) flags |= TransferComplete;
                    FrameTrigger.Set();
                    break;
            }
            UpdateTransfers(shortenFirstCycle, completed == MasterPhase.ReleaseGapWithQueue);
            // A DMA request can restart SPI or change its clock while the FIFO levels are published.
            if(receivePulseCycles != 0 && masterRunGeneration == run)
            {
                var frequency = masterTimer.Frequency;
                // The old edge's carry belongs to its original clock ratio.
                var initialOffset = edgeClock == (frequency, masterClockDivider) ? edgeOffset : 0;
                PulseReceiveTrigger((frequency, (ulong)receivePulseCycles * masterClockDivider), initialOffset);
            }
        }

        private bool NewSelectionCommandPending => tx.TryPeek(out var entry) && entry.IsConfiguration
            && (entry.Value & ContinuousCommand) == 0;

        private uint CompleteMasterFrame(bool releaseChipSelect)
        {
            frameBitsRemaining = 0;
            configuration &= ~MaskTransmit;
            flags |= FrameComplete;
            if(releaseChipSelect)
            {
                ScheduleMaster(MasterPhase.Release, ClockDelay(24));
                return 0;
            }

            // A continuation already queued for this boundary is consumed on the final SCK pulse.
            if(tx.TryPeek(out var entry) && entry.IsConfiguration && (entry.Value & ContinuousCommand) != 0)
            {
                tx.Dequeue();
                configuration = MergeContinuingCommand(entry.Value);
            }

            // FMDLY replaces the idle half of an SCK period already counted by the word shifter.
            var frameDelay = ClockDelay(8);
            if(frameDelay > IdleHalfPeriod)
            {
                ScheduleMaster(MasterPhase.Gap, frameDelay - IdleHalfPeriod);
                return 0;
            }
            return IdleHalfPeriod - frameDelay;
        }

        // Continuing commands can only update the low 24 bits of TXCFG while PCS is active.
        private uint MergeContinuingCommand(uint next) => (configuration & LockedCommandFields) | (next & ~LockedCommandFields);

        private uint ExchangeMasterWord(uint run, ulong edgeOffset)
        {
            var period = MasterClockPeriod;
            uint incoming = 0;
            var lsbFirst = (configuration & LeastSignificantBitFirst) != 0;
            var transmit = (configuration & MaskTransmit) == 0;
            var lanes = DataLanes;
            if(transmit)
            {
                var lastSymbolShift = PadSymbolShift(shiftBits - lanes, shiftBits, lanes);
                lastPadSymbol = (lanes, OrderPadSymbol(shiftData >> lastSymbolShift, lanes));
            }
            var connectedTarget = target;
            var connectedSlave = connectedTarget as YuntuSPI;
            var selectHigh = connectedSlave != null && IsChipSelectActiveHigh(chipSelect);
            var inputSelected = false;
            var outputSelected = false;
            if(connectedTarget != null)
            {
                if(lanes == 1)
                {
                    inputSelected = InputPadSelected;
                    outputSelected = transmit && OutputPadSelected;
                }
                else
                {
                    // The octet peer represents a complete data path, without per-lane electrical levels.
                    inputSelected = WideDataPadsSelected(lanes);
                    outputSelected = transmit && inputSelected;
                }
            }
            for(var offset = 0; offset < shiftBits; offset += 8)
            {
                var bitCount = Math.Min(shiftBits - offset, 8);
                var shift = lsbFirst ? offset : shiftBits - offset - bitCount;
                var mask = (1u << bitCount) - 1;
                var bits = (byte)((shiftData >> shift) & mask);
                // ISPIPeripheral transfers octets, with the first wire bit at the most significant position.
                var wire = lsbFirst ? BitHelper.ReverseBits(bits) : (byte)(bits << (8 - bitCount));
                var payload = outputSelected ? wire : byte.MaxValue;
                var response = connectedSlave != null
                    ? connectedSlave.TransmitSelectedBits(payload, bitCount, selectHigh, lanes, period, edgeOffset)
                    : connectedTarget?.Transmit(payload) ?? byte.MaxValue;
                if(masterRunGeneration != run) break;
                if(!inputSelected) response = byte.MaxValue;
                var received = lsbFirst ? BitHelper.ReverseBits(response) & mask : (uint)(response >> (8 - bitCount));
                incoming |= received << shift;
            }
            return incoming;
        }

        private void ScheduleMaster(MasterPhase phase, ulong cycles)
        {
            masterPhase = phase;
            masterTimer.StartOneShot(cycles * masterClockDivider);
            if(!CanRunMasterPhase || clocks.FunctionalFrequency(clockIndex) == 0) masterTimer.Enabled = false;
        }

        // The SPI master samples using SCK feedback from the pin mux.
        private bool CanRunMasterPhase => masterPhase != MasterPhase.Shift || pads.HasClockFeedback(instance);

        private void StopMaster()
        {
            masterRunGeneration++;
            masterWordGeneration++;
            masterTimer.Enabled = false;
            masterPhase = MasterPhase.Idle;
            masterPadOffset = -1;
            masterPadClockActive = false;
            pendingMasterReceive = null;
            frameBitsRemaining = 0;
            EndMasterSelection();
        }

        private void EndMasterSelection()
        {
            var previous = chipSelect;
            var run = masterRunGeneration;
            chipSelect = -1;
            masterUsesPads = false;
            // A pad observer can start a replacement selection when the old PCS is published.
            ReleaseMasterTarget();
            if(previous >= 0)
            {
                UpdateMasterChipSelect(previous);
                if(masterRunGeneration == run && chipSelect < 0) RefreshIdleDataOutput();
            }
        }

        private void UpdateIdleDataOutput()
        {
            if((control & DataHighImpedance) == 0 && lastPadSymbol.HasValue) RefreshIdleDataOutput();
        }

        private void RefreshIdleDataOutput()
        {
            var retain = (control & (Enable | DataHighImpedance)) == Enable && chipSelect < 0 && !selected;
            var symbol = retain ? lastPadSymbol : null;
            pads.DriveDataOutput(instance, OutputUsesSIN, ChipSelectPinsAreData, symbol?.Lanes ?? 1, symbol?.Data);
        }

        private void DrivePadSymbol(int lanes, uint? data)
        {
            if(data.HasValue) lastPadSymbol = (lanes, data.Value);
            pads.DriveDataOutput(instance, OutputUsesSIN, ChipSelectPinsAreData, lanes, data);
        }

        private void RefreshMasterChipSelects()
        {
            for(var pcs = 0; pcs < 4; pcs++)
            {
                if(IsChipSelectPin(pcs)) UpdateMasterChipSelect(pcs);
                else pads.DriveChipSelect(instance, pcs, null);
            }
        }

        private void RefreshMasterClockOutput()
        {
            pads.DriveClock(instance, MasterConfigured ? ((configuration & ClockPolarity) != 0) ^ masterPadClockActive : (bool?)null);
        }

        private void UpdateMasterChipSelect(int pcs)
        {
            if(!IsChipSelectPin(pcs)) return;
            bool? level = MasterConfigured ? (pcs == chipSelect) == IsChipSelectActiveHigh(pcs) : null;
            pads.DriveChipSelect(instance, pcs, level);
        }

        private bool ChipSelectPinsAreData => (control & ChipSelectAsData) != 0;

        private bool IsChipSelectPin(int pcs) => pcs < 2 || !ChipSelectPinsAreData;

        private bool IsChipSelectActiveHigh(int pcs) => (control & (1u << (ChipSelectPolarityShift + pcs))) != 0;

        private bool CanSelectSlaveInternally(int pcs) => AutomaticSlaveSelect && IsChipSelectActiveHigh(pcs);

        private bool WideDataPadsSelected(int lanes) => pads.IsSINSelected(instance) && pads.IsSOUTSelected(instance)
            && (lanes == 2 || (pads.IsChipSelectSelected(instance, 2) && pads.IsChipSelectSelected(instance, 3)));

        private bool InputPadSelected => InputUsesSOUT ? pads.IsSOUTSelected(instance) : pads.IsSINSelected(instance);
        private bool OutputPadSelected => OutputUsesSIN ? pads.IsSINSelected(instance) : pads.IsSOUTSelected(instance);

        private void OnPadRoutingChanged()
        {
            if(masterPhase == MasterPhase.Shift && clocks.FunctionalFrequency(clockIndex) != 0
                && masterTimer.Enabled != CanRunMasterPhase)
            {
                SyncTime();
                UpdateTransfers();
            }
            UpdateMasterTarget();
            ObserveSlavePads(captureClock: false);
        }

        private void OnSlavePadInputsChanged(int changedInstance)
        {
            if(changedInstance != instance || !SlaveConfigured) return;
            SyncTime();
            ObserveSlavePads(captureClock: true);
        }

        private void ObserveSlavePads(bool captureClock)
        {
            if(!SlaveConfigured || (selected && !slaveSelectedOnPads)) return;
            var pcs = ChipSelect(configuration);
            var validChipSelect = IsChipSelectPin(pcs);
            var routed = validChipSelect && pads.IsChipSelectSelected(instance, pcs);
            var internalSelect = validChipSelect && CanSelectSlaveInternally(pcs) && !routed;
            var selectHigh = validChipSelect && !internalSelect ? pads.ReadSlaveChipSelect(instance, pcs) : null;
            // Track SCK even while deselected. Asserting PCS is not a clock edge.
            var clockHigh = pads.ReadSlaveClock(instance);
            var edge = slavePadClockHigh.HasValue && clockHigh != slavePadClockHigh;
            slavePadClockHigh = clockHigh;
            if(!clockHigh.HasValue) slavePadSampleTick = null;
            if(!internalSelect && selectHigh != IsChipSelectActiveHigh(pcs))
            {
                // Removing PCS ends selection like the host bridge. A floating, routed input has no defined edge.
                if(slaveSelectedOnPads) FinishSlaveSelection(completed: !routed || selectHigh.HasValue);
                return;
            }
            if(!clockHigh.HasValue) return;

            var delayedCapture = (configuration & ClockPhase) != 0;
            var leading = clockHigh.Value != ((configuration & ClockPolarity) != 0);
            // External SCK can keep running while IPC gates the shifter. Measure
            // the last period between sampling edges, including those ignored by RX.
            ulong period = 0;
            if(slaveSelectedOnPads && captureClock && edge && leading != delayedCapture)
            {
                var now = machine.ClockSource.CurrentValue.Ticks;
                if(slavePadSampleTick is ulong previous && now > previous) period = now - previous;
                slavePadSampleTick = now;
            }

            var lanes = DataLanes;
            if(!SlaveEnabled || !IsFrameValid((int)(configuration & FrameSizeMask) + 1, lanes)) return;
            var automaticSelect = AutomaticSlaveSelect;
            if(!slaveSelectedOnPads)
            {
                if(automaticSelect && !(captureClock && edge && leading)) return;
                var selection = slaveSelectionGeneration;
                slaveSelectedOnPads = true;
                BeginSlaveSelection();
                if(selection != slaveSelectionGeneration || !SlaveEnabled) return;
                if(!delayedCapture) DriveSlavePadSymbol(lanes, preview: true);
                if(!automaticSelect) return;
            }
            if(!captureClock)
            {
                if(!delayedCapture && slavePadBitReady && slaveWordBits == 0) DriveSlavePadSymbol(lanes, preview: true);
                return;
            }
            if(!edge) return;

            if(leading == delayedCapture)
            {
                DriveSlavePadSymbol(lanes, preview: !delayedCapture);
            }
            else if(slavePadBitReady)
            {
                slavePadBitReady = false;
                var data = pads.ReadData(instance, InputUsesSOUT, lanes, requireKnownLevel: false);
                TransmitBits((byte)(data << (8 - lanes)), lanes, lanes,
                    period == 0 ? null : (TimeInterval.TicksPerSecond, period));
            }
        }

        private void DriveSlavePadSymbol(int lanes, bool preview)
        {
            var startsWord = slaveWordBits == 0;
            var maskTransmit = (configuration & MaskTransmit) != 0;
            uint data;
            int shift;
            if(preview && startsWord)
            {
                // CPHA=0 presents the next symbol before sampling without popping a word if PCS ends first.
                var frameBits = slaveFrameBitsRemaining != 0 ? slaveFrameBitsRemaining : (int)(configuration & FrameSizeMask) + 1;
                data = !maskTransmit && tx.TryPeek(out var entry) && !entry.IsConfiguration ? ApplyByteSwap(entry.Value) : uint.MaxValue;
                shift = PadSymbolShift(0, Math.Min(frameBits, 32), lanes);
            }
            else
            {
                if(!PrepareSlaveWord(lanes)) return;
                data = slaveTransmitWord;
                shift = PadSymbolShift(slaveWordOffset, slaveWordBits, lanes);
            }
            slavePadBitReady = true;
            DrivePadSymbol(lanes, maskTransmit ? null : OrderPadSymbol(data >> shift, lanes));
            if(startsWord && !preview) UpdateSignals();
        }

        private void UpdateMasterTarget()
        {
            if(chipSelect < 0) return;
            if(!IsChipSelectPin(chipSelect) || !pads.IsChipSelectSelected(instance, chipSelect))
            {
                ReleaseMasterTarget();
            }
            else if(!masterUsesPads && target == null)
            {
                TryGetByAddress(chipSelect, out target);
            }
        }

        private void ReleaseMasterTarget()
        {
            var ended = target;
            target = null;
            ended?.FinishTransmission();
        }

        private void SyncTime()
        {
            if(machine.GetSystemBus(this).TryGetCurrentCPU(out var cpu)) cpu.SyncTime();
        }

        private uint Prescaler => 1u << (int)((configuration >> 27) & 7u);
        private int DataLanes => 1 << (int)((configuration & BusWidthMask) >> 16);
        private bool HalfDuplex => (configuration & (MaskTransmit | MaskReceive)) != 0;
        private uint ClockPeriod => (clock & 0xffu) + 2u;
        private uint MasterPeriodCycles => ClockPeriod * Prescaler;
        private (ulong Frequency, ulong Cycles) MasterClockPeriod
            => (masterTimer.Frequency, (ulong)MasterPeriodCycles * masterClockDivider);
        private uint IdleHalfPeriod => ClockPeriod / 2 * Prescaler;
        private int PadSymbolShift(int offset, int wordBits, int lanes)
            => (configuration & LeastSignificantBitFirst) != 0 ? offset : wordBits - offset - lanes;
        private uint OrderPadSymbol(uint value, int lanes)
            => lanes > 1 && (configuration & LeastSignificantBitFirst) != 0 ? ReverseWireBits(value, lanes) : value & ((1u << lanes) - 1);
        private bool IsFrameValid(int bits, int lanes) => bits >= MinimumFrameBits && (lanes == 1
            || (lanes <= 4 && bits % lanes == 0 && HalfDuplex && (lanes != 4 || ChipSelectPinsAreData)));
        private uint ClockDelay(int field) => (((clock >> field) & 0xffu) + 1u) * Prescaler;
        // BSW applies to the FIFO word. Frame size and bit order apply to the shifter.
        private uint ApplyByteSwap(uint value) => (configuration & ByteSwap) != 0 ? BinaryPrimitives.ReverseEndianness(value) : value;
        private static int ChipSelect(uint command) => (int)((command >> 24) & 3u);

        private enum MasterPhase { Idle, Shift, Release, Gap, ReleaseGapWithQueue }

        private const int Control = 0x00, Configuration = 0x04, Clock = 0x08, Status = 0x0c;
        private const int Interrupts = 0x10, Match0 = 0x14, Match1 = 0x18;
        private const int TransmitFifo = 0x1c, ReceiveFifo = 0x20, Data = 0x24;
        private const int FifoDepth = 4, MinimumFrameBits = 8;
        private const uint FifoSizeField = 2u << 24, ResetFifo = 1u << 15, FifoWatermarkMask = 0xf;
        private const uint StartOfFrame = 1u << 16, ReceiveEmpty = 1u << 17, Busy = 1u << 18;
        private const uint FrameComplete = 8, TransferComplete = 16, TransmitUnderflow = 32, ReceiveOverflow = 64, DataMatched = 128;
        private const uint StickyStatusFlags = FrameComplete | TransferComplete | TransmitUnderflow | ReceiveOverflow | DataMatched;
        private const uint InterruptEnableMask = StickyStatusFlags | 3;
        private const uint ReceiveMatchOnly = 1u << 7;
        private const uint Enable = 1, MasterMode = 4;
        private const uint OutputOnSIN = 1u << 8, InputOnSOUT = 1u << 9, DataHighImpedance = 1u << 14;
        private const int ChipSelectPolarityShift = 10;
        private const uint ChipSelectPolarityMask = 0xfu << ChipSelectPolarityShift, ChipSelectAsData = 1u << 15;
        private const uint FrameSizeMask = 0xfff, BusWidthMask = 3u << 16;
        private const uint AutomaticChipSelect = 1u << 25;
        private const uint ClockPolarity = 1u << 31, ClockPhase = 1u << 30;
        private const uint LeastSignificantBitFirst = 1u << 23;
        private const uint ByteSwap = 1u << 22;
        private const uint Continuous = 1u << 21, ContinuousCommand = 1u << 20, MaskTransmit = 1u << 18;
        private const uint LockedCommandFields = 0xff000000u;
        private const uint ReceiveDmaEnable = 1u << 28, TransmitDmaEnable = 1u << 29, MaskReceive = 1u << 19;
        private const uint DmaEnableMask = ReceiveDmaEnable | TransmitDmaEnable;
        private readonly YuntuDMA dma;
        private readonly int rxRequest, txRequest;
        private readonly YuntuIPC clocks;
        private readonly int clockIndex;
        private readonly YuntuSPIPads pads;
        private readonly int instance;
        private readonly YuntuCycleTimer masterTimer, receiveTriggerTimer;
        private readonly Queue<(uint Value, bool IsConfiguration)> tx = new Queue<(uint, bool)>(FifoDepth);
        private readonly Queue<(uint Value, bool First)> rx = new Queue<(uint, bool)>(FifoDepth);
        private uint control, clock, configuration, flags, interrupts, match0, match1, txWater, rxWater;
        private uint masterClockDivider = 1;
        private uint masterProgrammedDivider = 1;
        private byte receivedWords;
        private uint previousReceived;
        private bool selected, slaveSelectedOnPads, slavePadBitReady, timedSlaveClockRunning;
        private bool? slavePadClockHigh;
        private ulong? slavePadSampleTick;
        private (int Lanes, uint Data)? lastPadSymbol;
        private int slaveFrameBitsRemaining, slaveWordBits, slaveWordOffset;
        private uint slaveTransmitWord, slaveReceiveWord, slaveSelectionGeneration;
        private MasterPhase masterPhase;
        private ISPIPeripheral target;
        private int chipSelect = -1, frameBitsRemaining, shiftBits;
        private uint shiftData;
        private uint? pendingMasterReceive;
        private bool masterUsesPads, masterPadClockActive;
        private int masterPadOffset = -1;
        private uint masterPadReceiveWord, masterWordGeneration, masterRunGeneration;
    }
}
