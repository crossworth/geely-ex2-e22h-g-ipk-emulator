using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.DMA;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Analog
{
    public sealed class YuntuADC : IDoubleWordPeripheral, IWordPeripheral, IBytePeripheral, IKnownSize, IGPIOReceiver
    {
        public const int InputChannels = 32;
        public const uint MaxSample = 0xFFF;

        public YuntuADC(IMachine machine, YuntuIPC clocks, int clockIndex,
                        YuntuDMA dma, int dmaRequest, YuntuChipIntegration integration, int adcIndex,
                        int suppliedChannel = -1, uint suppliedSample = 0,
                        YuntuPinControl pinControlA = null, YuntuPinControl pinControlB = null,
                        YuntuPinControl pinControlC = null, YuntuPinControl pinControlD = null,
                        YuntuPinControl pinControlE = null)
        {
            this.machine = machine;
            this.clocks = clocks;
            this.clockIndex = clockIndex;
            this.dma = dma;
            this.dmaRequest = dmaRequest;
            this.integration = integration;
            this.adcIndex = adcIndex;
            pinControls = new[] { pinControlA, pinControlB, pinControlC, pinControlD, pinControlE };
            padMap = adcIndex == 0 ? ADC0Pads : ADC1Pads;
            for(var port = 0; port < pinControls.Length; port++)
            {
                var portIndex = port;
                if(pinControls[portIndex] != null)
                {
                    pinControls[portIndex].OutputFunctionChanged += pin => OnPadMuxChanged(portIndex, pin);
                }
            }
            if(suppliedChannel < -1 || suppliedChannel >= samples.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(suppliedChannel));
            }
            if(adcIndex == 0)
            {
                // ADC0 samples its own high reference through the internal VREFH mux input.
                SetSample(HighReferenceChannel, MaxSample);
            }
            if(suppliedChannel >= 0)
            {
                SetSample(suppliedChannel, suppliedSample);
            }
            conversion = new YuntuCycleTimer(machine.ClockSource, this, "conversion",
                limit: 1, workMode: WorkMode.OneShot);
            conversion.LimitReached += Advance;
            triggerSynchronizer = new YuntuCycleTimer(machine.ClockSource, this, "trigger synchronizer",
                limit: 1, workMode: WorkMode.OneShot);
            triggerSynchronizer.LimitReached += CompleteSynchronizedTrigger;
            for(var index = 0; index < flagClears.Length; index++)
            {
                var flag = ClearableFlags[index];
                flagClears[index] = new YuntuCycleTimer(machine.ClockSource, this, $"clear status bit {index}",
                    limit: FlagClearCycles, workMode: WorkMode.OneShot);
                flagClears[index].LimitReached += () => ClearFlag(flag);
            }
            clocks.Connect(clockIndex, UpdateClock, Reset);
            clocks.ClocksUpdated += PublishPendingResult;
            Reset();
        }

        public long Size => 0x50;
        public GPIO IRQ { get; } = new GPIO();
        public GPIO ConversionComplete { get; } = new GPIO();
        public GPIO WatchdogEvent { get; } = new GPIO();
        public event Action SamplesChanged;

        public void SynchronizeTimedAccesses() => YuntuCortexM.InstallTimedAccessHooks(machine, this,
            // Retry LDM before its first register, even when only the final beat pops the FIFO.
            offset => IsTimedWrite(offset) ? Access.ReadAndWrite : Access.Read,
            offset => IsTimedRead(offset) ? SysbusAccessWidth.Byte | SysbusAccessWidth.Word : 0);

        private static bool IsTimedRead(long offset) => offset is Status or Control or ResultFifo;
        private static bool IsTimedWrite(long offset) => offset is Status or InterruptEnable or Control or Config or Timing;

        public uint GetSample(int channel) => samples[channel].Value;

        internal uint GetAnalogInput(int channel)
        {
            var sample = samples[channel];
            // A disconnected analog input has no virtual pad stimulus.
            return sample.FromPad && !IsPadConnected(channel) ? 0 : sample.Value;
        }

        public void SetSample(int channel, uint sample) => SetInput(channel, sample, fromPad: false);

        public void SetPadSample(int channel, uint sample)
        {
            if(!HasPadInput(channel))
            {
                throw new ArgumentOutOfRangeException(nameof(channel), "Channel has no connected LQFP64 pad.");
            }
            SetInput(channel, sample, fromPad: true);
        }

        internal bool HasPadInput(int channel) => (uint)channel < padMap.Length && padMap[channel].Port != NoPad
            && pinControls[padMap[channel].Port] != null;

        private void SetInput(int channel, uint sample, bool fromPad)
        {
            if(channel < 0 || channel >= InputChannels)
            {
                throw new ArgumentOutOfRangeException(nameof(channel));
            }
            if(sample > MaxSample)
            {
                throw new ArgumentOutOfRangeException(nameof(sample));
            }
            if(samples[channel] != (sample, fromPad))
            {
                samples[channel] = (sample, fromPad);
                SamplesChanged?.Invoke();
            }
        }

        public void Reset()
        {
            resetGeneration++;
            conversion.Reset();
            completionPending = false;
            triggerSynchronizer.Reset();
            pendingTriggerRoute = 0;
            foreach(var timer in flagClears)
            {
                timer.Reset();
            }
            pendingClear = lastFifoWord = 0;
            completedPtuSlots = nextDiscontinuousSlot = 0;
            ConversionComplete.Unset();
            WatchdogEvent.Unset();
            phase = Phase.Idle;
            settled = false;
            ClearFifo();
            Array.Clear(registers, 0, registers.Length);
            registers[Config / 4] = 0x07000010;
            registers[Timing / 4] = 0x2A0;
            registers[Sampling / 4] = 2;
            registers[WatchdogThreshold / 4] = 0x0FFF0000;
            UpdateClock();
        }

        public void OnGPIO(int number, bool value)
        {
            if((uint)number >= PtuInputBase + 8 || !value || !HardwareTriggerArmed)
            {
                return;
            }
            var input = integration.ADCTriggerSelect(adcIndex);
            if(number >= PtuInputBase)
            {
                var requestedSlot = (uint)(number - PtuInputBase);
                var config = registers[Config / 4];
                var length = ((config >> 24) & 7) + 1;
                if(input == 0 && phase == Phase.Idle && requestedSlot < length
                    && (completedPtuSlots & (1u << (int)requestedSlot)) == 0)
                {
                    ptuConversion = true;
                    slot = requestedSlot;
                    sequenceLength = length;
                    resolutionShift = (int)((config >> 8) & 3) * 2;
                    StartSampling();
                }
            }
            else if((input == 1 || input == 2) && pendingTriggerRoute == 0)
            {
                pendingTriggerRoute = input;
                triggerStartedAt = machine.ClockSource.CurrentValue.Ticks;
                StartClockTimer(triggerSynchronizer, TriggerDivider, UpdateTimerRate(triggerSynchronizer, TriggerFrequency));
            }
        }

        private void CompleteSynchronizedTrigger()
        {
            // ADSTOP can cancel the synchronized edge and a new pulse can arrive before dispatch.
            if(pendingTriggerRoute == 0 || triggerStartedAt == machine.ClockSource.CurrentValue.Ticks)
            {
                return;
            }
            pendingTriggerRoute = 0;
            if(phase == Phase.Idle && HardwareTriggerArmed)
            {
                var initialOffset = triggerSynchronizer.Frequency == sourceFrequency ? triggerSynchronizer.CycleOffset : 0;
                StartSequence(initialOffset);
                UpdateSignals();
            }
        }

        public uint ReadDoubleWord(long offset)
        {
            clocks.CheckGuestBusClockAccess(this, clockIndex);
            if(IsTimedRead(offset))
            {
                YuntuCortexM.SyncTimedAccess(machine.GetSystemBus(this));
            }
            switch(offset)
            {
                case Status:
                    return registers[0] | (fifoCount == 0 ? Empty : 0) | (fifoCount == FifoDepth ? Full : 0);
                case ResultFifo:
                    var value = ReadResult();
                    registers[0] &= ~EndOfConversion;
                    UpdateSignals();
                    return value;
                default:
                    return registers[offset / 4];
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            clocks.CheckGuestBusClockAccess(this, clockIndex);
            if(clocks.IsResetAsserted(clockIndex))
            {
                return;
            }
            var writer = IsTimedWrite(offset) ? YuntuCortexM.SyncTimedAccess(machine.GetSystemBus(this)) : null;
            switch(offset)
            {
                case Status:
                    RequestFlagClear(value);
                    break;
                case InterruptEnable:
                    registers[offset / 4] = value & InterruptFlags;
                    break;
                case Control:
                    WriteControl(value);
                    break;
                case Config:
                    var previous = registers[Config / 4];
                    value &= ConfigMask;
                    registers[offset / 4] = value;
                    if(((previous ^ value) & SequenceConfig) != 0)
                    {
                        nextDiscontinuousSlot = 0;
                    }
                    if(phase == Phase.FifoWait && (value & Wait) == 0)
                    {
                        StartSampling();
                        if(conversion.Enabled)
                        {
                            EndCpuBlockForDeadline();
                        }
                    }
                    var changedPowerModes = (previous ^ value) & (Wait | AutoOff);
                    if(phase == Phase.Idle && (registers[Control / 4] & Enable) != 0 && changedPowerModes != 0)
                    {
                        if((value & AutoOff) != 0 || ((value & Wait) != 0 && fifoCount == FifoDepth))
                        {
                            settled = false;
                        }
                        else if(!settled && (changedPowerModes & AutoOff) != 0)
                        {
                            Schedule(Phase.Startup, StartupCycles);
                            if(conversion.Enabled)
                            {
                                EndCpuBlockForDeadline();
                            }
                        }
                    }
                    if(UpdateSignals())
                    {
                        // Enabling DMA or lowering the watermark can start a DMA deadline in this block.
                        writer?.RequestTranslationBlockRestart(quiet: true);
                    }
                    return;
                case Sampling:
                    registers[offset / 4] = value & SamplingMask;
                    break;
                case WatchdogControl:
                    registers[offset / 4] = value & 0xdf;
                    break;
                case WatchdogThreshold:
                    registers[offset / 4] = value & 0x8fff0fff;
                    break;
                case ResultFifo:
                    break;
                case Timing:
                    WriteTiming(value);
                    return;
                case ChannelSelect:
                case ChannelSelect + 4:
                    registers[offset / 4] = value & (ChannelMask * 0x01010101u);
                    break;
                default:
                    return;
            }
            UpdateSignals();
        }

        public byte ReadByte(long offset) => (byte)ReadPart(offset);

        public ushort ReadWord(long offset) => (ushort)ReadPart(offset);

        public void WriteWord(long offset, ushort value)
        {
            WriteByte(offset, (byte)value);
            WriteByte(offset + 1, (byte)(value >> 8));
        }

        public void WriteByte(long offset, byte value)
        {
            clocks.CheckGuestBusClockAccess(this, clockIndex);
            if(clocks.IsResetAsserted(clockIndex) || offset < ChannelSelect || offset >= ChannelSelect + 8)
            {
                return;
            }
            var shift = 8 * (int)(offset & 3);
            var register = offset / 4;
            registers[register] = (registers[register] & ~(ChannelMask << shift)) | ((value & ChannelMask) << shift);
        }

        private uint ReadPart(long offset) => ReadDoubleWord(offset & ~3L) >> (8 * (int)(offset & 3));

        private void WriteControl(uint value)
        {
            var conversionScheduled = false;
            var temperatureControl = adcIndex == 0 ? value & TemperatureSensorEnable : 0;
            var control = (registers[Control / 4] & ~TemperatureSensorEnable) | temperatureControl;
            var config = registers[Config / 4];
            if(phase == Phase.Disable)
            {
                registers[Control / 4] = control;
                return;
            }
            if((value & Disable) != 0)
            {
                CancelSynchronizedTrigger();
                if(phase == Phase.Idle && settled && (control & Enable) != 0)
                {
                    registers[Control / 4] = control | Disable;
                    // The Ready-to-Off handshake takes one modeled ADC tick, even if it must wait for the clock.
                    Schedule(Phase.Disable, 1);
                    if(conversion.Enabled)
                    {
                        EndCpuBlockForDeadline();
                    }
                }
                else
                {
                    CompleteDisable(control);
                    UpdateSignals();
                }
                return;
            }
            if((value & Enable) != 0 && (control & Enable) == 0)
            {
                control |= Enable;
                if((config & AutoOff) == 0)
                {
                    Schedule(Phase.Startup, StartupCycles);
                    conversionScheduled = true;
                }
            }
            // A completed hardware-step group can leave ADSTART armed when firmware switches to software mode.
            var startSoftwareConversion = phase == Phase.Idle && (config & HardwareTrigger) == 0;
            if((value & Stop) != 0 && (control & Start) != 0)
            {
                CancelSynchronizedTrigger();
                // ADSTOP remains pending until the converter leaves the Convert phase.
                control = phase == Phase.Convert ? control | Stop : StopConversion(control, config);
            }
            else if((value & Start) != 0 && (control & Enable) != 0
                && ((control & Start) == 0 || startSoftwareConversion))
            {
                control |= Start;
                completedPtuSlots = 0;
                if(startSoftwareConversion)
                {
                    StartSequence();
                    conversionScheduled = true;
                }
            }
            registers[Control / 4] = control;
            if(conversionScheduled && conversion.Enabled)
            {
                EndCpuBlockForDeadline();
            }
        }

        private void StartSequence(ulong initialOffset = 0)
        {
            ptuConversion = false;
            var config = registers[Config / 4];
            sequenceLength = ((config >> 24) & 7) + 1;
            resolutionShift = (int)((config >> 8) & 3) * 2;
            slot = (config & Discontinuous) != 0 && nextDiscontinuousSlot < sequenceLength ? nextDiscontinuousSlot : 0;
            StartSampling(initialOffset);
        }

        private void StartSampling(ulong initialOffset = 0)
        {
            if(fifoCount == FifoDepth && (registers[Config / 4] & Wait) != 0)
            {
                settled = false;
                phase = Phase.FifoWait;
                conversion.Enabled = false;
                return;
            }
            if(!settled)
            {
                Schedule(Phase.ConversionStartup, StartupCycles, initialOffset);
                return;
            }
            var selector = ChannelSelect + slot;
            channel = (registers[selector / 4] >> (8 * (int)(selector & 3))) & ChannelMask;
            Schedule(Phase.Sample, registers[Sampling / 4] + 2u, initialOffset);
        }

        private void Advance()
        {
            // Another timer callback can replace this phase while its old expiry is already queued.
            if(conversionStartedAt == machine.ClockSource.CurrentValue.Ticks)
            {
                return;
            }
            switch(phase)
            {
                case Phase.Startup:
                    phase = Phase.Idle;
                    settled = true;
                    var config = registers[Config / 4];
                    if((config & AutoOff) == 0)
                    {
                        registers[0] |= Ready;
                    }
                    if((registers[Control / 4] & Start) != 0 && (config & HardwareTrigger) == 0)
                    {
                        StartSequence();
                    }
                    break;
                case Phase.ConversionStartup:
                    settled = true;
                    StartSampling();
                    break;
                case Phase.Sample:
                    var temperatureSensorOff = adcIndex == 0 && channel == TemperatureSensorChannel
                        && (registers[Control / 4] & TemperatureSensorEnable) == 0;
                    heldSample = temperatureSensorOff ? 0 : GetAnalogInput((int)channel);
                    registers[0] |= EndOfSampling;
                    Schedule(Phase.Convert, (uint)(12 - resolutionShift));
                    break;
                case Phase.Convert:
                    // Standby can stop the ADC after the timer expires but before COCO is dispatched.
                    if(!clockRunning)
                    {
                        completionPending = true;
                        return;
                    }
                    var control = registers[Control / 4];
                    if((control & Stop) != 0)
                    {
                        registers[Control / 4] = StopConversion(control, registers[Config / 4]);
                    }
                    else
                    {
                        var data = heldSample >> resolutionShift;
                        var watchdogTriggered = LatchWatchdog(data);
                        FinishConversion(data);
                        // AWD and COCO can return through the TMU after the sequencer advances.
                        var generation = resetGeneration;
                        if(watchdogTriggered)
                        {
                            WatchdogEvent.Set();
                            if(generation != resetGeneration)
                            {
                                return;
                            }
                            WatchdogEvent.Unset();
                            if(generation != resetGeneration)
                            {
                                return;
                            }
                        }
                        ConversionComplete.Set();
                        if(generation != resetGeneration)
                        {
                            return;
                        }
                        ConversionComplete.Unset();
                    }
                    break;
                case Phase.Disable:
                    CompleteDisable(registers[Control / 4]);
                    break;
            }
            UpdateSignals();
        }

        private void FinishConversion(uint data)
        {
            var word = (channel << 16) | data;
            var config = registers[Config / 4];
            if(fifoCount < FifoDepth)
            {
                fifo[(fifoHead + fifoCount) % FifoDepth] = word;
                fifoCount++;
                if(fifoCount == FifoDepth && (config & Wait) != 0)
                {
                    settled = false;
                }
                registers[0] |= EndOfConversion;
            }
            else
            {
                registers[0] |= Overrun;
                if((config & OverrunOverwrite) != 0)
                {
                    fifo[(fifoHead + fifoCount - 1) % FifoDepth] = word;
                    registers[0] |= EndOfConversion;
                }
            }
            var discontinuous = (config & Discontinuous) != 0;
            var continuous = !discontinuous && (config & Continuous) != 0;
            // A TMU or external trigger in loop mode runs one sequence and leaves the ADC armed.
            var keepArmed = (config & HardwareTrigger) != 0 && (discontinuous || !ptuConversion);
            if(ptuConversion)
            {
                completedPtuSlots |= 1u << (int)slot;
                var sequenceComplete = discontinuous ? slot + 1 == sequenceLength
                    : completedPtuSlots == (1u << (int)sequenceLength) - 1;
                if(!sequenceComplete)
                {
                    EndBurst(keepArmed: true, powerDown: discontinuous && (config & AutoOff) != 0);
                    return;
                }
            }
            else if(++slot < sequenceLength)
            {
                if(discontinuous)
                {
                    nextDiscontinuousSlot = slot;
                    EndBurst(keepArmed, (config & AutoOff) != 0);
                }
                else
                {
                    StartSampling();
                }
                return;
            }
            nextDiscontinuousSlot = completedPtuSlots = 0;
            registers[0] |= EndOfSequence;
            if(continuous && !ptuConversion)
            {
                slot = 0;
                StartSampling();
                return;
            }
            EndBurst(keepArmed || (ptuConversion && continuous), (config & AutoOff) != 0);
        }

        private void EndBurst(bool keepArmed, bool powerDown)
        {
            phase = Phase.Idle;
            if(!keepArmed)
            {
                registers[Control / 4] &= ~Start;
            }
            if(powerDown)
            {
                settled = false;
            }
        }

        private void CancelSynchronizedTrigger()
        {
            pendingTriggerRoute = 0;
            triggerSynchronizer.Enabled = false;
        }

        private uint StopConversion(uint control, uint config)
        {
            completedPtuSlots = nextDiscontinuousSlot = 0;
            if(phase != Phase.Startup)
            {
                if((config & AutoOff) != 0)
                {
                    settled = false;
                }
                phase = Phase.Idle;
                conversion.Enabled = false;
            }
            return control & ~(Start | Stop);
        }

        private void CompleteDisable(uint control)
        {
            completionPending = false;
            registers[Control / 4] = control & TemperatureSensorEnable;
            phase = Phase.Idle;
            settled = false;
            completedPtuSlots = nextDiscontinuousSlot = 0;
            conversion.Enabled = false;
            registers[0] &= ~Ready;
            ClearFifo();
        }

        private bool LatchWatchdog(uint data)
        {
            var control = registers[WatchdogControl / 4];
            if((control & WatchdogEnable) == 0 || ((control & WatchdogSingleChannel) != 0 && (control & 0x1f) != channel))
            {
                return false;
            }
            var threshold = registers[WatchdogThreshold / 4];
            // WDTH uses 12-bit limits at every resolution. The comparator shifts them to the conversion width.
            var low = (threshold & MaxSample) >> resolutionShift;
            var high = ((threshold >> 16) & MaxSample) >> resolutionShift;
            var inside = data >= low && data <= high;
            if(inside == ((threshold & WatchdogInside) != 0))
            {
                registers[0] |= Watchdog;
                return true;
            }
            return false;
        }

        private bool IsPadConnected(int input)
        {
            var (port, pin) = padMap[input];
            return pinControls[port].IsSelected(pin, AnalogFunction);
        }

        private void OnPadMuxChanged(int port, int pin)
        {
            if(SamplesChanged == null)
            {
                return;
            }
            for(var channel = 0; channel < padMap.Length; channel++)
            {
                if(padMap[channel] == (port, pin) && samples[channel].FromPad)
                {
                    SamplesChanged?.Invoke();
                    return;
                }
            }
        }

        private void Schedule(Phase nextPhase, uint cycles, ulong initialOffset = 0)
        {
            phase = nextPhase;
            conversionStartedAt = machine.ClockSource.CurrentValue.Ticks;
            // Count source cycles so the bus, IPC, and ADC dividers never round the clock rate.
            StartClockTimer(conversion, cycles * ConversionDivider, UpdateTimerRate(conversion, sourceFrequency), initialOffset);
        }

        private static void StartClockTimer(YuntuCycleTimer timer, ulong sourceCycles, bool sourceClockRunning, ulong initialOffset = 0)
        {
            if(!sourceClockRunning)
            {
                timer.RestartPhase();
                timer.Limit = sourceCycles;
            }
            else if(initialOffset == 0)
            {
                timer.StartOneShot(sourceCycles);
            }
            else
            {
                timer.StartOneShot(sourceCycles, initialOffset);
            }
        }

        private void WriteTiming(uint value)
        {
            var previousDivider = ConversionDivider;
            registers[Timing / 4] = value & 0xfff;
            RebaseConversion(previousDivider);
            UpdateClock();
            if(conversion.Enabled && previousDivider != ConversionDivider)
            {
                EndCpuBlockForDeadline();
            }
        }

        private void RebaseConversion(uint previousDivider)
        {
            if(ConversionPending)
            {
                RebaseTimer(conversion, previousDivider, ConversionDivider);
            }
        }

        private static void RebaseTimer(YuntuCycleTimer timer, uint previousDivider, uint divider)
        {
            if(previousDivider != divider)
            {
                var remaining = (timer.Value + previousDivider - 1) / previousDivider;
                timer.RestartPhase();
                timer.Limit = remaining * divider;
            }
        }

        private void UpdateClock()
        {
            var previousDivider = ConversionDivider;
            var previousFunctionalDivider = functionalDivider;
            var previousTriggerDivider = TriggerDivider;
            (sourceFrequency, functionalDivider) = clocks.FunctionalClockRatio(clockIndex);
            (busSourceFrequency, busDivider) = clocks.FastBusClock(clockIndex);
            RebaseConversion(previousDivider);
            // The ME0 ADC is static in Standby, even when its selected oscillator stays on.
            clockRunning = sourceFrequency != 0 && !clocks.IsStandby;
            conversion.Enabled = UpdateTimerRate(conversion, sourceFrequency) && ConversionPending && !completionPending;
            if(pendingTriggerRoute != 0)
            {
                RebaseTimer(triggerSynchronizer, previousTriggerDivider, TriggerDivider);
                triggerSynchronizer.Enabled = UpdateTimerRate(triggerSynchronizer, TriggerFrequency);
            }
            for(var index = 0; index < flagClears.Length; index++)
            {
                var timer = flagClears[index];
                var pending = (pendingClear & ClearableFlags[index]) != 0;
                if(pending)
                {
                    RebaseTimer(timer, previousFunctionalDivider, functionalDivider);
                }
                if(clockRunning && timer.Frequency != sourceFrequency)
                {
                    timer.SetFrequency(sourceFrequency);
                }
                timer.Enabled = clockRunning && pending;
            }
            UpdateSignals();
        }

        private void PublishPendingResult()
        {
            // COCO may start the other ADC through the TMU as Standby ends.
            if(clockRunning && completionPending)
            {
                completionPending = false;
                Advance();
            }
        }

        private void RequestFlagClear(uint value)
        {
            var request = value & registers[0] & InterruptFlags & ~pendingClear;
            pendingClear |= request;
            for(var index = 0; index < flagClears.Length; index++)
            {
                if((request & ClearableFlags[index]) != 0)
                {
                    StartClockTimer(flagClears[index], FlagClearCycles * functionalDivider, clockRunning);
                }
            }
            if(request != 0 && clockRunning)
            {
                EndCpuBlockForDeadline();
            }
        }

        private void ClearFlag(uint flag)
        {
            pendingClear &= ~flag;
            registers[0] &= ~flag;
            UpdateSignals();
        }

        private uint ReadResult()
        {
            if(fifoCount != 0)
            {
                lastFifoWord = fifo[fifoHead];
                fifoHead = (fifoHead + 1) % FifoDepth;
                fifoCount--;
                if(phase == Phase.FifoWait)
                {
                    StartSampling();
                    if(conversion.Enabled)
                    {
                        EndCpuBlockForDeadline();
                    }
                }
                return lastFifoWord;
            }
            // ME05 can return the prior sample while software is still seeing the old sequence completion.
            return (pendingClear & EndOfSequence) != 0
                && (phase == Phase.ConversionStartup || phase == Phase.Sample || phase == Phase.Convert)
                ? lastFifoWord : 0;
        }

        private void ClearFifo()
        {
            fifoCount = fifoHead = 0;
        }

        private bool UpdateTimerRate(YuntuCycleTimer timer, ulong frequency)
        {
            if(!clockRunning || frequency == 0)
            {
                return false;
            }
            if(timer.Frequency != frequency)
            {
                timer.SetFrequency(frequency);
            }
            return true;
        }

        private void EndCpuBlockForDeadline()
        {
            if(machine.GetSystemBus(this).TryGetCurrentCPU(out var cpu) && cpu is TranslationCPU translatingCPU)
            {
                // Commit the bus access before the new ADC deadline bounds the next CPU slice.
                translatingCPU.RequestTranslationBlockRestart(quiet: true);
            }
        }

        private bool UpdateSignals()
        {
            IRQ.Set((registers[0] & registers[InterruptEnable / 4] & InterruptFlags) != 0);
            var config = registers[Config / 4];
            if((config & DmaEnable) != 0 || dmaRequested)
            {
                // DMA can drain completed samples through the bus while the converter clock is stopped.
                var requested = busSourceFrequency != 0 && (config & DmaEnable) != 0 && fifoCount > ((config >> 4) & 0xf);
                if(requested != dmaRequested)
                {
                    dmaRequested = requested;
                    dma.SetRequest(dmaRequest, requested);
                    return requested;
                }
            }
            return false;
        }

        private uint StartupCycles => Math.Max(1u, registers[Timing / 4] & 0xff);
        private uint ConversionDivider => functionalDivider * (((registers[Timing / 4] >> 8) & 0xf) + 1);
        private uint TriggerDivider => pendingTriggerRoute == 1 ? busDivider : functionalDivider;
        private ulong TriggerFrequency => pendingTriggerRoute == 1 ? busSourceFrequency : sourceFrequency;
        private bool HardwareTriggerArmed => clockRunning
            && (registers[Control / 4] & (Enable | Start | Stop | Disable)) == (Enable | Start)
            && (registers[Config / 4] & HardwareTrigger) != 0;
        private bool ConversionPending => phase != Phase.Idle && phase != Phase.FifoWait;

        private enum Phase { Idle, Startup, FifoWait, ConversionStartup, Sample, Convert, Disable }

        private const long Status = 0x00;
        private const long InterruptEnable = 0x04;
        private const long Control = 0x08;
        private const long Config = 0x0C;
        private const long Timing = 0x10;
        private const long Sampling = 0x14;
        private const long WatchdogControl = 0x18, WatchdogThreshold = 0x1c;
        private const long ChannelSelect = 0x2C;
        private const long ResultFifo = 0x4C;
        private const uint Ready = 1 << 0;
        private const uint EndOfSampling = 1 << 1;
        private const uint EndOfConversion = 1 << 2;
        private const uint EndOfSequence = 1 << 3;
        private const uint Overrun = 1 << 4;
        private const uint Full = 1 << 5;
        private const uint Empty = 1 << 6;
        private const uint Watchdog = 1 << 7;
        private const uint InterruptFlags = Ready | EndOfSampling | EndOfConversion | EndOfSequence | Overrun | Watchdog;
        private const uint Enable = 1 << 0;
        private const uint Disable = 1 << 1;
        private const uint Start = 1 << 2;
        private const uint Stop = 1 << 3;
        private const uint TemperatureSensorEnable = 1 << 4;
        private const int HighReferenceChannel = 28;
        private const uint TemperatureSensorChannel = 29;
        private const uint HardwareTrigger = 1 << 11;
        private const uint Continuous = 1 << 20, AutoOff = 1 << 22, Discontinuous = 1 << 23;
        private const uint SequenceConfig = HardwareTrigger | Continuous | Discontinuous | (7u << 24) | (3u << 8);
        private const uint Wait = 1 << 21, OverrunOverwrite = 1 << 30;
        private const uint WatchdogEnable = 1 << 7, WatchdogSingleChannel = 1 << 6, WatchdogInside = 1u << 31;
        private const uint DmaEnable = 1;
        private const uint ConfigMask = SequenceConfig | Wait | AutoOff | OverrunOverwrite | DmaEnable | (0xfu << 4);
        private const uint SamplingMask = 0xff, ChannelMask = 0x1f;
        private const int FifoDepth = 16;
        private const int PtuInputBase = 4;
        private const ulong FlagClearCycles = 6;
        private const int NoPad = -1, PortA = 0, PortB = 1, PortC = 2, PortD = 3, PortE = 4;
        private const uint AnalogFunction = 0;
        // YTM32B1ME05 LQFP64, datasheet table 31. ADC1 channel 9 is not bonded on this package.
        private static readonly (int Port, int Pin)[] ADC0Pads =
        {
            (PortA, 0), (PortA, 1), (PortA, 6), (PortA, 7),
            (PortB, 0), (PortB, 1), (PortB, 2), (PortB, 3),
            (PortC, 0), (PortC, 1), (PortC, 2), (PortC, 3),
            (PortC, 14), (PortC, 15), (PortC, 16), (PortC, 17)
        };
        private static readonly (int Port, int Pin)[] ADC1Pads =
        {
            (PortA, 2), (PortA, 3), (PortD, 2), (PortD, 3),
            (PortC, 6), (PortC, 7), (PortD, 4), (PortB, 12),
            (PortB, 13), (NoPad, 0), (PortE, 2), (PortE, 6)
        };
        private readonly IMachine machine;
        private readonly YuntuIPC clocks;
        private readonly YuntuChipIntegration integration;
        private readonly int adcIndex;
        private readonly YuntuDMA dma;
        private readonly YuntuPinControl[] pinControls;
        private readonly (int Port, int Pin)[] padMap;
        private readonly int clockIndex, dmaRequest;
        private static readonly uint[] ClearableFlags = { Ready, EndOfSampling, EndOfConversion, EndOfSequence, Overrun, Watchdog };
        private readonly uint[] fifo = new uint[FifoDepth];
        private readonly (uint Value, bool FromPad)[] samples = new (uint, bool)[InputChannels];
        private readonly uint[] registers = new uint[0x50 / 4];
        private readonly YuntuCycleTimer conversion;
        private readonly YuntuCycleTimer triggerSynchronizer;
        private readonly YuntuCycleTimer[] flagClears = new YuntuCycleTimer[ClearableFlags.Length];
        private Phase phase;
        private ulong sourceFrequency, busSourceFrequency;
        private ulong conversionStartedAt, triggerStartedAt;
        private uint functionalDivider = 1, busDivider = 1;
        private uint slot, sequenceLength, channel, heldSample;
        private uint pendingClear, lastFifoWord, completedPtuSlots, nextDiscontinuousSlot, pendingTriggerRoute;
        private uint resetGeneration;
        private int resolutionShift;
        private int fifoHead, fifoCount;
        private bool settled, clockRunning, dmaRequested, ptuConversion, completionPending;
    }
}
