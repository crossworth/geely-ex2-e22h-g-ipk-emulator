using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Timers
{
    public sealed class YuntuLowPowerTimer : IDoubleWordPeripheral, IKnownSize, IGPIOReceiver, IDisposable
    {
        public YuntuLowPowerTimer(IMachine machine, YuntuResetController resetController,
            YuntuIPC clocks, int clockIndex, YuntuGPIO gpioB, YuntuGPIO gpioD, YuntuGPIO gpioE,
            YuntuPinControl muxB, YuntuPinControl muxD, YuntuPinControl muxE)
        {
            this.machine = machine;
            this.resetController = resetController;
            this.clocks = clocks;
            this.clockIndex = clockIndex;
            timer = new YuntuCycleTimer(machine.ClockSource, this, "lpTMR counter", limit: InitialCountInterval,
                trackExpiry: true);
            timer.LimitReached += OnCounterElapsed;
            filter = new LimitTimer(machine.ClockSource, 1, this, "lpTMR input filter",
                limit: 1, workMode: WorkMode.OneShot, eventEnabled: true);
            filter.LimitReached += OnFilterElapsed;
            ConnectInput(1, (gpioE, muxE, 11, 3));
            ConnectInput(2, (gpioD, muxD, 5, 3));
            // Keep PE2 first when firmware selects both pads for the same input.
            ConnectInput(3, (gpioE, muxE, 2, 3), (gpioB, muxB, 0, 4));
            clocks.Connect(clockIndex, UpdateClock);
            machine.MachineReset += OnMachineReset;
        }

        public long Size => 0x1c;
        public GPIO IRQ { get; } = new GPIO();
        public GPIO CompareTrigger { get; } = new GPIO();
        public GPIO DMARequest { get; } = new GPIO();

        public void SynchronizeTimedAccesses() => YuntuCortexM.InstallTimedAccessHooks(machine, this, GetTimedAccess);

        // The clock and comparison flag are in the retained wake domain.
        public void Reset()
        {
            IRQ.Unset();
            DMARequest.Unset();
        }

        public void Dispose() => machine.MachineReset -= OnMachineReset;

        public void CompleteDMARequest()
        {
            machine.ClockSource.ExecuteInLock(() =>
            {
                timer.SynchronizeExpiry();
                if(DMARequest.IsSet)
                {
                    compareFlag = false;
                    UpdateRequests();
                }
            });
        }

        public uint ReadDoubleWord(long offset)
        {
            if((GetTimedAccess(offset) & Access.Read) != 0)
            {
                YuntuCortexM.SyncTimedAccess(machine.GetSystemBus(this));
            }
            clocks.CheckGuestBusClockAccess(this, clockIndex);
            if(offset == Status) timer.SynchronizeExpiry();
            switch(offset)
            {
                case Control: return control;
                case Prescaler: return prescaler;
                case InterruptEnable: return interruptEnable;
                case Status: return compareFlag ? 1u : 0u;
                case Compare: return compare;
                case Counter: return latchedCount;
                default: return 0;
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            var timedCpu = (GetTimedAccess(offset) & Access.Write) != 0 ? YuntuCortexM.SyncTimedAccess(machine.GetSystemBus(this)) : null;
            clocks.CheckGuestBusClockAccess(this, clockIndex);
            // Clearing EN cancels a queued comparison along with its requests.
            if(offset != Control) timer.SynchronizeExpiry();
            switch(offset)
            {
                case Control:
                    if((value & Enable) == 0)
                    {
                        control = value & 0x3e;
                        ClearCounter();
                    }
                    else if(!Enabled)
                    {
                        control |= Enable;
                        qualifiedHigh = SelectedInputHigh;
                        timer.RestartPhase();
                        Schedule(0);
                        UpdateClock();
                        if(timer.Enabled)
                        {
                            // The newly started counter can expire before the current block would finish.
                            timedCpu?.RequestTranslationBlockRestart(quiet: true);
                        }
                    }
                    break;
                case Prescaler:
                    if(!Enabled)
                    {
                        prescaler = value & 0x7f;
                        UpdateClock();
                    }
                    break;
                case InterruptEnable:
                    interruptEnable = value & (IRQEnable | DMAEnable);
                    break;
                case Status:
                    compareFlag &= (value & 1) == 0;
                    break;
                case Compare:
                    if(!Enabled || compareFlag)
                    {
                        var count = Count(out var prescalerProgress);
                        compare = unchecked((ushort)value);
                        if(Enabled)
                        {
                            Schedule(count, prescalerProgress);
                            if(timer.Enabled)
                            {
                                // A live CMP write can bring the next deadline into the current block.
                                timedCpu?.RequestTranslationBlockRestart(quiet: true);
                            }
                        }
                    }
                    break;
                case LatchCounter:
                    latchedCount = Count(out _);
                    break;
            }
            UpdateRequests();
        }

        public void OnGPIO(int number, bool high)
        {
            if(number != 0)
            {
                throw new ArgumentOutOfRangeException(nameof(number));
            }
            SetInput(number, high, inputChanged: true);
        }

        private bool Enabled => (control & Enable) != 0;
        private bool PulseCounting => (control & PulseMode) != 0;
        private int InputSelect => (int)(control >> 4) & 3;
        private bool SelectedInputHigh => (inputLevels & (1u << InputSelect)) != 0;
        private bool Bypassed => (prescaler & Bypass) != 0;
        private int Prescale => (int)(prescaler >> 3);
        private bool FilterPending => Enabled && PulseCounting && !Bypassed && Prescale != 0 &&
            SelectedInputHigh != qualifiedHigh;
        private ulong CountDivider => (Bypassed ? 1UL : 2UL << Prescale) * clockDivider;
        private (ulong Frequency, uint Divider) Clock
        {
            get
            {
                switch(prescaler & 3)
                {
                    case 0: return clocks.FunctionalClockRatio(clockIndex);
                    case 1: return (clocks.SourceFrequency(2), 1); // SIRC
                    case 2: return (clocks.SourceFrequency(4), 1); // SXOSC
                    default: return (0, 1);
                }
            }
        }
        private ushort Count(out ulong prescalerProgress)
        {
            prescalerProgress = 0;
            if(!Enabled || PulseCounting)
            {
                return startCount;
            }
            var remaining = timer.GetValueAndLimit(out var interval);
            var elapsed = interval - remaining;
            prescalerProgress = elapsed % CountDivider;
            return unchecked((ushort)(startCount + elapsed / CountDivider));
        }

        private static Access GetTimedAccess(long offset) => offset switch
        {
            Control or Prescaler or InterruptEnable or Compare or LatchCounter => Access.Write,
            Status => Access.ReadAndWrite,
            Counter => Access.Read,
            _ => 0,
        };

        private void Schedule(ushort count, ulong prescalerProgress = 0)
        {
            startCount = count;
            if(!PulseCounting)
            {
                var ticksToCompare = (ulong)((compare - count) & ushort.MaxValue) + 1;
                atCompare = !releaseTrigger || ticksToCompare == 1;
                var cycles = (atCompare ? ticksToCompare : 1) * CountDivider;
                // Rescheduling a comparison preserves elapsed input cycles and clock phase.
                timer.SetNextInterval(cycles, prescalerProgress);
            }
        }

        private void UpdateClock()
        {
            timer.SynchronizeExpiry();
            var (frequency, divider) = Clock;
            if(clockDivider != divider)
            {
                RebaseClockDivider(divider);
            }
            if(frequency != 0)
            {
                if(PulseCounting)
                {
                    if(filter.Frequency != frequency)
                    {
                        filter.Frequency = frequency;
                    }
                }
                else
                {
                    if(timer.Frequency != frequency)
                    {
                        timer.SetFrequency(frequency);
                    }
                }
            }
            var clocked = Enabled && frequency != 0;
            timer.Enabled = clocked && !PulseCounting;
            // Keep the one-shot armed across a clock pause. If it already expired,
            // a still-pending input can qualify as soon as the clock returns.
            if(filter.Clocked != clocked)
            {
                filter.Clocked = clocked;
                if(clocked && FilterPending && !filter.Enabled)
                {
                    QualifyInput(SelectedInputHigh);
                }
            }
        }

        private void RebaseClockDivider(uint divider)
        {
            var oldDivider = clockDivider;
            if(Enabled && !PulseCounting)
            {
                var count = Count(out var progress);
                clockDivider = divider;
                // Retain whole functional clock ticks when the scaled clock divider changes.
                timer.RestartPhase();
                Schedule(count, progress / oldDivider * divider);
            }
            else
            {
                clockDivider = divider;
                if(FilterPending)
                {
                    var remainingTicks = (filter.Value + oldDivider - 1) / oldDivider;
                    filter.Limit = remainingTicks * divider;
                    filter.ResetValue();
                }
            }
        }

        private void ConnectInput(int input, params (YuntuGPIO Port, YuntuPinControl Mux, int Pin, uint Function)[] pads)
        {
            var selectedPad = -1;
            void RefreshInput(int? changedPad = null)
            {
                var nextPad = Array.FindIndex(pads, pad => pad.Mux.IsSelected(pad.Pin, pad.Function));
                var samePad = nextPad == selectedPad;
                if(!changedPad.HasValue || !samePad || changedPad == selectedPad)
                {
                    selectedPad = nextPad;
                    var high = false;
                    if(selectedPad >= 0)
                    {
                        var (port, mux, pin, _) = pads[selectedPad];
                        high = port.HasExternalLevel(pin) ? port.IsExternalHigh(pin) : mux.HasPullUp(pin);
                    }
                    SetInput(input, high, inputChanged: samePad && changedPad.HasValue);
                }
            }

            refreshPads += () => RefreshInput();
            for(var index = 0; index < pads.Length; index++)
            {
                var pad = index;
                var (port, mux, pin, _) = pads[pad];
                mux.PadConfigurationChanged += (changed, _) =>
                {
                    if(changed == pin)
                    {
                        RefreshInput(pad);
                    }
                };
                port.ExternalInputObserved += (changed, high, _) =>
                {
                    if(changed == pin && selectedPad == pad)
                    {
                        SetInput(input, high, inputChanged: true);
                    }
                };
            }
            RefreshInput();
        }

        private void SetInput(int input, bool high, bool inputChanged)
        {
            machine.ClockSource.ExecuteInLock(() =>
            {
                var bit = 1u << input;
                var changed = ((inputLevels & bit) != 0) != high;
                inputLevels = high ? inputLevels | bit : inputLevels & ~bit;
                if(!Enabled || !PulseCounting || InputSelect != input)
                {
                    return;
                }
                if(!inputChanged)
                {
                    qualifiedHigh = high;
                    filter.Enabled = false;
                    return;
                }
                if(!changed)
                {
                    return;
                }
                if(Bypassed)
                {
                    QualifyInput(high);
                    return;
                }
                filter.Enabled = false;
                if(high != qualifiedHigh && Prescale != 0)
                {
                    var (frequency, divider) = Clock;
                    // A new edge starts a full window, including the fractional tick.
                    filter.Frequency = frequency != 0 ? frequency : filter.Frequency;
                    filter.Limit = (1UL << Prescale) * divider;
                    filter.ResetValue();
                    filter.Clocked = frequency != 0;
                    filter.Enabled = true;
                }
            });
        }

        private void OnCounterElapsed() => Advance(atCompare ? compare : startCount);

        private void OnFilterElapsed()
        {
            // A replacement edge rearms the one-shot even if its IPC clock is gated.
            if(FilterPending && !filter.Enabled && filter.Clocked)
            {
                QualifyInput(SelectedInputHigh);
            }
        }

        private void QualifyInput(bool high)
        {
            if(qualifiedHigh == high)
            {
                return;
            }
            qualifiedHigh = high;
            if(high == ((control & FallingEdge) == 0))
            {
                Advance(startCount);
            }
        }

        private void Advance(ushort previousCount)
        {
            var matched = previousCount == compare;
            if(matched)
            {
                compareFlag = true;
                triggerLatched |= compare == 0;
            }
            releaseTrigger = matched && !triggerLatched;
            var count = matched && (control & FreeRunning) == 0 ? (ushort)0
                : unchecked((ushort)(previousCount + 1));
            if(PulseCounting)
            {
                startCount = count;
            }
            else
            {
                Schedule(count);
            }
            CompareTrigger.Set(releaseTrigger || triggerLatched);
            if(matched)
            {
                UpdateRequests();
            }
        }

        private void ClearCounter()
        {
            timer.Enabled = filter.Enabled = false;
            startCount = latchedCount = 0;
            compareFlag = releaseTrigger = triggerLatched = false;
            CompareTrigger.Unset();
        }

        private void UpdateRequests()
        {
            IRQ.Set(compareFlag && (interruptEnable & IRQEnable) != 0);
            DMARequest.Set(compareFlag && (interruptEnable & DMAEnable) != 0);
        }

        private void OnMachineReset(IMachine _)
        {
            if(!resetController.WasPowerDownWake)
            {
                timer.Reset();
                filter.Reset();
                control = prescaler = interruptEnable = 0;
                compare = 0;
                ClearCounter();
            }
            refreshPads();
            UpdateClock();
            UpdateRequests();
        }

        private readonly IMachine machine;
        private readonly YuntuResetController resetController;
        private readonly YuntuIPC clocks;
        private readonly int clockIndex;
        private readonly YuntuCycleTimer timer;
        private readonly LimitTimer filter;
        private Action refreshPads;
        private uint control, prescaler, interruptEnable, inputLevels;
        private uint clockDivider = 1;
        private ushort startCount, latchedCount, compare;
        private bool compareFlag, atCompare, releaseTrigger, triggerLatched, qualifiedHigh;

        private const int Control = 0, Prescaler = 4, InterruptEnable = 8, Status = 0xc;
        private const int Compare = 0x10, LatchCounter = 0x14, Counter = 0x18;
        private const uint Enable = 1, PulseMode = 2, FreeRunning = 4, FallingEdge = 8, Bypass = 4;
        private const uint IRQEnable = 1, DMAEnable = 2;
        private const ulong InitialCountInterval = 1UL << 36; // 16-bit counter, 16-bit prescaler and 4-bit IPC divider.
    }
}
