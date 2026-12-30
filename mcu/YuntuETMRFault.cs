using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Timers
{
    public sealed class YuntuETMRFault
    {
        public YuntuETMRFault(IMachine machine, IPeripheral owner)
        {
            this.machine = machine;
            this.owner = owner;
        }

        public event Action Changed;
        public uint Inputs => qualified;
        public uint Flags { get; private set; }
        public bool ForcesPWM { get; private set; }
        public uint RecoveryOpportunity => ReadyToRecover ? (control >> 18) & 3 : 0;

        public uint Control
        {
            get => control;
            set
            {
                var previous = control;
                control = value & WritableControl;
                if(((previous ^ control) & InputConfiguration) != 0)
                {
                    if((control & Stretch) == 0 || (clockFrequency == 0 && (control & Combinational) != 0))
                    {
                        CancelStretch();
                    }
                    QualifyInputs();
                }
                Refresh();
            }
        }

        public void Reset()
        {
            control = stableActive = active = Flags = 0;
            ForcesPWM = false;
            functional = true;
            qualified = raw;
            foreach(var filter in filters)
            {
                if(filter != null)
                {
                    filter.Enabled = false;
                }
            }
            CancelStretch();
        }

        public void SetFunctional(bool enabled)
        {
            functional = enabled;
            if(!enabled)
            {
                CancelStretch();
            }
            QualifyInputs();
            Refresh();
        }

        public void SetClock(ulong sourceFrequency, uint divider)
        {
            if(clockFrequency == sourceFrequency && clockDivider == divider)
            {
                return;
            }
            var wasRunning = clockFrequency != 0;
            var previousDivider = clockDivider;
            clockFrequency = sourceFrequency;
            clockDivider = divider;
            for(var input = 0; input < InputCount; input++)
            {
                var filter = filters[input];
                UpdateTimerClock(filter, previousDivider, sourceFrequency != 0 && filter?.Enabled == true);
                UpdateTimerClock(stretches[input], previousDivider, (held & (1u << input)) != 0);
            }
            if(wasRunning == (sourceFrequency != 0))
            {
                return;
            }
            if(sourceFrequency == 0 && (control & Combinational) != 0)
            {
                CancelStretch();
            }
            QualifyInputs();
            Refresh();
        }

        private void UpdateTimerClock(YuntuCycleTimer timer, uint previousDivider, bool pending)
        {
            if(timer == null)
            {
                return;
            }
            if(pending && previousDivider != clockDivider)
            {
                var remainingBusCycles = (timer.Value + previousDivider - 1) / previousDivider;
                timer.RestartPhase();
                timer.SetNextInterval(remainingBusCycles * clockDivider);
            }
            if(clockFrequency != 0 && timer.Frequency != clockFrequency)
            {
                timer.SetFrequency(clockFrequency);
            }
            timer.Enabled = clockFrequency != 0 && pending;
        }

        public void SetInput(int input, bool high)
        {
            var bit = 1u << input;
            if(((raw & bit) != 0) == high)
            {
                return;
            }
            raw ^= bit;
            if(StartQualification(input))
            {
                Refresh();
            }
        }

        public void Acknowledge(uint flags)
        {
            Flags &= ~flags;
            Refresh();
        }

        public bool RecoverAt(bool midpoint, bool modulus)
        {
            var opportunity = RecoveryOpportunity;
            if((opportunity == 1 && midpoint) || (opportunity == 2 && modulus))
            {
                ForcesPWM = false;
                return true;
            }
            return false;
        }

        private bool ReadyToRecover => ForcesPWM && active == 0 &&
            (AutoRecovery == 1 || AutoRecovery == 2 || (AutoRecovery == 0 && Flags == 0));

        private uint AutoRecovery => (control >> 16) & 3;

        private void QualifyInputs()
        {
            for(var input = 0; input < InputCount; input++)
            {
                StartQualification(input);
            }
        }

        private bool StartQualification(int input)
        {
            var filter = filters[input];
            if(filter != null)
            {
                filter.Enabled = false;
            }
            var bit = 1u << input;
            if(((qualified ^ raw) & bit) == 0)
            {
                return false;
            }
            if(functional && clockFrequency == 0 && (control & Combinational) == 0)
            {
                return false;
            }
            var cycles = ((control >> 28) & 15) * ((control >> 24) & 15);
            if(!functional || clockFrequency == 0 || cycles == 0 || (control & bit) == 0)
            {
                qualified ^= bit;
                return true;
            }
            if(filter == null)
            {
                filter = NewTimer("fault filter", input);
                filter.LimitReached += () =>
                {
                    // A prior callback can stop the bus or start a fresh qualification on this tick.
                    if(clockFrequency == 0 || filterStartedAt[input] == machine.ClockSource.CurrentValue.Ticks ||
                        ((qualified ^ raw) & bit) == 0)
                    {
                        return;
                    }
                    qualified = (qualified & ~bit) | (raw & bit);
                    Refresh(filter.CycleOffset);
                };
                filters[input] = filter;
            }
            filterStartedAt[input] = machine.ClockSource.CurrentValue.Ticks;
            filter.StartOneShot((ulong)cycles * clockDivider);
            return false;
        }

        private void Refresh(ulong sourceOffset = 0)
        {
            var enabled = functional ? control & InputMask : 0;
            var stable = (qualified ^ (control >> 8)) & enabled;
            var newlyAsserted = stable & ~stableActive;
            stableActive = stable;
            if((control & Stretch) != 0 && clockFrequency != 0)
            {
                for(var input = 0; newlyAsserted >> input != 0; input++)
                {
                    var bit = 1u << input;
                    if((newlyAsserted & bit) == 0)
                    {
                        continue;
                    }
                    var stretch = stretches[input];
                    if(stretch == null)
                    {
                        var index = input;
                        stretch = NewTimer("fault stretch", input);
                        stretch.LimitReached += () =>
                        {
                            if((held & bit) == 0 || stretchedAt[index] == machine.ClockSource.CurrentValue.Ticks)
                            {
                                return;
                            }
                            held &= ~bit;
                            Refresh();
                        };
                        stretches[input] = stretch;
                    }
                    held |= bit;
                    stretchedAt[input] = machine.ClockSource.CurrentValue.Ticks;
                    var duration = MinimumStretchBusCycles * clockDivider;
                    if(sourceOffset != 0)
                    {
                        stretch.StartOneShot(duration, sourceOffset);
                    }
                    else
                    {
                        stretch.StartOneShot(duration);
                    }
                }
            }
            var next = stable | (held & enabled);
            Flags |= next & ~active;
            if(AutoRecovery == 2)
            {
                Flags &= ~(active & ~next);
            }
            active = next;
            if(active != 0)
            {
                ForcesPWM = true;
            }
            else if(enabled == 0 || RecoveryOpportunity == 3)
            {
                ForcesPWM = false;
            }
            Changed?.Invoke();
        }

        private void CancelStretch()
        {
            held = 0;
            foreach(var timer in stretches)
            {
                if(timer != null)
                {
                    timer.Enabled = false;
                }
            }
        }

        private YuntuCycleTimer NewTimer(string name, int input)
        {
            var timer = new YuntuCycleTimer(machine.ClockSource, owner, $"{name} {input}",
                limit: 1, workMode: WorkMode.OneShot);
            timer.SetFrequency(clockFrequency);
            return timer;
        }

        private const int InputCount = 4;
        private const ulong MinimumStretchBusCycles = 2;
        private const uint InputMask = 0xf;
        private const uint Combinational = 1u << 20, Stretch = 1u << 21;
        private const uint InputConfiguration = 0xff300f0f;
        private const uint WritableControl = 0xff3f0f0f;
        private readonly IMachine machine;
        private readonly IPeripheral owner;
        private readonly YuntuCycleTimer[] filters = new YuntuCycleTimer[InputCount];
        private readonly ulong[] filterStartedAt = new ulong[InputCount];
        private readonly YuntuCycleTimer[] stretches = new YuntuCycleTimer[InputCount];
        private readonly ulong[] stretchedAt = new ulong[InputCount];
        private bool functional = true;
        private ulong clockFrequency;
        private uint clockDivider = 1;
        private uint control, raw, qualified, stableActive, held, active;
    }
}
