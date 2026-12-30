using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Peripherals.IRQControllers;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    public sealed class YuntuChipIntegration : IDoubleWordPeripheral, IKnownSize, IGPIOReceiver, INumberedGPIOOutput, IDisposable
    {
        public YuntuChipIntegration(IMachine machine, YuntuSystemClock clock, YuntuNVIC nvic, YuntuCortexM cpu,
            YuntuGPIO gpioD, YuntuPinControl muxD)
        {
            this.machine = machine;
            this.clock = clock;
            this.nvic = nvic;
            this.cpu = cpu;
            this.gpioD = gpioD;
            this.muxD = muxD;
            var signals = new Dictionary<int, IGPIO>();
            for(var timer = 0; timer < EnhancedTimerCount; timer++)
            {
                signals.Add(timer, new GPIO());
            }
            Connections = signals;
            pulse = new YuntuCycleTimer(machine.ClockSource, this, "CIM software trigger",
                limit: 1, workMode: WorkMode.OneShot);
            pulse.LimitReached += OnPulseElapsed;
            clock.ClockChanged += UpdateClock;
            gpioD.ExternalInputObserved += OnPortDInputObserved;
            muxD.FunctionChanged += OnPortDPadChanged;
            cpu.FPUExceptionFlagsChanged += UpdateFPUInterrupt;
            nvic.FPUExceptionOutputControlChanged += UpdateFPUExceptionReporting;
            Reset();
        }

        public long Size => 0x58;
        public IReadOnlyDictionary<int, IGPIO> Connections { get; }
        public GPIO ResetRequest { get; } = new GPIO();
        public GPIO FPUInterrupt { get; } = new GPIO();
        public GPIO SoftwareTrigger { get; } = new GPIO();
        public GPIO TimerTimeBase0 { get; } = new GPIO();
        public GPIO TimerTimeBase1 { get; } = new GPIO();
        public event Action ACMPTriggerRouteChanged;
        public event Action TimerCaptureSourcesChanged;
        public event Action TimerFaultSourcesChanged;
        public event Action<uint> TimerOutputModulationChanged;
        public uint TimerCaptureSources => etmrOptions & CaptureSources;
        public uint TimerFaultSources => etmrClockOptions >> 16;
        public uint TimerOutputModulation => etmrOptions >> 16;
        public uint ACMPTriggerSelect => (control >> 8) & 3;

        public uint ADCTriggerSelect(int index) => (control >> (16 + 2 * index)) & 3;
        public uint TimerClockSelect(int index) => (etmrClockOptions >> (2 * index)) & 3;

        public void SynchronizeTimedAccesses() => YuntuCortexM.InstallTimedAccessHooks(machine, this, GetTimedAccess);

        private static Access GetTimedAccess(long offset) => offset switch
        {
            Control or FPUInterruptEnable or TimerClockOptions or TimerOptions => Access.Write,
            SoftwareTriggerRegister => Access.ReadAndWrite,
            _ => 0,
        };

        public void LoadUID(string path)
        {
            using var image = File.OpenRead(path);
            if(image.Length != UIDSize)
            {
                throw new ArgumentException("The CIM UID image must contain exactly 16 bytes", nameof(path));
            }
            var contents = new byte[UIDSize];
            image.ReadExactly(contents);
            using var pause = machine.ObtainPausedState(internalPause: true);
            uid = contents;
        }

        public void Reset()
        {
            var oldAcmpRoute = ACMPTriggerSelect;
            control = 1;
            UpdateExternalNMI();
            fpuInterruptEnable = 0;
            UpdateFPUExceptionReporting();
            if(oldAcmpRoute != ACMPTriggerSelect)
            {
                ACMPTriggerRouteChanged?.Invoke();
            }
            var previousSources = TimerCaptureSources;
            var previousFaultSources = TimerFaultSources;
            var previousModulation = TimerOutputModulation;
            etmrOptions = 0;
            etmrClockOptions = 0;
            UpdateTimerTimeBases();
            UpdateTimerSyncSignals();
            if(previousFaultSources != 0)
            {
                TimerFaultSourcesChanged?.Invoke();
            }
            if(previousSources != 0)
            {
                TimerCaptureSourcesChanged?.Invoke();
            }
            NotifyTimerOutputModulationChanged(previousModulation);
            coreLockedUp = false;
            ResetRequest.Unset();
            pulse.Reset();
            unloadedCount = 0;
            SoftwareTrigger.Unset();
        }

        public void Dispose()
        {
            clock.ClockChanged -= UpdateClock;
            gpioD.ExternalInputObserved -= OnPortDInputObserved;
            muxD.FunctionChanged -= OnPortDPadChanged;
            nvic.FPUExceptionOutputControlChanged -= UpdateFPUExceptionReporting;
            cpu.FPUExceptionFlagsChanged -= UpdateFPUInterrupt;
            if(nmiAsserted)
            {
                nvic.SetExternalNMI(false);
            }
        }

        public void OnGPIO(int number, bool value)
        {
            switch(number)
            {
                case 0:
                    coreLockedUp = value;
                    UpdateResetRequest();
                    return;
                case 1:
                case 2:
                    var bit = 1u << (number - 1);
                    timerTimeBaseInputs = value ? timerTimeBaseInputs | bit : timerTimeBaseInputs & ~bit;
                    UpdateTimerTimeBases();
                    return;
                default:
                    throw new ArgumentOutOfRangeException(nameof(number));
            }
        }

        public uint ReadDoubleWord(long offset)
        {
            switch(offset)
            {
                case Control: return control;
                case FPUInterruptEnable: return fpuInterruptEnable;
                case SoftwareTriggerRegister:
                    YuntuCortexM.SyncTimedAccess(machine.GetSystemBus(this));
                    return SoftwareTrigger.IsSet
                        ? (minimumPulse ? 0u : RemainingPulseCycles << 1) | 1
                        : unloadedCount << 1;
                case TimerClockOptions: return etmrClockOptions;
                case TimerOptions: return etmrOptions;
                case DieInfo: return 0x01140000;
                case ChipInfo: return 0x3fa88a02;
                case UID0: case UID0 + 4: case UID0 + 8: case UID0 + 12:
                    return BinaryPrimitives.ReadUInt32LittleEndian(uid.AsSpan((int)(offset - UID0)));
                default: return 0;
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            var writer = (GetTimedAccess(offset) & Access.Write) != 0
                ? YuntuCortexM.SyncTimedAccess(machine.GetSystemBus(this)) : null;
            switch(offset)
            {
                case Control:
                    var previousACMPRoute = ACMPTriggerSelect;
                    control = value & ControlWritable;
                    UpdateResetRequest();
                    UpdateExternalNMI();
                    if(previousACMPRoute != ACMPTriggerSelect)
                    {
                        ACMPTriggerRouteChanged?.Invoke();
                        writer?.RequestTranslationBlockRestart(quiet: true);
                    }
                    break;
                case SoftwareTriggerRegister:
                    pulse.Enabled = false;
                    var count = (value >> 1) & 0x7f;
                    var active = (value & 1) != 0;
                    minimumPulse = count == 0;
                    unloadedCount = active ? 0 : count;
                    if(active)
                    {
                        pulseStartedAt = machine.ClockSource.CurrentValue.Ticks;
                        pulse.RestartPhase();
                        pulse.Limit = Math.Max(1u, count) * pulseDivider;
                    }
                    UpdateClock(active);
                    SoftwareTrigger.Set(active);
                    if(pulse.Enabled)
                    {
                        writer?.RequestTranslationBlockRestart(quiet: true);
                    }
                    break;
                case FPUInterruptEnable:
                    fpuInterruptEnable = value & FPUInterruptMask;
                    UpdateFPUExceptionReporting();
                    break;
                case TimerClockOptions:
                    var previousFaultSources = TimerFaultSources;
                    etmrClockOptions = value & 0x77770fff;
                    if(previousFaultSources != TimerFaultSources)
                    {
                        TimerFaultSourcesChanged?.Invoke();
                    }
                    break;
                case TimerOptions:
                    var previousSources = TimerCaptureSources;
                    var previousModulation = TimerOutputModulation;
                    etmrOptions = value & TimerOptionsWritable;
                    if(previousSources != TimerCaptureSources)
                    {
                        TimerCaptureSourcesChanged?.Invoke();
                    }
                    NotifyTimerOutputModulationChanged(previousModulation);
                    UpdateTimerTimeBases();
                    UpdateTimerSyncSignals();
                    break;
            }
        }

        private void UpdateTimerSyncSignals()
        {
            for(var timer = 0; timer < EnhancedTimerCount; timer++)
            {
                Connections[timer].Set((etmrOptions & (1u << timer)) != 0);
            }
        }

        private void NotifyTimerOutputModulationChanged(uint previous)
        {
            var changed = previous ^ TimerOutputModulation;
            if(changed != 0)
            {
                TimerOutputModulationChanged?.Invoke(changed);
            }
        }

        private void UpdateTimerTimeBases()
        {
            var sharedBase = (etmrOptions & SplitTimerTimeBase) == 0 && timerTimeBaseInputs != 0;
            TimerTimeBase0.Set(sharedBase || (timerTimeBaseInputs & 1) != 0);
            TimerTimeBase1.Set(sharedBase || (timerTimeBaseInputs & 2) != 0);
        }

        private void UpdateClock() => UpdateClock(SoftwareTrigger.IsSet);

        private void OnPulseElapsed()
        {
            // An earlier clock callback may have rearmed SWTRIG after this expiry was queued.
            if(pulseStartedAt != machine.ClockSource.CurrentValue.Ticks)
            {
                SoftwareTrigger.Unset();
            }
        }

        private void UpdateClock(bool active)
        {
            var (frequency, divider) = clock.FastBusClock;
            if(active && divider != pulseDivider)
            {
                var cycles = RemainingPulseCycles;
                pulse.RestartPhase();
                pulse.Limit = cycles * divider;
            }
            pulseDivider = divider;
            if(frequency != 0 && frequency != pulse.Frequency)
            {
                pulse.SetFrequency(frequency);
            }
            pulse.Enabled = active && frequency != 0;
        }

        private uint RemainingPulseCycles => (uint)((pulse.Value + pulseDivider - 1) / pulseDivider);

        private void UpdateResetRequest() => ResetRequest.Set(coreLockedUp && (control & LockupResetEnable) != 0);

        private void UpdateFPUExceptionReporting()
        {
            var enabled = fpuInterruptEnable != 0 && !nvic.FPUExceptionOutputsDisabled;
            UpdateFPUInterrupt(cpu.ConfigureFPUExceptionReporting(enabled));
        }

        private void UpdateFPUInterrupt(uint flags)
        {
            // IOC and DZC have the same positions in FPSCR and FPUIE.
            var enabledFlags = (flags & 0x3) | ((flags & 0x4) << 1) | ((flags & 0x8) >> 1)
                | ((flags & 0x10) << 1) | ((flags & 0x80) >> 3);
            FPUInterrupt.Set(!nvic.FPUExceptionOutputsDisabled && (enabledFlags & fpuInterruptEnable) != 0);
        }

        private void OnPortDInputObserved(int pin, bool _, bool __) => OnPortDPadChanged(pin);

        private void OnPortDPadChanged(int pin)
        {
            if(pin == NMIPin)
            {
                UpdateExternalNMI();
            }
        }

        private void UpdateExternalNMI()
        {
            var asserted = (control & NMIEnable) != 0 && muxD.IsSelected(NMIPin, NMIFunction)
                && gpioD.HasExternalLevel(NMIPin) && !gpioD.IsExternalHigh(NMIPin);
            if(asserted != nmiAsserted)
            {
                nmiAsserted = asserted;
                nvic.SetExternalNMI(asserted);
            }
        }

        private const int Control = 0, FPUInterruptEnable = 0x10, SoftwareTriggerRegister = 0x14;
        private const int TimerClockOptions = 0x18, TimerOptions = 0x1c;
        private const int DieInfo = 0x40, ChipInfo = 0x44;
        private const int UID0 = 0x48, UIDSize = 4 * sizeof(uint);
        private const int EnhancedTimerCount = 6;
        private const uint TimerOptionsWritable = 0xffff553f;
        private const uint CaptureSources = 0x1500;
        private const uint SplitTimerTimeBase = 1u << 14;
        private const uint FPUInterruptMask = 0x3f;
        private const int NMIPin = 3;
        private const uint NMIEnable = 1 << 1, NMIFunction = 7;
        private const uint ControlWritable = 0x000f0307, LockupResetEnable = 1 << 2;
        private readonly IMachine machine;
        private readonly YuntuSystemClock clock;
        private readonly YuntuNVIC nvic;
        private readonly YuntuCortexM cpu;
        private readonly YuntuGPIO gpioD;
        private readonly YuntuPinControl muxD;
        private byte[] uid = new byte[UIDSize];
        private readonly YuntuCycleTimer pulse;
        private ulong pulseStartedAt;
        private uint control, unloadedCount, etmrOptions, etmrClockOptions, timerTimeBaseInputs;
        private uint fpuInterruptEnable, pulseDivider = 1;
        private bool coreLockedUp, minimumPulse, nmiAsserted;
    }
}
