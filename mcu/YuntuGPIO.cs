using System;
using System.Numerics;
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.DMA;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.GPIOPort
{
    public sealed class YuntuGPIO : IDoubleWordPeripheral, IKnownSize, IGPIOReceiver, IDisposable
    {
        public YuntuGPIO(IMachine machine, YuntuDMA dma, int dmaSource, YuntuIPC clocks, YuntuPinControl mux)
        {
            this.machine = machine;
            this.dma = dma;
            this.dmaSource = dmaSource;
            this.clocks = clocks;
            this.mux = mux;
            mux.PadConfigurationChanged += RefreshPad;
            clocks.Connect(ClockIndex, UpdateFilterClock, Reset);
        }

        public long Size => 0x100;
        public GPIO IRQ { get; } = new GPIO();
        public event Action<uint> OutputsChanged;
        // A dominant bus driver can release a low pin without ever driving it high.
        public event Action<uint> DrivenLowChanged;
        public event Action<int, bool> ExternalInputChanged;
        internal event Action<int, bool, bool> ExternalInputObserved;
        internal event Action<uint, bool> PadInputsChanged;

        public bool IsDrivingHigh(int pin) => (DrivenHigh & (1u << pin)) != 0;
        public bool IsDrivingLow(int pin) => (DrivenLow & (1u << pin)) != 0;
        public bool IsExternalHigh(int pin) => (external & (1u << pin)) != 0;
        internal bool IsPadInputHigh(int pin) => (SampledPadInput & (1u << pin)) != 0;
        internal bool HasExternalLevel(int pin) => (externalLevels & (1u << pin)) != 0;

        public void Dispose() => mux.PadConfigurationChanged -= RefreshPad;

        public void SetPeripheralDrive(uint pins, uint function, bool? high)
        {
            if(function <= GPIOFunction)
            {
                return;
            }
            var drive = high.HasValue ? high.Value ? PeripheralDrive.High : PeripheralDrive.Low : PeripheralDrive.Released;
            uint selected = 0;
            while(pins != 0)
            {
                var pin = BitOperations.TrailingZeroCount(pins);
                var bit = 1u << pin;
                pins &= ~bit;
                peripheralSources[pin, function] = drive;
                if(mux.IsSelected(pin, function))
                {
                    selected |= bit;
                }
            }
            UpdatePadState(selected, drive, digitalInputs, gpioPins, pullUps);
        }

        private void RefreshPad(int pin, bool muxChanged)
        {
            var bit = 1u << pin;
            var function = mux.SelectedFunction(pin);
            var nextDigital = (digitalInputs & ~bit) | (function != 0 ? bit : 0);
            var nextGPIO = (gpioPins & ~bit) | (function == GPIOFunction ? bit : 0);
            var nextPullUps = (pullUps & ~bit) | (mux.HasPullUp(pin) ? bit : 0);
            var previous = SampledPadInput;
            UpdatePadState(bit, peripheralSources[pin, function], nextDigital, nextGPIO, nextPullUps);
            NotifyPadInputs(previous, muxChanged ? bit : 0);
        }

        private void UpdatePadState(uint pins, PeripheralDrive drive, uint nextDigital, uint nextGPIO, uint nextPullUps)
        {
            if((pins & filterEnabled) != 0)
            {
                SyncTime();
            }
            var nextEnable = (peripheralEnable & ~pins) | (drive == PeripheralDrive.Low || drive == PeripheralDrive.High ? pins : 0);
            var nextHigh = (peripheralHigh & ~pins) | (drive == PeripheralDrive.High ? pins : 0);
            if(nextEnable == peripheralEnable && nextHigh == peripheralHigh
                && nextDigital == digitalInputs && nextGPIO == gpioPins && nextPullUps == pullUps)
            {
                return;
            }
            var previousInput = Input;
            var previousPad = PadInput;
            var previousOutputs = Drives;
            digitalInputs = nextDigital;
            gpioPins = nextGPIO;
            pullUps = nextPullUps;
            peripheralEnable = nextEnable;
            peripheralHigh = nextHigh;
            UpdatePadInputs(previousPad, previousInput, previousOutputs);
        }

        public void Reset()
        {
            resetGeneration++;
            var previous = Drives;
            if(filterEnabled != 0)
            {
                SetPortWatchpoints(false);
                var filteredPins = filterEnabled;
                while(filteredPins != 0)
                {
                    var pin = BitOperations.TrailingZeroCount(filteredPins);
                    filteredPins &= filteredPins - 1;
                    SetPinWatchpoints(pin, false);
                }
            }
            output = outputEnable = flags = inverted = 0;
            interruptPins = dmaPins = 0;
            inputEnable = uint.MaxValue;
            filterEnabled = filterLevels = filterPending = 0;
            foreach(var filter in filters)
            {
                filter?.Reset();
            }
            Array.Clear(pinControl, 0, pinControl.Length);
            IRQ.Unset();
            NotifyOutputs(previous);
        }

        public uint ReadDoubleWord(long offset)
        {
            var timedCpu = filterEnabled != 0 && offset is InputRegister or InterruptFlags ? TrySyncTimedAccess() : null;
            clocks.CheckGuestBusClockAccess(this, ClockIndex);
            switch(offset)
            {
                case OutputRegister: return output;
                case InputRegister:
                    if(timedCpu == null)
                    {
                        SyncFilterTime();
                    }
                    return Input;
                case OutputEnable: return outputEnable;
                case InputEnable: return inputEnable;
                case InterruptFlags:
                    if(timedCpu == null)
                    {
                        SyncFilterTime();
                    }
                    return flags;
                default: return offset >= PinControl ? pinControl[(offset - PinControl) / 4] : 0;
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            var timed = IsTimedWrite(offset, value);
            var timedCpu = timed ? TrySyncTimedAccess() : null;
            clocks.CheckGuestBusClockAccess(this, ClockIndex);
            if(clocks.IsPowerDown || clocks.IsResetAsserted(ClockIndex))
            {
                return;
            }
            if((timed || filterEnabled != 0) && timedCpu == null)
            {
                SyncTime();
            }
            var previous = Input;
            var previousPad = PadInput;
            var previousOutputs = Drives;
            switch(offset)
            {
                case OutputRegister: output = value; break;
                case SetOutput: output |= value; break;
                case ClearOutput: output &= ~value; break;
                case ToggleOutput: output ^= value; break;
                case OutputEnable: outputEnable = value; break;
                case InputEnable: inputEnable = value; break;
                case InterruptFlags: flags &= ~value; break;
                default:
                    if(offset < PinControl)
                    {
                        return;
                    }
                    WritePinControl((int)(offset - PinControl) / 4, value);
                    break;
            }
            var maySchedule = timedCpu != null && (previousPad != PadInput || previous != Input || previousOutputs != Drives);
            UpdatePadInputs(previousPad, previous, previousOutputs);
            if(maySchedule)
            {
                // Publish pad and DMA changes before bounding the next CPU block by their deadlines.
                timedCpu.RequestTranslationBlockRestart(quiet: true);
            }
        }

        public void OnGPIO(int number, bool value) => SetExternalDrive(number, value);

        public void ReleaseExternalInput(int number) => SetExternalDrive(number, null);

        private void SetExternalDrive(int number, bool? value)
        {
            if((uint)number >= PinCount)
            {
                throw new ArgumentOutOfRangeException(nameof(number));
            }
            var bit = 1u << number;
            var wasDriven = (externalLevels & bit) != 0;
            if(!value.HasValue && !wasDriven)
            {
                return;
            }
            var previous = Input;
            var previousPad = PadInput;
            var previousOutputs = Drives;
            var previousSample = SampledPadInput;
            var function = mux.SelectedFunction(number);
            var pulledHigh = (pullUps & digitalInputs & bit) != 0;
            var previousExternalHigh = wasDriven ? (external & bit) != 0 : pulledHigh;
            var high = value ?? pulledHigh;
            var changed = previousExternalHigh != high;
            externalLevels = value.HasValue ? externalLevels | bit : externalLevels & ~bit;
            external = value == true ? external | bit : external & ~bit;
            UpdatePadInputs(previousPad, previous, previousOutputs);
            NotifyPadInputs(previousSample);
            if(changed)
            {
                ExternalInputChanged?.Invoke(number, high);
            }
            if(changed || wasDriven != value.HasValue)
            {
                // A GPIO DMA request can switch the mux during this edge. The newly selected
                // peripheral sees the current level, but did not observe the transition.
                var edge = changed && value.HasValue && (wasDriven || pulledHigh) && function == mux.SelectedFunction(number);
                ExternalInputObserved?.Invoke(number, high, edge);
            }
        }

        private uint GPIOOutputEnable => outputEnable & gpioPins;
        // Digital peripheral inputs track the external source and bias, separate from GPIO output readback.
        private uint SampledPadInput => (external | (pullUps & ~externalLevels)) & digitalInputs;
        private uint PadInput => (SampledPadInput & ~(GPIOOutputEnable | peripheralEnable)) | (DrivenHigh & digitalInputs);
        private uint Input => (((PadInput & ~filterEnabled) | filterLevels) ^ inverted) & inputEnable & digitalInputs;
        private uint DrivenHigh => (output & GPIOOutputEnable) | peripheralHigh;
        private uint DrivenLow => (GPIOOutputEnable | peripheralEnable) & ~DrivenHigh;
        private (uint High, uint Low) Drives => (DrivenHigh, DrivenLow);

        private void WritePinControl(int pin, uint value)
        {
            var bit = 1u << pin;
            var previous = pinControl[pin];
            var previousFilters = filterEnabled;
            pinControl[pin] = value & 0x1f01001f;
            var mode = value & 0xf;
            interruptPins = IsInterruptMode(mode) ? interruptPins | bit : interruptPins & ~bit;
            dmaPins = mode >= 1 && mode <= 3 ? dmaPins | bit : dmaPins & ~bit;
            inverted = (value & InvertInput) != 0 ? inverted | bit : inverted & ~bit;
            if((value & FilterEnable) == 0)
            {
                filterEnabled &= ~bit;
                filterLevels &= ~bit;
                CancelFilter(pin);
            }
            else if((previous & FilterEnable) == 0)
            {
                filterLevels |= PadInput & bit;
                filterEnabled |= bit;
            }
            else if(((previous ^ value) & FilterWidthMask) != 0)
            {
                StartQualification(pin);
            }
            if(filterEnabled != previousFilters)
            {
                SetPinWatchpoints(pin, (filterEnabled & bit) != 0);
                if((filterEnabled == 0) != (previousFilters == 0))
                {
                    SetPortWatchpoints(filterEnabled != 0);
                }
            }
        }

        private void SetPortWatchpoints(bool enabled)
        {
            for(var offset = OutputRegister; offset <= InterruptFlags; offset += sizeof(uint))
            {
                var access = offset switch
                {
                    InputRegister => Access.Read,
                    InterruptFlags => Access.ReadAndWrite,
                    _ => Access.Write,
                };
                SetFilterWatchpoint(this, offset, access, enabled);
            }
        }

        private void SetPinWatchpoints(int pin, bool enabled)
        {
            SetFilterWatchpoint(this, PinControl + pin * sizeof(uint), Access.Write, enabled);
            mux.SetFilteredPadWrite(pin, enabled);
        }

        private void SetFilterWatchpoint(IPeripheral peripheral, int offset, Access access, bool enabled)
        {
            if(machine.TryGetByName("sysbus.cpu", out YuntuCortexM cpu) && cpu.SupportsMMIOPrefixSync)
            {
                return;
            }
            var bus = machine.SystemBus;
            foreach(var point in machine.GetPeripheralRegistrationPoints(bus, peripheral))
            {
                if(point is BusRangeRegistration region && region.Offset == 0)
                {
                    var address = region.Range.StartAddress + (uint)offset;
                    if(enabled)
                    {
                        bus.AddWatchpointHook(address, SysbusAccessWidth.DoubleWord, access, YuntuCortexM.BeforeTimedAccess);
                    }
                    else
                    {
                        bus.RemoveWatchpointHook(address, YuntuCortexM.BeforeTimedAccess);
                    }
                }
            }
        }

        private void UpdatePadInputs(uint previousPad, uint previousInput, (uint High, uint Low) previousOutputs)
        {
            UpdatePadFilters(PadInput ^ previousPad);
            UpdatePins(previousInput, previousOutputs);
        }

        private void NotifyPadInputs(uint previous, uint remuxed = 0)
        {
            var changed = (SampledPadInput ^ previous) | remuxed;
            if(changed != 0)
            {
                PadInputsChanged?.Invoke(changed, remuxed != 0);
            }
        }

        private void UpdatePadFilters(uint changed)
        {
            if(clocks.IsPowerDown)
            {
                return;
            }
            changed &= filterEnabled;
            for(var pin = 0; changed != 0; pin++, changed >>= 1)
            {
                if((changed & 1) != 0)
                {
                    StartQualification(pin);
                }
            }
        }

        private void StartQualification(int pin)
        {
            var bit = 1u << pin;
            if(((PadInput ^ filterLevels) & bit) == 0)
            {
                CancelFilter(pin);
                return;
            }
            var timer = filters[pin];
            if(timer == null)
            {
                timer = new YuntuCycleTimer(machine.ClockSource, this, $"GPIO pin {pin} filter",
                    limit: 1, workMode: WorkMode.OneShot);
                timer.LimitReached += () => QualifyInput(pin);
                filters[pin] = timer;
            }
            timer.Enabled = false;
            timer.RestartPhase();
            var samples = ((pinControl[pin] & FilterWidthMask) >> 24) + 1;
            var (frequency, divider) = clocks.FunctionalClockRatio(ClockIndex);
            timer.SetNextInterval(samples * divider);
            filterStartedAt[pin] = machine.ClockSource.CurrentValue.Ticks;
            filterPending |= bit;
            UpdateTimerClock(timer, frequency);
            if(timer.Enabled && machine.GetSystemBus(this).TryGetCurrentCPU(out var cpu) && cpu is TranslationCPU translatingCPU)
            {
                translatingCPU.RequestTranslationBlockRestart(quiet: true);
            }
        }

        private void CancelFilter(int pin)
        {
            filterPending &= ~(1u << pin);
            if(filters[pin] != null)
            {
                filters[pin].Enabled = false;
            }
        }

        private void QualifyInput(int pin)
        {
            var bit = 1u << pin;
            // A queued expiry can outlive cancellation or a new window started on this tick.
            // The replacement timer can also be disabled while the GPIO clock is gated.
            if((filterPending & bit) == 0 || filterStartedAt[pin] == machine.ClockSource.CurrentValue.Ticks)
            {
                return;
            }
            var previous = Input;
            filterPending &= ~bit;
            filterLevels = (filterLevels & ~bit) | (PadInput & bit);
            UpdatePins(previous, Drives);
        }

        private void UpdateFilterClock()
        {
            if(clocks.IsPowerDown)
            {
                IRQ.Unset();
            }
            var (frequency, divider) = clocks.FunctionalClockRatio(ClockIndex);
            var previousDivider = filterDivider;
            filterDivider = divider;
            var pending = filterPending;
            for(var pin = 0; pending != 0; pin++, pending >>= 1)
            {
                if((pending & 1) != 0)
                {
                    var timer = filters[pin];
                    if(divider != previousDivider)
                    {
                        // Retain completed filter samples across an IPC divider reload.
                        var remaining = (timer.Value + previousDivider - 1) / previousDivider;
                        timer.RestartPhase();
                        timer.SetNextInterval(remaining * divider);
                    }
                    UpdateTimerClock(timer, frequency);
                }
            }
        }

        private static void UpdateTimerClock(YuntuCycleTimer timer, ulong frequency)
        {
            if(frequency != 0 && timer.Frequency != frequency)
            {
                timer.SetFrequencyPreservingPhase(frequency);
            }
            timer.Enabled = frequency != 0;
        }

        private void SyncFilterTime()
        {
            if(filterPending != 0)
            {
                SyncTime();
            }
        }

        private bool IsTimedWrite(long offset, uint value)
        {
            if((offset & (sizeof(uint) - 1)) != 0)
            {
                return false;
            }
            if(offset >= PinControl && offset < PinControl + PinCount * sizeof(uint))
            {
                var pin = 1u << (int)((offset - PinControl) / sizeof(uint));
                return ((filterEnabled | interruptPins) & pin) != 0 || IsInterruptMode(value & 0xf);
            }
            if(filterEnabled != 0 && offset >= OutputRegister && offset <= InterruptFlags && offset != InputRegister)
            {
                return true;
            }

            var observedPins = OutputsChanged == null && DrivenLowChanged == null ? interruptPins | dmaPins : uint.MaxValue;
            return offset switch
            {
                OutputRegister => (GPIOOutputEnable & observedPins) != 0,
                SetOutput or ClearOutput or ToggleOutput => (value & GPIOOutputEnable & observedPins) != 0,
                OutputEnable => (gpioPins & observedPins) != 0,
                InputEnable => ((value ^ inputEnable) & digitalInputs & (interruptPins | dmaPins)) != 0,
                InterruptFlags => (value & interruptPins) != 0,
                _ => false,
            };
        }

        private YuntuCortexM TrySyncTimedAccess()
        {
            var bus = machine.GetSystemBus(this);
            return bus.TryGetTransactionInitiator(out var initiator) && initiator is YuntuCortexM cpu
                && cpu.TrySyncTimeBeforeTimedMMIO() ? cpu : null;
        }

        private void SyncTime()
        {
            if(machine.GetSystemBus(this).TryGetCurrentCPU(out var cpu))
            {
                cpu.SyncTime();
            }
        }

        private void NotifyOutputs((uint High, uint Low) previous)
        {
            if(DrivenHigh != previous.High) OutputsChanged?.Invoke(DrivenHigh);
            if(DrivenLow != previous.Low) DrivenLowChanged?.Invoke(DrivenLow);
        }

        private static bool IsInterruptMode(uint mode) => mode >= 8 && mode <= 12;

        private void UpdatePins(uint previous, (uint High, uint Low) previousOutputs)
        {
            if(clocks.IsPowerDown)
            {
                NotifyOutputs(previousOutputs);
                return;
            }
            var current = Input;
            var changed = previous ^ current;
            var armed = inputEnable & digitalInputs & (interruptPins | dmaPins);
            var dmaRequested = false;
            while(armed != 0)
            {
                var pin = BitOperations.TrailingZeroCount(armed);
                var bit = 1u << pin;
                armed &= ~bit;
                var mode = pinControl[pin] & 0xf;
                var high = (current & bit) != 0;
                var edge = (changed & bit) != 0;
                if((mode == 8 && !high) || (mode == 12 && high)
                    || (edge && (mode == 3 || mode == 11
                                 || (high && (mode == 1 || mode == 9))
                                 || (!high && (mode == 2 || mode == 10)))))
                {
                    flags |= bit;
                    dmaRequested |= (dmaPins & bit) != 0;
                }
            }
            // IRQ and output consumers can reset the port before its DMA pulse is delivered.
            var generation = resetGeneration;
            IRQ.Set((flags & interruptPins) != 0);
            if(generation != resetGeneration) return;
            NotifyOutputs(previousOutputs);
            if(dmaRequested && generation == resetGeneration)
            {
                dma.PulseRequest(dmaSource);
            }
        }

        private const int PinCount = 32;
        private const int ClockIndex = 17;
        private const uint GPIOFunction = 1;
        private const int OutputRegister = 0x00;
        private const int SetOutput = 0x04;
        private const int ClearOutput = 0x08;
        private const int ToggleOutput = 0x0c;
        private const int InputRegister = 0x10;
        private const int OutputEnable = 0x14;
        private const int InputEnable = 0x18;
        private const int InterruptFlags = 0x1c;
        private const int PinControl = 0x80;
        private const uint InvertInput = 1 << 4;
        private const uint FilterEnable = 1 << 16;
        private const uint FilterWidthMask = 0x1f000000;
        private readonly IMachine machine;
        private readonly YuntuDMA dma;
        private readonly int dmaSource;
        private readonly YuntuIPC clocks;
        private readonly YuntuPinControl mux;
        private readonly PeripheralDrive[,] peripheralSources = new PeripheralDrive[PinCount, 8];
        private readonly uint[] pinControl = new uint[PinCount];
        private readonly YuntuCycleTimer[] filters = new YuntuCycleTimer[PinCount];
        private readonly ulong[] filterStartedAt = new ulong[PinCount];
        private uint resetGeneration;
        private uint output, outputEnable, flags, inverted, external;
        private uint externalLevels;
        private uint digitalInputs, gpioPins, pullUps;
        private uint interruptPins, dmaPins;
        private uint filterEnabled, filterLevels, filterPending;
        private uint filterDivider = 1;
        private uint peripheralEnable, peripheralHigh;
        private uint inputEnable = uint.MaxValue;

        private enum PeripheralDrive : byte { Released, Low, High }
    }
}
