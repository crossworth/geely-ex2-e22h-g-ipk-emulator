using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Timers
{
    public sealed class YuntuRTC : IDoubleWordPeripheral, IKnownSize, IDisposable, IGPIOReceiver
    {
        public YuntuRTC(IMachine machine, YuntuSystemClock clock, YuntuIPC clocks, YuntuResetController resetController,
            YuntuGPIO clockPort, YuntuPinControl clockPins, int clockPin, uint clockFunction,
            YuntuGPIO outputPort, YuntuPinControl outputPins)
        {
            this.machine = machine;
            this.clock = clock;
            this.clocks = clocks;
            this.resetController = resetController;
            this.clockPort = clockPort;
            this.clockPins = clockPins;
            this.clockPin = clockPin;
            this.clockFunction = clockFunction;
            this.outputPort = outputPort;
            this.outputPins = outputPins;
            // LimitTimer bounds direct counter writes to its initial limit. RTC_CLKIN decrements the counter directly.
            timer = new YuntuCycleTimer(machine.ClockSource, this, "RTC second", limit: MaximumSecondTicks);
            timer.LimitReached += OnInternalClockEvent;
            bypass = new YuntuCycleTimer(machine.ClockSource, this, "RTC direct clock output",
                limit: 1, workMode: WorkMode.OneShot);
            bypass.LimitReached += RefreshBypass;
            clock.ClockChanged += UpdateClock;
            clockPort.ExternalInputObserved += OnClockPin;
            clockPins.PadConfigurationChanged += OnInputPadChanged;
            outputPins.FunctionChanged += OnOutputMuxChanged;
            machine.MachineReset += OnMachineReset;
            ResetRegisters();
            RefreshOutputs();
            OnInputPadChanged(clockPin, false);
        }

        public long Size => 0x20;
        public GPIO IRQ { get; } = new GPIO();
        public GPIO SecondIRQ { get; } = new GPIO();
        public GPIO AlarmTrigger { get; } = new GPIO();
        public GPIO SecondTrigger { get; } = new GPIO();

        public void SynchronizeTimedAccesses()
        {
            if(machine.TryGetByName("sysbus.cpu", out YuntuCortexM cpu) && cpu.SupportsMMIOPrefixSync)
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
                        if(!IsTimedWrite(offset))
                        {
                            continue;
                        }
                        var access = IsTimedRead(offset) ? Access.ReadAndWrite : Access.Write;
                        bus.AddWatchpointHook(region.Range.StartAddress + (uint)offset, SysbusAccessWidth.DoubleWord,
                            access, YuntuCortexM.BeforeTimedAccess);
                    }
                }
            }
        }

        public void OnGPIO(int number, bool value)
        {
            if(number == 0 && debugHalted != value)
            {
                debugHalted = value;
                UpdateClock();
            }
        }

        // Wait for the RCU to classify the reset before clearing the RTC domain.
        public void Reset()
        {
            IRQ.Unset();
            SecondIRQ.Unset();
        }

        public void Dispose()
        {
            clock.ClockChanged -= UpdateClock;
            clockPort.ExternalInputObserved -= OnClockPin;
            clockPins.PadConfigurationChanged -= OnInputPadChanged;
            outputPins.FunctionChanged -= OnOutputMuxChanged;
            machine.MachineReset -= OnMachineReset;
        }

        private void ResetRegisters(uint resetControl = 0)
        {
            resetGeneration++;
            control = resetControl;
            timer.Reset();
            bypass.Reset();
            bypass.SetFrequency(TimeInterval.TicksPerSecond);
            seconds = compensation = alarm = flags = clearArmed = 0;
            interruptEnable = 3;
            enabled = false;
            compensationIntervalActive = false;
            intervalRemaining = 0;
            activeTrim = 0;
            elapsedAtStart = 0;
            counterDeadline = null;
            bypassHigh = false;
            UpdateInterrupts();
        }

        public uint ReadDoubleWord(long offset)
        {
            var timedRead = IsTimedRead(offset);
            var timedCpu = timedRead ? TrySyncGuestMMIO() : null;
            clocks.CheckGuestBusClockAccess(this, ClockIndex);
            if(timedRead && timedCpu == null)
            {
                SyncTime();
            }
            switch(offset)
            {
                case Seconds: return (flags & OverflowFlag) != 0 ? 0 : seconds;
                case Compensation: return compensation | ((uint)(byte)activeTrim << 16) | ((uint)intervalRemaining << 24);
                case Alarm: return alarm;
                case Enable: return enabled ? 1u : 0u;
                case Control: return control;
                case Flags: return flags;
                case InterruptEnable: return interruptEnable;
                default: return 0;
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            var timedCpu = IsTimedWrite(offset) ? TrySyncGuestMMIO() : null;
            clocks.CheckGuestBusClockAccess(this, ClockIndex);
            if((control & SoftwareReset) != 0 && offset != Control)
            {
                return;
            }
            var cpu = (ICPU)timedCpu ?? SyncTime();
            var wasRunning = Running;
            var previousStep = EventStep;
            switch(offset)
            {
                case Seconds:
                    if(enabled)
                    {
                        return;
                    }
                    seconds = value;
                    flags &= ~OverflowFlag;
                    break;
                case Compensation:
                    compensation = value & 0xffff;
                    break;
                case Alarm:
                    alarm = value;
                    flags &= ~AlarmFlag;
                    break;
                case Enable:
                    if((control & Unlock) == 0)
                    {
                        return;
                    }
                    enabled = (value & 1) != 0;
                    break;
                case Control:
                    if((value & SoftwareReset) != 0)
                    {
                        ResetRegisters(SoftwareReset);
                    }
                    else
                    {
                        control = value & 0x3f;
                    }
                    break;
                case Flags:
                    var next = value & (SecondFlag | OverflowFlag);
                    flags &= ~(clearArmed & ~next);
                    clearArmed = next;
                    break;
                case InterruptEnable:
                    interruptEnable = value & 0x707;
                    break;
                default:
                    return;
            }
            if(!wasRunning && Running)
            {
                counterStartedAt = machine.ClockSource.CurrentValue.Ticks;
                intervalRemaining = 0;
                NextInterval();
            }
            else if(Running && previousStep != EventStep)
            {
                RescheduleDivider();
            }
            UpdateClock();
            UpdateInterrupts();
            if((wasRunning != Running || previousStep != EventStep || offset == Control)
                && cpu is TranslationCPU translatingCPU)
            {
                // Commit the write before the new RTC deadline bounds the CPU timeslice.
                translatingCPU.RequestTranslationBlockRestart(quiet: true);
            }
        }

        private bool Running => enabled && (control & SoftwareReset) == 0 && (flags & OverflowFlag) == 0;
        private bool DebugStopped => debugHalted && (control & DebugDisable) != 0;
        private bool ExternalSource => (control & ExternalClock) != 0;
        private bool OutputEnabled => (control & (ClockOutputEnable | SoftwareReset)) == ClockOutputEnable;
        private bool DividedOutput => (control & ClockOutputSelect) != 0;
        private bool DirectOscillatorOutputActive => OutputEnabled && !DividedOutput && routedOutputs != 0
            && !ExternalSource && sxoscFrequency != 0;
        private ulong HalfPeriod => (ulong)(OscillatorHz / 2) >> (int)((interruptEnable >> 8) & 7);
        private ulong EventStep => OutputEnabled && DividedOutput && routedOutputs != 0 ? HalfPeriod : HalfPeriod * 2;
        private ulong SecondTicks => (ulong)(OscillatorHz - activeTrim);
        private ulong ElapsedTicks => elapsedAtStart + timer.Limit - timer.Value;

        private ICPU SyncTime()
        {
            var cpu = machine.GetSystemBus(this).TryGetCurrentCPU(out var currentCPU) ? currentCPU : null;
            cpu?.SyncTime();
            return cpu;
        }

        private static bool IsTimedRead(long offset) => offset is Seconds or Compensation or Flags;
        private static bool IsTimedWrite(long offset) => offset is Seconds or Compensation or Alarm or Enable or Control or Flags or InterruptEnable;

        private YuntuCortexM TrySyncGuestMMIO()
        {
            return machine.GetSystemBus(this).TryGetTransactionInitiator(out var initiator)
                && initiator is YuntuCortexM cpu && cpu.TrySyncTimeBeforeTimedMMIO() ? cpu : null;
        }

        private void UpdateClock()
        {
            var sourceFrequency = clock.SourceFrequency(SxoscSource);
            var sxoscWasRunning = sxoscFrequency != 0;
            var sxoscChanged = sxoscFrequency != sourceFrequency;
            if(sxoscChanged)
            {
                sxoscFrequency = sourceFrequency;
                sxoscStartedAt = machine.ClockSource.CurrentValue.Ticks;
            }
            var frequency = ExternalSource ? 0 : sxoscFrequency;
            var frequencyChanged = frequency != 0 && timer.Frequency != frequency;
            if(frequencyChanged)
            {
                if(Running && sxoscChanged && sxoscWasRunning)
                {
                    timer.SetFrequencyPreservingPhase(frequency);
                }
                else
                {
                    timer.SetFrequency(frequency);
                }
            }
            var counterEnabled = Running && !DebugStopped && frequency != 0;
            if(timer.Enabled != counterEnabled || frequencyChanged)
            {
                timer.Enabled = counterEnabled;
                // A rate change can precede both a divider write and the queued expiry.
                if(counterDeadline != machine.ClockSource.CurrentValue.Ticks)
                {
                    counterDeadline = timer.GetExpiryTick();
                }
            }
            if(!DirectOscillatorOutputActive)
            {
                bypass.Enabled = false;
                bypassHigh = false;
            }
            else if(sxoscChanged || !bypass.Enabled)
            {
                RefreshBypass();
                return;
            }
            UpdateOutputs();
        }

        private void OnClockPin(int pin, bool high, bool _)
        {
            if(pin == clockPin && clockInputSelected)
            {
                UpdateInputClock(high, countEdge: true);
            }
        }

        private void OnInputPadChanged(int pin, bool _)
        {
            if(pin != clockPin)
            {
                return;
            }
            var selected = clockPins.IsSelected(pin, clockFunction);
            var countEdge = selected && clockInputSelected;
            clockInputSelected = selected;
            var high = selected && (clockPort.HasExternalLevel(pin) ? clockPort.IsExternalHigh(pin) : clockPins.HasPullUp(pin));
            UpdateInputClock(high, countEdge);
        }

        private void UpdateInputClock(bool high, bool countEdge)
        {
            if(clockInputHigh == high)
            {
                return;
            }
            machine.ClockSource.ExecuteInLock(() =>
            {
                clockInputHigh = high;
                if(!ExternalSource)
                {
                    return;
                }
                if(countEdge && high && Running && !DebugStopped)
                {
                    if(timer.Value <= 1)
                    {
                        ClockEvent();
                    }
                    else
                    {
                        timer.Value--;
                    }
                }
                if(OutputEnabled && !DividedOutput)
                {
                    UpdateOutputs();
                }
            });
        }

        private void OnOutputMuxChanged(int pin)
        {
            if(pin != 4 && pin != 5)
            {
                return;
            }
            SyncTime();
            var previousStep = EventStep;
            RefreshOutputs();
            if(Running && previousStep != EventStep)
            {
                RescheduleDivider();
            }
            UpdateClock();
        }

        private void RefreshOutputs()
        {
            routedOutputs = (outputPins.IsSelected(4, OutputFunction) ? 1u << 4 : 0) |
                (outputPins.IsSelected(5, OutputFunction) ? 1u << 5 : 0);
        }

        private void RefreshBypass()
        {
            // A clock change can disable the path after Renode has queued its next edge.
            if(!DirectOscillatorOutputActive)
            {
                return;
            }
            // The mux taps the running oscillator. Only schedule edges while an internal output is routed.
            const ulong tickRate = TimeInterval.TicksPerSecond;
            var elapsed = (machine.ClockSource.CurrentValue.Ticks - sxoscStartedAt) % tickRate;
            var edgeFrequency = 2 * sxoscFrequency;
            var edges = elapsed * edgeFrequency / tickRate;
            var nextEdge = ((edges + 1) * tickRate + edgeFrequency - 1) / edgeFrequency;
            bypassHigh = (edges & 1) != 0;
            bypass.StartOneShot(nextEdge - elapsed);
            UpdateOutputs();
        }

        private void UpdateOutputs()
        {
            var high = false;
            if(OutputEnabled && routedOutputs != 0)
            {
                if(DividedOutput)
                {
                    high = Running && (Math.Min(ElapsedTicks, (ulong)OscillatorHz - 1) & HalfPeriod) != 0;
                }
                else
                {
                    high = ExternalSource ? clockInputHigh : bypassHigh;
                }
            }
            outputPort.SetPeripheralDrive(OutputPadMask, OutputFunction, high);
        }

        private void OnMachineReset(IMachine _)
        {
            if(resetController.WasPowerOnReset)
            {
                ResetRegisters();
            }
            RefreshOutputs();
            UpdateClock();
            UpdateInterrupts();
        }

        private void NextInterval()
        {
            var nextTrim = unchecked((sbyte)compensation);
            // Pending settings apply at the next interval. Without active trim there is no interval to finish.
            if(intervalRemaining == 0 || (!compensationIntervalActive && nextTrim != 0))
            {
                activeTrim = nextTrim;
                compensationIntervalActive = activeTrim != 0;
                intervalRemaining = (byte)(compensation >> 8);
            }
            else
            {
                activeTrim = 0;
                if(compensationIntervalActive)
                {
                    intervalRemaining--;
                }
            }
            Schedule(0);
        }

        private void Schedule(ulong elapsed)
        {
            elapsedAtStart = elapsed;
            var step = EventStep;
            var edge = (elapsed / step + 1) * step;
            // Compensation changes the final divider interval of the second.
            var next = edge < OscillatorHz ? Math.Min(edge, SecondTicks) : SecondTicks;
            timer.SetNextInterval(next - elapsed);
            counterDeadline = timer.GetExpiryTick();
        }

        private void RescheduleDivider()
        {
            // Renode has already reloaded the timer if its expiry is queued for this tick.
            // Keep that interval intact so the expiry can account for its elapsed cycles.
            if(counterDeadline != machine.ClockSource.CurrentValue.Ticks)
            {
                Schedule(ElapsedTicks);
            }
        }

        private void OnInternalClockEvent()
        {
            // An earlier callback may have restarted the counter after Renode queued this expiry.
            if(counterStartedAt != machine.ClockSource.CurrentValue.Ticks)
            {
                counterDeadline = null;
                ClockEvent();
            }
        }

        private void ClockEvent()
        {
            if(!Running || DebugStopped)
            {
                return;
            }
            var elapsed = elapsedAtStart + timer.Limit;
            if(elapsed == SecondTicks)
            {
                Tick();
                return;
            }
            var secondEvent = elapsed % (2 * HalfPeriod) == 0;
            var generation = resetGeneration;
            Schedule(elapsed);
            // A consumer can reset the RTC while observing the output edge.
            UpdateOutputs();
            if(secondEvent && generation == resetGeneration)
            {
                flags |= SecondFlag;
                SignalSecond();
            }
        }

        private void Tick()
        {
            var generation = resetGeneration;
            var alarmMatched = seconds == alarm;
            seconds++;
            flags |= SecondFlag;
            if(seconds == 0)
            {
                flags |= OverflowFlag;
                timer.Enabled = false;
                counterDeadline = null;
            }
            else
            {
                NextInterval();
            }
            if(alarmMatched)
            {
                flags |= AlarmFlag;
                AlarmTrigger.Set();
                AlarmTrigger.Unset();
                if(generation != resetGeneration)
                {
                    return;
                }
            }
            UpdateOutputs();
            if(generation == resetGeneration)
            {
                SignalSecond();
            }
        }

        private void SignalSecond()
        {
            SecondTrigger.Set();
            SecondTrigger.Unset();
            UpdateInterrupts();
        }

        private void UpdateInterrupts()
        {
            SecondIRQ.Set((flags & interruptEnable & SecondFlag) != 0);
            // A second-IRQ consumer can acknowledge the alarm or reset the RTC synchronously.
            IRQ.Set((flags & interruptEnable & (AlarmFlag | OverflowFlag)) != 0);
        }

        private const int ClockIndex = 96;
        private const int Seconds = 0x00;
        private const int Compensation = 0x08;
        private const int Alarm = 0x0c;
        private const int Enable = 0x10;
        private const int Control = 0x14;
        private const int Flags = 0x18;
        private const int InterruptEnable = 0x1c;
        private const uint SoftwareReset = 1;
        private const uint ExternalClock = 1 << 1;
        private const uint ClockOutputSelect = 1 << 2;
        private const uint ClockOutputEnable = 1 << 3;
        private const uint Unlock = 1 << 4;
        private const uint DebugDisable = 1 << 5;
        private const uint OverflowFlag = 1;
        private const uint AlarmFlag = 2;
        private const uint SecondFlag = 4;
        private const int OscillatorHz = 32768;
        private const int MaximumSecondTicks = OscillatorHz - sbyte.MinValue;
        private const int SxoscSource = 4;
        private const uint OutputPadMask = (1u << 4) | (1u << 5);
        private const uint OutputFunction = 3;
        private readonly IMachine machine;
        private readonly YuntuSystemClock clock;
        private readonly YuntuIPC clocks;
        private readonly YuntuResetController resetController;
        private readonly YuntuGPIO clockPort;
        private readonly YuntuPinControl clockPins;
        private readonly int clockPin;
        private readonly uint clockFunction;
        private readonly YuntuGPIO outputPort;
        private readonly YuntuPinControl outputPins;
        private readonly YuntuCycleTimer timer;
        private readonly YuntuCycleTimer bypass;
        private uint seconds, compensation, alarm, control, flags, clearArmed, interruptEnable;
        private uint routedOutputs, resetGeneration;
        private ulong elapsedAtStart, counterStartedAt, sxoscStartedAt, sxoscFrequency;
        private ulong? counterDeadline;
        private int intervalRemaining;
        private sbyte activeTrim;
        private bool enabled, compensationIntervalActive;
        private bool debugHalted;
        private bool bypassHigh;
        private bool clockInputSelected, clockInputHigh;
    }
}
