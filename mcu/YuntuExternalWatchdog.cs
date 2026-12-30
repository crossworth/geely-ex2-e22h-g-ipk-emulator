using System;
using System.Linq;
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Timers
{
    public sealed class YuntuExternalWatchdog : IDoubleWordPeripheral, IKnownSize, IDisposable
    {
        public YuntuExternalWatchdog(IMachine machine, YuntuIPC clocks, int clockIndex,
            YuntuGPIO gpioA, YuntuPinControl muxA, YuntuGPIO gpioC, YuntuPinControl muxC,
            YuntuGPIO gpioE, YuntuPinControl muxE)
        {
            this.machine = machine;
            this.clocks = clocks;
            this.clockIndex = clockIndex;
            inputs = new[] { (gpioA, muxA, 3, 4u), (gpioC, muxC, 4, 5u), (gpioE, muxE, 5, 7u) };
            outputs = new[] { (gpioA, 2, 4u), (gpioA, 4, 5u), (gpioE, 4, 7u) };
            foreach(var pad in inputs)
            {
                pad.Port.ExternalInputObserved += OnInputObserved;
                pad.Mux.PadConfigurationChanged += OnPadConfigurationChanged;
            }
            counter = new LimitTimer(machine.ClockSource, 1, this, "EWDG counter",
                limit: 256 * 256, direction: Direction.Ascending, eventEnabled: true);
            counter.LimitReached += OnTimeout;
            service = new YuntuCycleTimer(machine.ClockSource, this, "EWDG service", limit: 1,
                workMode: WorkMode.OneShot);
            clocks.Connect(clockIndex, UpdateClocks);
            Reset();
        }

        public long Size => 0x14;
        public GPIO IRQ { get; } = new GPIO();
        public GPIO OutputB { get; } = new GPIO();

        public void SynchronizeTimedWrites()
        {
            if(machine["sysbus.cpu"] is YuntuCortexM { SupportsMMIOPrefixSync: true })
            {
                return;
            }
            var bus = machine.SystemBus;
            foreach(var point in machine.GetPeripheralRegistrationPoints(bus, this))
            {
                if(point is BusRangeRegistration region && region.Offset == 0)
                {
                    for(var offset = 0; offset < Size; offset += sizeof(uint))
                    {
                        if(IsTimedWrite(offset))
                        {
                            bus.AddWatchpointHook(region.Range.StartAddress + (uint)offset, SysbusAccessWidth.DoubleWord,
                                Access.Write, YuntuCortexM.BeforeTimedAccess);
                        }
                    }
                }
            }
        }

        public void Dispose()
        {
            foreach(var pad in inputs)
            {
                pad.Port.ExternalInputObserved -= OnInputObserved;
                pad.Mux.PadConfigurationChanged -= OnPadConfigurationChanged;
            }
        }

        public void Reset()
        {
            counter.Reset();
            service.Reset();
            control = clockControl = 0;
            compareLow = 0;
            compareHigh = byte.MaxValue;
            controlWritten = clockWritten = lowWritten = highWritten = faulted = false;
            UpdateOutputs();
        }

        public uint ReadDoubleWord(long offset)
        {
            switch(offset)
            {
                case Control: return control;
                case ClockControl: return clockControl;
                default: return 0;
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            var bus = machine.GetSystemBus(this);
            bus.TryGetCurrentCPU(out var cpu);
            var timedWrite = IsTimedWrite(offset);
            var nativeTimeSynchronized = timedWrite && cpu is YuntuCortexM { SupportsMMIOPrefixSync: true } yuntuCpu
                && bus.TryGetTransactionInitiator(out var initiator) && ReferenceEquals(initiator, yuntuCpu)
                && yuntuCpu.TrySyncTimeBeforeTimedMMIO();
            if(!nativeTimeSynchronized)
            {
                cpu?.SyncTime();
            }
            machine.ClockSource.ExecuteInLock(() => WriteRegister(offset, value));
            if(timedWrite && cpu is TranslationCPU translatingCPU)
            {
                // Recompute the CPU grant after applying the new service or counter deadline.
                translatingCPU.RequestTranslationBlockRestart(quiet: true);
            }
        }

        private static bool IsTimedWrite(long offset) => offset is Service or CompareLow or CompareHigh or Control or ClockControl;

        private void WriteRegister(long offset, uint value)
        {
            switch(offset)
            {
                case Service:
                    WriteService((byte)value);
                    break;
                case CompareLow:
                    LockOnWrite(ref lowWritten);
                    compareLow = (byte)value;
                    break;
                case CompareHigh:
                    LockOnWrite(ref highWritten);
                    compareHigh = (byte)value;
                    UpdateCounterLimit();
                    break;
                case Control:
                    WriteControl(value & ControlMask);
                    break;
                case ClockControl:
                    LockOnWrite(ref clockWritten);
                    clockControl = value & (SelectSxosc | PrescalerMask);
                    UpdateCounterLimit();
                    UpdateClocks();
                    break;
            }
        }

        private void WriteControl(uint value)
        {
            var wasEnabled = Enabled;
            var changed = (control ^ value) & FixedControlMask;
            if(controlWritten && (changed & ~(wasEnabled ? Enable : 0u)) != 0)
            {
                throw new BusAccessException(BusAccessError.GenericError);
            }
            control = value;
            controlWritten = true;
            if(Enabled && !wasEnabled)
            {
                counter.ResetValue();
                UpdateCounterLimit();
            }
            if(!Enabled)
            {
                service.Enabled = false;
            }
            UpdateClocks();
            EvaluateInput();
            UpdateOutputs();
        }

        private void WriteService(byte key)
        {
            if(!Enabled || faulted || !busClockRunning)
            {
                return;
            }
            if(!service.Enabled)
            {
                if(key == FirstKey)
                {
                    // A second key on cycle 15 is valid. Expire the sequence on the following cycle.
                    service.StartOneShot(ServiceDeadline * busDivider);
                }
                return;
            }
            service.Enabled = false;
            if(key != SecondKey)
            {
                return;
            }
            if(counter.Value / OscillatorDivider < compareLow)
            {
                AssertFault();
                return;
            }
            counter.ResetValue();
        }

        private void UpdateCounterLimit()
        {
            var limit = (compareHigh + 1u) * OscillatorDivider;
            if(Enabled && counter.Value >= limit)
            {
                AssertFault();
            }
            counter.Limit = limit;
        }

        private void UpdateClocks()
        {
            var oscillator = clocks.SourceFrequency((clockControl & SelectSxosc) != 0 ? 4 : 2);
            if(oscillator != 0 && oscillator != counter.Frequency)
            {
                counter.Frequency = oscillator;
            }
            counter.Enabled = Enabled && !faulted && oscillator != 0;
            var (sourceFrequency, divider) = clocks.SlowBusClock(clockIndex);
            busClockRunning = sourceFrequency != 0;
            if(!busClockRunning)
            {
                service.Enabled = false;
            }
            else
            {
                if(busDivider != divider && service.Enabled)
                {
                    var remainingBusCycles = (service.Value + busDivider - 1) / busDivider;
                    service.RestartPhase();
                    service.SetNextInterval(remainingBusCycles * divider);
                }
                if(service.Frequency != sourceFrequency)
                {
                    service.SetFrequencyPreservingPhase(sourceFrequency);
                }
            }
            busDivider = divider;
        }

        private void OnTimeout()
        {
            // A coincident CTRL write can stop the counter before Renode delivers this expiry.
            if(counter.Enabled && compareHigh != byte.MaxValue)
            {
                AssertFault();
            }
        }

        private void OnPadConfigurationChanged(int pin, bool muxChanged) => EvaluateInput();
        private void OnInputObserved(int _, bool high, bool transition) => EvaluateInput();

        private void EvaluateInput()
        {
            var assertedHigh = (control & InputPolarity) != 0;
            if(Enabled && !faulted && (control & InputEnable) != 0 &&
                inputs.Any(pad => pad.Mux.IsSelected(pad.Pin, pad.Function)
                    && (pad.Port.HasExternalLevel(pad.Pin) ? pad.Port.IsExternalHigh(pad.Pin) : pad.Mux.HasPullUp(pad.Pin)) == assertedHigh))
            {
                AssertFault();
            }
        }

        private void AssertFault()
        {
            faulted = true;
            counter.Enabled = service.Enabled = false;
            UpdateOutputs();
        }

        private void UpdateOutputs()
        {
            OutputB.Set(!faulted);
            bool? drive = Enabled || faulted ? !faulted : (bool?)null;
            foreach(var pad in outputs)
            {
                pad.Port.SetPeripheralDrive(1u << pad.Pin, pad.Function, drive);
            }
            IRQ.Set(faulted && (control & InterruptEnable) != 0);
        }

        private static void LockOnWrite(ref bool written)
        {
            if(written)
            {
                throw new BusAccessException(BusAccessError.GenericError);
            }
            written = true;
        }

        private bool Enabled => (control & Enable) != 0;
        private uint OscillatorDivider => (clockControl & PrescalerMask) + 1;

        private const int Service = 0, CompareLow = 4, CompareHigh = 8, Control = 0xc, ClockControl = 0x10;
        private const uint Enable = 1, InputPolarity = 2, InputEnable = 4, InterruptEnable = 8;
        private const uint FixedControlMask = Enable | InputPolarity | InputEnable, ControlMask = FixedControlMask | InterruptEnable;
        private const uint SelectSxosc = 1 << 16, PrescalerMask = 0xff;
        private const byte FirstKey = 0xa8, SecondKey = 0x6c;
        private const ulong ServiceDeadline = 16;
        private readonly IMachine machine;
        private readonly YuntuIPC clocks;
        private readonly int clockIndex;
        private readonly LimitTimer counter;
        private readonly YuntuCycleTimer service;
        private readonly (YuntuGPIO Port, YuntuPinControl Mux, int Pin, uint Function)[] inputs;
        private readonly (YuntuGPIO Port, int Pin, uint Function)[] outputs;
        private uint control, clockControl;
        private uint busDivider = 1;
        private byte compareLow, compareHigh;
        private bool controlWritten, clockWritten, lowWritten, highWritten, faulted, busClockRunning;
    }
}
