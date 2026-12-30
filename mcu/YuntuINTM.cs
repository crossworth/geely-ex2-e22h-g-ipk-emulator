using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.IRQControllers;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    public sealed class YuntuINTM : IDoubleWordPeripheral, IKnownSize
    {
        public YuntuINTM(IMachine machine, YuntuNVIC nvic, YuntuIPC clocks, int clockIndex)
        {
            this.machine = machine;
            this.clocks = clocks;
            this.clockIndex = clockIndex;
            for(var index = 0; index < monitors.Length; index++)
            {
                var timer = new YuntuCycleTimer(machine.ClockSource, this, $"MON{index}", CounterMask, Direction.Ascending)
                {
                    AutoUpdate = false,
                };
                monitors[index] = new Monitor(timer, machine.ClockSource, UpdateIRQ);
            }
            clocks.Connect(clockIndex, UpdateClock, Reset);
            nvic.ExternalIRQAsserted += OnInterruptRequest;
            Reset();
        }

        public long Size => 0x12c;
        public GPIO IRQ { get; } = new GPIO();

        // Retry a multiple transfer before its first word, including SEL and THD before TMR.
        public void SynchronizeTimedAccesses() => YuntuCortexM.InstallTimedAccessHooks(machine, this,
            offset => offset < MonitorEnd ? Access.ReadAndWrite : 0);

        public void Reset()
        {
            enabled = false;
            acknowledgedSource = 0;
            foreach(var monitor in monitors)
            {
                monitor.Reset();
            }
            UpdateClock();
            UpdateIRQ();
        }

        public uint ReadDoubleWord(long offset)
        {
            PrepareAccess(offset);
            switch(offset)
            {
                case 0: return enabled ? 1u : 0;
                case 4: return acknowledgedSource;
            }
            if(offset < MonitorBase || offset >= MonitorEnd)
            {
                return 0;
            }

            var monitor = monitors[(offset - MonitorBase) / MonitorStride];
            switch(offset % MonitorStride)
            {
                case 0: return monitor.Selection;
                case 4: return monitor.Threshold;
                case 8: return monitor.Count;
                case 12: return monitor.Overflow ? 1u : 0;
                default: return 0;
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            var cpu = PrepareAccess(offset);
            if(clocks.IsResetAsserted(clockIndex))
            {
                return;
            }
            switch(offset)
            {
                case 0:
                    enabled = (value & 1) != 0;
                    if(!enabled)
                    {
                        foreach(var monitor in monitors)
                        {
                            monitor.Stop();
                        }
                    }
                    break;
                case 4:
                    Acknowledge(value & SourceMask);
                    break;
                default:
                    if(offset >= MonitorBase && offset < MonitorEnd)
                    {
                        var register = offset % MonitorStride;
                        WriteMonitor(monitors[(offset - MonitorBase) / MonitorStride], register, value);
                        if(register is 4 or 8)
                        {
                            // A threshold update or counter reset can set a new interrupt deadline.
                            cpu?.RequestTranslationBlockRestart(quiet: true);
                        }
                    }
                    break;
            }
            UpdateIRQ();
        }

        private static void WriteMonitor(Monitor monitor, long offset, uint value)
        {
            switch(offset)
            {
                case 0:
                    var selection = value & (MonitorEnable | SourceMask);
                    if(monitor.Selection != selection)
                    {
                        monitor.Stop();
                        monitor.Selection = selection;
                    }
                    break;
                case 4:
                    monitor.SetThreshold(value & CounterMask);
                    break;
                case 8:
                    monitor.ClearCount();
                    break;
            }
        }

        private void OnInterruptRequest(int number)
        {
            if(!enabled || frequency == 0 || (acknowledgedSource != 0 && number == acknowledgedSource))
            {
                return;
            }
            var started = false;
            foreach(var monitor in monitors)
            {
                if(monitor.Selected && monitor.Source == number)
                {
                    started |= monitor.TryStart();
                }
            }
            // A guest access can raise the source IRQ with the old CPU time grant still in effect.
            if(started && machine.GetSystemBus(this).TryGetCurrentCPU(out var cpu) && cpu is TranslationCPU translatingCPU)
            {
                translatingCPU.RequestTranslationBlockRestart(quiet: true);
            }
        }

        private void Acknowledge(uint source)
        {
            // MCAL clears GINTACK after acknowledging an IRQ to arm the next capture.
            var clearing = source == 0 && acknowledgedSource != 0;
            acknowledgedSource = source;
            if(clearing)
            {
                return;
            }
            foreach(var monitor in monitors)
            {
                if(monitor.Source == source)
                {
                    monitor.Stop();
                }
            }
        }

        private YuntuCortexM PrepareAccess(long offset)
        {
            var cpu = offset < MonitorEnd ? YuntuCortexM.SyncTimedAccess(machine.GetSystemBus(this)) : null;
            clocks.CheckGuestBusClockAccess(this, clockIndex);
            return cpu;
        }

        private void UpdateClock()
        {
            var (sourceFrequency, divider) = clocks.SlowBusClock(clockIndex);
            frequency = sourceFrequency;
            foreach(var monitor in monitors)
            {
                monitor.SetClock(sourceFrequency, divider);
            }
        }

        private void UpdateIRQ()
        {
            foreach(var monitor in monitors)
            {
                if(enabled && monitor.Selected && monitor.Overflow)
                {
                    IRQ.Set();
                    return;
                }
            }
            IRQ.Unset();
        }

        private sealed class Monitor
        {
            public Monitor(YuntuCycleTimer timer, IClockSource clockSource, Action signalOverflow)
            {
                this.timer = timer;
                this.clockSource = clockSource;
                this.signalOverflow = signalOverflow;
                timer.LimitReached += OnDeadline;
            }

            public uint Selection { get; set; }
            public uint Source => Selection & SourceMask;
            public bool Selected => (Selection & MonitorEnable) != 0;
            public uint Threshold { get; private set; }
            public bool Overflow { get; private set; }
            public uint Count => elapsedBeforeInterval + (DeadlinePending ? interval : (uint)(timer.Value / clockDivider));

            private bool DeadlinePending => deadlineTick == clockSource.CurrentValue.Ticks;

            public void Reset()
            {
                lastRearmTick = clockSource.CurrentValue.Ticks;
                deadlineTick = null;
                timer.Reset();
                Selection = 0;
                Threshold = CounterMask;
                measuring = false;
                Overflow = false;
                elapsedBeforeInterval = 0;
            }

            public bool TryStart()
            {
                if(measuring)
                {
                    return false;
                }
                measuring = true;
                ResetCounter();
                return true;
            }

            public void Stop()
            {
                measuring = false;
                timer.Enabled = false;
                if(!DeadlinePending)
                {
                    deadlineTick = null;
                }
            }

            public void ClearCount()
            {
                Overflow = false;
                ResetCounter();
            }

            public void SetThreshold(uint value)
            {
                Threshold = value;
                // OnDeadline commits the completed interval against the new threshold.
                if(!measuring || Overflow || DeadlinePending)
                {
                    return;
                }
                Overflow = Count > Threshold;
                ScheduleDeadline();
            }

            public void SetClock(ulong frequency, uint divider)
            {
                var pending = DeadlinePending;
                var dividerChanged = clockDivider != divider;
                if(dividerChanged)
                {
                    // Reload the divider while preserving the whole INTM cycles already counted.
                    elapsedBeforeInterval += (uint)(timer.Value / clockDivider);
                    clockDivider = divider;
                    timer.Value = 0;
                    timer.RestartPhase();
                }
                clockRunning = frequency != 0;
                if(clockRunning && timer.Frequency != frequency)
                {
                    timer.SetFrequency(frequency);
                }
                timer.Enabled = clockRunning && measuring && elapsedBeforeInterval < CounterMask;
                if(pending)
                {
                    return;
                }
                if(dividerChanged)
                {
                    ScheduleDeadline();
                }
                else
                {
                    deadlineTick = timer.GetExpiryTick();
                }
            }

            private void ResetCounter()
            {
                lastRearmTick = clockSource.CurrentValue.Ticks;
                elapsedBeforeInterval = 0;
                timer.Value = 0;
                timer.RestartPhase();
                timer.Enabled = measuring && clockRunning;
                ScheduleDeadline();
            }

            private void ScheduleDeadline()
            {
                // Schedule only the threshold crossing and saturation, while TMR stays readable between them.
                var deadline = Overflow || Threshold == CounterMask ? CounterMask : Threshold + 1;
                if(elapsedBeforeInterval < deadline)
                {
                    interval = deadline - elapsedBeforeInterval;
                    timer.SetNextInterval((ulong)interval * clockDivider);
                    deadlineTick = timer.GetExpiryTick();
                }
            }

            private void OnDeadline()
            {
                // A coincident callback can reset the counter before its old expiry is delivered.
                if(lastRearmTick == clockSource.CurrentValue.Ticks)
                {
                    return;
                }
                elapsedBeforeInterval += interval;
                deadlineTick = null;
                var wasOverflow = Overflow;
                Overflow |= elapsedBeforeInterval > Threshold;
                ScheduleDeadline();
                if(elapsedBeforeInterval == CounterMask)
                {
                    timer.Enabled = false;
                }
                if(Overflow != wasOverflow)
                {
                    signalOverflow();
                }
            }

            private readonly YuntuCycleTimer timer;
            private readonly IClockSource clockSource;
            private readonly Action signalOverflow;
            private ulong lastRearmTick;
            private ulong? deadlineTick;
            private uint elapsedBeforeInterval, interval;
            private uint clockDivider = 1;
            private bool measuring, clockRunning;
        }

        private const int MonitorBase = 0x10, MonitorStride = 0x10, MonitorCount = 4;
        private const int MonitorEnd = MonitorBase + MonitorStride * MonitorCount;
        private const uint SourceMask = 0x3ff, CounterMask = 0xffffff, MonitorEnable = 1u << 31;
        private readonly Monitor[] monitors = new Monitor[MonitorCount];
        private readonly IMachine machine;
        private readonly YuntuIPC clocks;
        private readonly int clockIndex;
        private uint acknowledgedSource;
        private ulong frequency;
        private bool enabled;
    }
}
