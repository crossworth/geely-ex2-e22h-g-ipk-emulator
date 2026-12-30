using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Analog
{
    public sealed class YuntuACMP : IDoubleWordPeripheral, IKnownSize, IGPIOReceiver, IDisposable
    {
        public YuntuACMP(IMachine machine, YuntuIPC clocks, int clockIndex,
                         YuntuResetController resetController, YuntuADC adc0, YuntuChipIntegration integration,
                         YuntuGPIO gpioA, YuntuGPIO gpioE, YuntuPinControl pinControlC = null,
                         YuntuPinControl pinControlD = null, YuntuPinControl pinControlE = null, YuntuGPIO gpioD = null)
        {
            this.machine = machine;
            this.clocks = clocks;
            this.clockIndex = clockIndex;
            this.resetController = resetController;
            this.adc0 = adc0;
            this.integration = integration;
            this.gpioA = gpioA;
            this.gpioD = gpioD;
            this.gpioE = gpioE;
            // The dedicated LQFP64 comparator inputs are PC4, PE8, PD7 and PD6.
            dedicatedPads = new (YuntuPinControl, int)[8];
            dedicatedPads[2] = (pinControlC, 4);
            dedicatedPads[3] = (pinControlE, 8);
            dedicatedPads[6] = (pinControlD, 7);
            dedicatedPads[7] = (pinControlD, 6);
            timer = new YuntuCycleTimer(machine.ClockSource, this, "ACMP sample", limit: 1,
                workMode: WorkMode.OneShot);
            timer.LimitReached += Advance;
            triggerSync = new YuntuCycleTimer(machine.ClockSource, this, "ACMP trigger synchronizer", limit: 1,
                workMode: WorkMode.OneShot);
            triggerSync.LimitReached += FinishTriggerSync;
            clocks.Connect(clockIndex, UpdateClock, ResetRegisters);
            machine.MachineReset += OnMachineReset;
            adc0.SamplesChanged += InputsChanged;
            integration.ACMPTriggerRouteChanged += UpdateTriggerRoute;
            for(var index = 0; index < dedicatedPads.Length; index++)
            {
                var (port, pin) = dedicatedPads[index];
                if(port != null)
                {
                    var input = index;
                    padMuxChanges[index] = changedPin =>
                    {
                        if(changedPin == pin && samples[input].FromPad)
                        {
                            InputsChanged();
                        }
                    };
                    port.OutputFunctionChanged += padMuxChanges[index];
                }
            }
            ResetRegisters();
        }

        public long Size => 0x24;
        public GPIO IRQ { get; } = new GPIO();
        public GPIO Output { get; } = new GPIO();
        public GPIO DMARequest { get; } = new GPIO();

        public void SynchronizeTimedAccesses() => YuntuCortexM.InstallTimedAccessHooks(machine, this, GetTimedAccess);

        private static Access GetTimedAccess(long offset) => offset switch
        {
            Control or Dac or Mux or Filter or DmaControl or InterruptEnable or Continuous => Access.Write,
            Status => Access.ReadAndWrite,
            _ => 0,
        };

        public void Reset()
        {
            IRQ.Unset();
            DMARequest.Unset();
        }

        public void Dispose()
        {
            machine.MachineReset -= OnMachineReset;
            adc0.SamplesChanged -= InputsChanged;
            integration.ACMPTriggerRouteChanged -= UpdateTriggerRoute;
            for(var index = 0; index < dedicatedPads.Length; index++)
            {
                if(dedicatedPads[index].Port is { } port)
                {
                    port.OutputFunctionChanged -= padMuxChanges[index];
                }
            }
        }

        public void OnGPIO(int number, bool value)
        {
            if(number != 0)
            {
                throw new ArgumentOutOfRangeException(nameof(number));
            }
            triggerInput = value;
            RouteTrigger();
        }

        public void SetSample(int channel, uint sample) => SetInput(channel, sample, fromPad: false);

        public void SetPadSample(int channel, uint sample) => SetInput(channel, sample, fromPad: true);

        private void SetInput(int channel, uint sample, bool fromPad)
        {
            if((uint)channel >= samples.Length || sample > YuntuADC.MaxSample)
            {
                throw new ArgumentOutOfRangeException((uint)channel >= samples.Length ? nameof(channel) : nameof(sample));
            }
            var shared = SharedAdcChannels[channel];
            if(shared >= 0)
            {
                if(fromPad)
                {
                    adc0.SetPadSample(shared, sample);
                }
                else
                {
                    adc0.SetSample(shared, sample);
                }
            }
            else
            {
                if(fromPad && dedicatedPads[channel].Port == null)
                {
                    throw new ArgumentOutOfRangeException(nameof(channel), "Channel has no configured LQFP64 pad.");
                }
                samples[channel] = (sample, fromPad);
                InputsChanged();
            }
        }

        public void SetReferenceMillivolts(uint externalReference, uint analogSupply)
        {
            machine.ClockSource.ExecuteInLock(() =>
            {
                if(referenceMillivolts != externalReference || analogSupplyMillivolts != analogSupply)
                {
                    referenceMillivolts = externalReference;
                    analogSupplyMillivolts = analogSupply;
                    InputsChanged();
                }
            });
        }

        public uint ReadDoubleWord(long offset)
        {
            if(offset == Status)
            {
                YuntuCortexM.SyncTimedAccess(machine.GetSystemBus(this));
            }
            clocks.CheckGuestBusClockAccess(this, clockIndex);
            switch(offset)
            {
                case Control: return control;
                case Dac: return dac;
                case Mux: return mux;
                case Filter: return filter;
                case DmaControl: return dmaControl;
                case Status: return flags | ((ContinuousEnabled ? results : expected) << 24)
                    | (ContinuousEnabled ? (uint)channel << 8 : 0) | (output ? 1u : 0);
                case InterruptEnable: return interrupts;
                case Continuous: return continuous;
                default: return 0;
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            var cpu = GetTimedAccess(offset) != 0 ? YuntuCortexM.SyncTimedAccess(machine.GetSystemBus(this)) : null;
            clocks.CheckGuestBusClockAccess(this, clockIndex);
            if(clocks.IsResetAsserted(clockIndex))
            {
                return;
            }
            switch(offset)
            {
                case Control:
                    var previous = control;
                    control = value & 0x303f33f3;
                    var changed = previous ^ control;
                    if((changed & ~(DirectOutput | EdgeSelection | ClockSelection | AutoDisable)) != 0)
                    {
                        RestartComparison();
                        UpdateTriggerClock();
                    }
                    else if((changed & ClockSelection) != 0)
                    {
                        UpdateClock();
                    }
                    if((changed & AutoDisable) != 0)
                    {
                        UpdateActivityPads();
                    }
                    if(changed != 0)
                    {
                        UpdatePadOutputs();
                    }
                    break;
                case Dac:
                    dac = value & 0xff03;
                    InputsChanged();
                    break;
                case Mux:
                    mux = value & 0x77;
                    InputsChanged();
                    break;
                case Filter:
                    if(FilterRunning)
                    {
                        timer.Enabled = false;
                        phase = Phase.Idle;
                    }
                    filterSamples = 0;
                    filter = value & 0x107ff;
                    ApplyFilter();
                    break;
                case DmaControl: dmaControl = value & 1; break;
                case Status:
                    flags &= ~(value & (ChannelFlags | EdgeFlags));
                    if(!ContinuousEnabled)
                    {
                        expected = value >> 24;
                    }
                    else if((value & ChannelFlags) != 0)
                    {
                        ResumeSampling();
                    }
                    break;
                case InterruptEnable: interrupts = value & (ContinuousInterrupt | EdgeInterrupt); break;
                case Continuous:
                    var next = value & 0xffffff07;
                    if(continuous != next)
                    {
                        continuous = next;
                        RestartComparison();
                    }
                    break;
            }
            UpdateSignals();
            if((offset == Control && triggerSync.Enabled)
                || (timer.Enabled && offset is Control or Dac or Mux or Filter or Continuous or Status))
            {
                // The next trigger, filter or channel sample may fall inside the current CPU block.
                cpu?.RequestTranslationBlockRestart(quiet: true);
            }
        }

        private void ResetRegisters()
        {
            timer.Reset();
            triggerSync.Reset();
            triggerPending = false;
            control = dac = mux = filter = dmaControl = flags = expected = results = rawResults = interrupts = 0;
            continuous = 0x18300000;
            channel = 0;
            filterSamples = 0;
            phase = Phase.Idle;
            raw = output = sampled = false;
            Output.Unset();
            UpdatePadOutputs();
            UpdateActivityPads();
            RouteTrigger();
            UpdateSignals();
        }

        private void OnMachineReset(IMachine _)
        {
            if(!resetController.WasPowerDownWake)
            {
                ResetRegisters();
            }
            UpdateSignals();
        }

        private void RestartComparison()
        {
            phase = Phase.Idle;
            timer.Enabled = false;
            sampled = output;
            filterSamples = 0;
            if((control & Enable) == 0)
            {
                raw = output = sampled = false;
                Output.Unset();
            }
            else if(ContinuousEnabled && Channels != 0)
            {
                channel = FirstChannel(Channels);
                Schedule(Phase.Sample, SamplePosition);
            }
            else
            {
                UpdateComparator();
                ApplyFilter();
            }
            UpdateActivityPads();
        }

        private void UpdateComparator()
        {
            if((control & Enable) == 0 || ContinuousEnabled)
            {
                return;
            }
            raw = Compare((int)(mux & 7), (int)((mux >> 4) & 7), raw);
            if(SampleMode == CommonMode || (SampleMode == WindowMode && triggerLevel && FunctionalClock.Frequency != 0))
            {
                LatchComparison();
            }
        }

        private void LatchComparison()
        {
            sampled = raw ^ ((control & Invert) != 0);
            ApplyFilter();
            UpdatePadOutputs();
        }

        private void ApplyFilter()
        {
            if((control & Enable) == 0 || ContinuousEnabled)
            {
                return;
            }
            if(FilterPeriod == 0 || FilterSampleCount == 0)
            {
                phase = Phase.Idle;
                timer.Enabled = false;
                SetOutput(sampled);
            }
            else if(phase == Phase.Idle)
            {
                if(sampled == output)
                {
                    Schedule(Phase.FilterIdle, FilterIdleCycles);
                }
                else
                {
                    Schedule(Phase.Filter, FilterPeriod);
                }
            }
            else if(phase == Phase.FilterIdle && sampled != output)
            {
                ResumePeriodicSampling(Phase.Filter, FilterIdleCycles, FilterPeriod);
            }
        }

        private void SampleFilter()
        {
            if(sampled != output)
            {
                filterSamples++;
                if(filterSamples < FilterSampleCount)
                {
                    Schedule(Phase.Filter, FilterPeriod);
                    return;
                }
            }
            filterSamples = 0;
            // Retain the sample grid without running callbacks while the input matches the output.
            Schedule(Phase.FilterIdle, FilterIdleCycles);
            SetOutput(sampled);
        }

        private void InputsChanged()
        {
            if(ContinuousEnabled)
            {
                ResumeSampling();
            }
            else
            {
                UpdateComparator();
            }
        }

        private void UpdateTriggerRoute()
        {
            triggerPending = false;
            triggerSync.Reset();
            RouteTrigger();
        }

        private void RouteTrigger()
        {
            switch(integration.ACMPTriggerSelect)
            {
                case 0:
                    SetTrigger(triggerInput);
                    break;
                case 1:
                case 2:
                    if(!triggerPending && triggerInput != triggerLevel)
                    {
                        triggerPending = true;
                        pendingTriggerLevel = triggerInput;
                        UpdateTriggerClock(newTransition: true);
                    }
                    break;
                default:
                    SetTrigger(false);
                    break;
            }
        }

        private void FinishTriggerSync()
        {
            triggerPending = false;
            SetTrigger(pendingTriggerLevel);
            // Keep the first transition until sampled, including a minimum-width CIM pulse.
            RouteTrigger();
        }

        private void SetTrigger(bool value)
        {
            if(triggerLevel == value)
            {
                return;
            }
            triggerLevel = value;
            if(!value || (control & Enable) == 0 || ContinuousEnabled || FunctionalClock.Frequency == 0)
            {
                return;
            }
            if(SampleMode == TriggerMode)
            {
                LatchComparison();
            }
            else if(SampleMode == WindowMode)
            {
                UpdateComparator();
            }
        }

        private void ResumeSampling()
        {
            if(phase == Phase.Quiescent)
            {
                ResumePeriodicSampling(Phase.Sample, QuietCycleLimit, ChannelPeriod);
            }
        }

        private void ResumePeriodicSampling(Phase nextPhase, ulong idleCycles, ulong samplePeriod)
        {
            var elapsed = idleCycles * timerDivider - timer.Value;
            var period = samplePeriod * timerDivider;
            phase = nextPhase;
            timer.SetNextInterval(period - elapsed % period);
        }

        private void SetOutput(bool next)
        {
            if(output != next)
            {
                output = next;
                flags |= next ? RisingFlag : FallingFlag;
                Output.Set(next);
                UpdatePadOutputs();
                UpdateSignals();
            }
        }

        private void UpdatePadOutputs()
        {
            bool? drive = (control & Enable) == 0 ? (bool?)null : (control & DirectOutput) != 0 ? sampled : output;
            gpioA.SetPeripheralDrive(1u << 4, 4, drive);
            gpioE.SetPeripheralDrive(1u << 3, 7, drive);
        }

        private void UpdateActivityPads()
        {
            // In one-shot mode AUTODIS lets the analog block turn off while its last result remains latched.
            var active = (control & Enable) != 0
                && (!ContinuousEnabled || !OneShot || (control & AutoDisable) == 0 || phase != Phase.Idle);
            gpioA.SetPeripheralDrive(1u << 11, 5, active);
            gpioD?.SetPeripheralDrive(1u << 16, 5, active);
        }

        private void Schedule(Phase next, ulong cycles)
        {
            phase = next;
            sampleStartedAt = machine.ClockSource.CurrentValue.Ticks;
            var (frequency, divider) = SampleClock;
            timerDivider = divider;
            timer.StartOneShot(Math.Max(1UL, cycles) * divider);
            SetSampleFrequency(frequency);
        }

        private void UpdateClock()
        {
            var (frequency, divider) = SampleClock;
            if(phase != Phase.Idle && divider != timerDivider)
            {
                if(phase == Phase.FilterIdle)
                {
                    ResumePeriodicSampling(Phase.Filter, FilterIdleCycles, FilterPeriod);
                }
                else
                {
                    ResumeSampling();
                }
                var remaining = (timer.Value + timerDivider - 1) / timerDivider;
                timer.RestartPhase();
                timer.Limit = remaining * divider;
            }
            timerDivider = divider;
            SetSampleFrequency(frequency);
            UpdateTriggerClock();
            if(SampleMode == WindowMode && triggerLevel)
            {
                UpdateComparator();
            }
        }

        private void SetSampleFrequency(ulong frequency)
        {
            if(frequency != 0 && timer.Frequency != frequency)
            {
                timer.SetFrequency(frequency);
            }
            timer.Enabled = phase != Phase.Idle && frequency != 0;
        }

        private void UpdateTriggerClock(bool newTransition = false)
        {
            var (frequency, divider) = integration.ACMPTriggerSelect == 1
                ? clocks.FastBusClock(clockIndex) : FunctionalClock;
            if(frequency != 0 && triggerSync.Frequency != frequency)
            {
                triggerSync.SetFrequency(frequency);
            }
            if(triggerPending && (newTransition || triggerSync.Limit != divider))
            {
                if(frequency != 0)
                {
                    triggerSync.StartOneShot(divider);
                }
                else
                {
                    triggerSync.RestartPhase();
                    triggerSync.Limit = divider;
                }
            }
            triggerSync.Enabled = triggerPending && frequency != 0;
        }

        private (ulong Frequency, uint Divider) SampleClock => FilterRunning && (filter & (1 << 16)) != 0
            ? clocks.FastBusClock(clockIndex) : FunctionalClock;

        private (ulong Frequency, uint Divider) FunctionalClock
        {
            get
            {
                switch((control >> 6) & 3)
                {
                    case 0: return clocks.FunctionalClockRatio(clockIndex);
                    case 1: return (clocks.SourceFrequency(2), 1);
                    case 2: return (clocks.SourceFrequency(4), 1);
                    default: return (0, 1);
                }
            }
        }

        private void Advance()
        {
            // An earlier callback on this tick can rearm the one-shot or stop its clock.
            if(sampleStartedAt == machine.ClockSource.CurrentValue.Ticks || SampleClock.Frequency == 0)
            {
                return;
            }
            switch(phase)
            {
                case Phase.Filter:
                    SampleFilter();
                    break;
                case Phase.FilterIdle:
                    Schedule(Phase.FilterIdle, FilterIdleCycles);
                    break;
                case Phase.Sample:
                    SampleChannel();
                    if(phase == Phase.Idle)
                    {
                        break;
                    }
                    if(!OneShot && Channels == (1u << channel))
                    {
                        // Count clock cycles without callbacks until the input or the pending flag changes.
                        Schedule(Phase.Quiescent, QuietCycleLimit);
                    }
                    else if(ChannelPeriod > SamplePosition)
                    {
                        Schedule(Phase.Switch, ChannelPeriod - SamplePosition);
                    }
                    else
                    {
                        SwitchChannel();
                    }
                    break;
                case Phase.Switch:
                    SwitchChannel();
                    break;
                case Phase.Quiescent:
                    Schedule(Phase.Sample, ChannelPeriod - QuietCycleLimit % ChannelPeriod);
                    break;
            }
        }

        private void SampleChannel()
        {
            var fixedPositive = (continuous & 2) != 0;
            var positive = fixedPositive ? (int)(mux & 7) : channel;
            var negative = fixedPositive ? channel : (int)((mux >> 4) & 7);
            var mask = 1u << channel;
            var inverted = (control & Invert) != 0;
            // POL inverts the reported output independently of the comparator's hysteresis.
            raw = Compare(positive, negative, (rawResults & mask) != 0);
            rawResults = raw ? rawResults | mask : rawResults & ~mask;
            output = sampled = raw ^ inverted;
            results = output ? results | mask : results & ~mask;
            Output.Set(output);
            UpdatePadOutputs();
            if(((results ^ expected) & mask) != 0)
            {
                flags |= mask << 16;
                UpdateSignals();
            }
        }

        private void SwitchChannel()
        {
            var remaining = Channels & (0xffu << (channel + 1));
            if(remaining == 0 && OneShot)
            {
                phase = Phase.Idle;
                UpdateActivityPads();
                return;
            }
            channel = FirstChannel(remaining != 0 ? remaining : Channels);
            Schedule(Phase.Sample, SamplePosition);
        }

        private bool Compare(int positive, int negative, bool previous)
        {
            var hysteresisMillivolts = ((control >> 16) & 3) switch
            {
                // YTM32B1ME0x datasheet, ACMP characteristics (typical values).
                0 => 15,
                1 => 26,
                2 => 41,
                _ => 0,
            };
            var hysteresis = (long)hysteresisMillivolts * SampleRange;
            var delta = Input((control >> 8) & 3, positive) - Input((control >> 12) & 3, negative);
            return previous ? delta >= -hysteresis : delta > ((control & SymmetricHysteresis) != 0 ? hysteresis : 0);
        }

        // Use millivolts scaled by the ADC code range to compare the two voltage references exactly.
        private long Input(uint source, int index)
        {
            if(source != 1)
            {
                var reference = (dac & DacSupplyReference) != 0 ? analogSupplyMillivolts : referenceMillivolts;
                return source == 0 && (dac & DacEnable) != 0 ? (long)(dac >> 8) * reference * (SampleRange / 256) : 0;
            }
            var shared = SharedAdcChannels[index];
            return (long)(shared >= 0 ? adc0.GetAnalogInput(shared) : DedicatedInput(index)) * referenceMillivolts;
        }

        private uint DedicatedInput(int index)
        {
            var sample = samples[index];
            var (port, pin) = dedicatedPads[index];
            return sample.FromPad && !port.IsSelected(pin, AnalogFunction) ? 0 : sample.Value;
        }

        private void UpdateSignals()
        {
            var edge = ((control >> 28) & 3) << 1;
            var enabled = (control & Enable) != 0;
            var edgePending = (interrupts & EdgeInterrupt) != 0 && (flags & edge) != 0;
            var continuousPending = ContinuousEnabled && (interrupts & ContinuousInterrupt) != 0 && (flags & ChannelFlags) != 0;
            if(enabled && continuousPending && OneShot && (control & AutoDisable) != 0 && phase != Phase.Idle)
            {
                phase = Phase.Idle;
                timer.Enabled = false;
                UpdateActivityPads();
            }
            IRQ.Set(enabled && (edgePending || continuousPending));
            DMARequest.Set(enabled && !ContinuousEnabled && dmaControl != 0
                && (edge == RisingFlag || edge == FallingFlag) && (flags & edge) != 0);
        }

        private static int FirstChannel(uint channels)
        {
            var index = 0;
            while((channels & (1u << index)) == 0)
            {
                index++;
            }
            return index;
        }

        private bool ContinuousEnabled => (continuous & Enable) != 0;
        private bool OneShot => (continuous & OneShotMode) != 0;
        private bool FilterRunning => phase == Phase.Filter || phase == Phase.FilterIdle;
        private ulong FilterPeriod => filter & 0xff;
        private uint FilterSampleCount => (filter >> 8) & 7;
        private ulong FilterIdleCycles => QuietCycleLimit / FilterPeriod * FilterPeriod;
        private uint SampleMode => (control >> 4) & 3;
        private uint Channels => (continuous >> 8) & 0xff;
        private uint ChannelPeriod => Math.Max(1u, (continuous >> 16) & 0xff);
        private uint SamplePosition => Math.Max(1u, Math.Min(ChannelPeriod, continuous >> 24));

        private const int Control = 0, Dac = 4, Mux = 8, Filter = 0xc, DmaControl = 0x10;
        private const int Status = 0x18, InterruptEnable = 0x1c, Continuous = 0x20;
        private const uint CommonMode = 0, TriggerMode = 1, WindowMode = 2;
        private const uint Enable = 1, SymmetricHysteresis = 1 << 18, Invert = 1 << 19, DirectOutput = 1 << 20;
        private const uint OneShotMode = 1 << 2, AutoDisable = 1 << 21;
        private const uint ClockSelection = 3u << 6;
        private const uint EdgeSelection = 3u << 28;
        private const uint DacEnable = 1, DacSupplyReference = 2;
        private const uint AnalogFunction = 0;
        private const uint EdgeInterrupt = 1, ContinuousInterrupt = 1 << 16;
        private const uint RisingFlag = 2, FallingFlag = 4, EdgeFlags = 6, ChannelFlags = 0xff0000;
        private const ulong QuietCycleLimit = 1UL << 40;
        private const int SampleRange = (int)YuntuADC.MaxSample + 1;
        private const uint NominalMillivolts = 3300;
        // ACMP0 inputs 0, 1, 4 and 5 share physical pads with ADC0.
        private static readonly int[] SharedAdcChannels = { 0, 1, -1, -1, 11, 10, -1, -1 };
        private readonly (uint Value, bool FromPad)[] samples = new (uint, bool)[8];
        private readonly (YuntuPinControl Port, int Pin)[] dedicatedPads;
        private readonly Action<int>[] padMuxChanges = new Action<int>[8];
        private readonly IMachine machine;
        private readonly YuntuIPC clocks;
        private readonly int clockIndex;
        private readonly YuntuResetController resetController;
        private readonly YuntuADC adc0;
        private readonly YuntuChipIntegration integration;
        private readonly YuntuGPIO gpioA, gpioD, gpioE;
        private readonly YuntuCycleTimer timer;
        private readonly YuntuCycleTimer triggerSync;
        private uint referenceMillivolts = NominalMillivolts, analogSupplyMillivolts = NominalMillivolts;
        private uint timerDivider = 1;
        private ulong sampleStartedAt;
        private uint control, dac, mux, filter, filterSamples, dmaControl, flags, expected, results, rawResults, interrupts, continuous;
        private int channel;
        private bool raw, output, sampled;
        private bool triggerInput, triggerLevel, triggerPending, pendingTriggerLevel;
        private Phase phase;

        private enum Phase { Idle, Filter, FilterIdle, Sample, Switch, Quiescent }
    }
}
