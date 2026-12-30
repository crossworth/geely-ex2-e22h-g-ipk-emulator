using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Timers
{
    public sealed class YuntuETMRDeadTime
    {
        public YuntuETMRDeadTime(IMachine machine, IPeripheral owner, Func<int, uint> deadTime)
        {
            this.machine = machine;
            this.owner = owner;
            this.deadTime = deadTime;
        }

        public event Action DelayedOutputChanged;
        public uint Levels { get; private set; }

        public void Reset() => Drive(0);

        public void SetClock(ulong sourceFrequency, uint busDivider)
        {
            if(frequency == sourceFrequency && divider == busDivider)
            {
                return;
            }
            for(var channel = 0; channel < delays.Length; channel++)
            {
                var delay = delays[channel];
                if(delay == null)
                {
                    continue;
                }
                var pending = (requested & ~Levels & (1u << channel)) != 0;
                if(pending && divider != busDivider)
                {
                    var remainingBusCycles = (delay.Value + divider - 1) / divider;
                    delay.RestartPhase();
                    delay.SetNextInterval(remainingBusCycles * busDivider);
                }
                if(sourceFrequency != 0 && delay.Frequency != sourceFrequency)
                {
                    delay.SetFrequency(sourceFrequency);
                }
                delay.Enabled = sourceFrequency != 0 && pending;
            }
            frequency = sourceFrequency;
            divider = busDivider;
        }

        public void Drive(uint levels, ulong sourceOffset = 0)
        {
            var off = requested & ~levels;
            var on = levels & ~requested;
            requested = levels;
            Levels &= ~off;
            for(var channel = 0; (off | on) >> channel != 0; channel++)
            {
                var bit = 1u << channel;
                if((off & bit) != 0 && delays[channel] != null)
                {
                    delays[channel].Enabled = false;
                }
                if((on & bit) != 0)
                {
                    var cycles = deadTime(channel);
                    if(cycles == 0)
                    {
                        Levels |= bit;
                    }
                    else
                    {
                        DelayTurnOn(channel, cycles, sourceOffset);
                    }
                }
            }
        }

        private void DelayTurnOn(int channel, uint cycles, ulong sourceOffset)
        {
            var delay = delays[channel];
            if(delay == null)
            {
                var bit = 1u << channel;
                delay = new YuntuCycleTimer(machine.ClockSource, owner, $"PWM dead time {channel}",
                    limit: 1, workMode: WorkMode.OneShot);
                if(frequency != 0)
                {
                    delay.SetFrequency(frequency);
                }
                delay.LimitReached += () =>
                {
                    // An earlier callback on this tick may have reset and rearmed the dead time.
                    if(!delay.Enabled && (requested & bit) != 0)
                    {
                        Levels |= bit;
                        DelayedOutputChanged?.Invoke();
                    }
                };
                delays[channel] = delay;
            }
            var duration = (ulong)cycles * divider;
            if(frequency == 0)
            {
                delay.RestartPhase();
                delay.SetNextInterval(duration);
            }
            else if(sourceOffset != 0)
            {
                delay.StartOneShot(duration, sourceOffset);
            }
            else
            {
                delay.StartOneShot(duration);
            }
        }

        private readonly IMachine machine;
        private readonly IPeripheral owner;
        private readonly Func<int, uint> deadTime;
        private readonly YuntuCycleTimer[] delays = new YuntuCycleTimer[8];
        private ulong frequency;
        private uint divider = 1;
        private uint requested;
    }
}
