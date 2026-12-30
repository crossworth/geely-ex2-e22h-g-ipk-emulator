using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Timers
{
    public sealed class YuntuETMRQuadrature
    {
        public YuntuETMRQuadrature(IMachine machine, IPeripheral owner)
        {
            for(var phase = 0; phase < filters.Length; phase++)
            {
                var input = phase;
                filters[phase] = new YuntuCycleTimer(machine.ClockSource, owner, $"quadrature phase {phase}",
                    limit: 1, workMode: WorkMode.OneShot);
                filters[phase].LimitReached += () => CompletePhaseFilter(input);
            }
            Reset();
        }

        public event Action Overflowed;
        public bool Enabled => (control & Enable) != 0;
        public bool Overflow { get; private set; }
        // QDDIR describes the wrap while QDTOF is pending.
        public bool CountingDown => Overflow ? overflowedDown : countingDown;
        public uint Position { get; private set; }
        public uint Phases => qualified;
        public uint Initial { get; set; }
        public uint Modulus { get; set; }

        public uint Control
        {
            get => control;
            set
            {
                var previous = control;
                control = value & WritableControl;
                if((previous & Enable) == 0 && Enabled)
                {
                    Position = Initial;
                    countingDown = false;
                }
                if(previous != control)
                {
                    prescalerPhase = 0;
                    ResetPhaseFilters();
                }
            }
        }

        public void Reset()
        {
            control = 0;
            Position = Initial = prescalerPhase = 0;
            Modulus = ushort.MaxValue;
            Overflow = countingDown = overflowedDown = false;
            ResetPhaseFilters();
        }

        public void ClearOverflow() => Overflow = false;

        public void SetClock(ulong frequency, uint divider)
        {
            clockRunning = frequency != 0;
            for(var phase = 0; phase < filters.Length; phase++)
            {
                var filter = filters[phase];
                var pending = ((raw ^ qualified) & (1u << phase)) != 0;
                if(pending && clockDivider != divider)
                {
                    // Keep completed bus cycles and begin a new divided cycle at the new ratio.
                    var remainingBusCycles = (filter.Value + clockDivider - 1) / clockDivider;
                    filter.RestartPhase();
                    filter.SetNextInterval(remainingBusCycles * divider);
                }
                if(clockRunning && filter.Frequency != frequency)
                {
                    filter.SetFrequency(frequency);
                }
                filter.Enabled = clockRunning && pending;
            }
            clockDivider = divider;
        }

        public void SetPhase(int phase, bool high)
        {
            var bit = 1u << phase;
            if(((raw & bit) != 0) == high)
            {
                return;
            }
            raw ^= bit;
            var filter = filters[phase];
            filter.Enabled = false;
            if(!Enabled || !clockRunning)
            {
                qualified = (qualified & ~bit) | (raw & bit);
                return;
            }
            if(((qualified ^ raw) & bit) == 0)
            {
                return;
            }
            var cycles = ((control >> 28) & 15) * ((control >> 24) & 15);
            if(cycles == 0)
            {
                Qualify(phase);
                return;
            }
            filter.StartOneShot((ulong)cycles * clockDivider);
        }

        private void ResetPhaseFilters()
        {
            qualified = raw;
            foreach(var filter in filters)
            {
                filter.Enabled = false;
            }
        }

        private void CompletePhaseFilter(int phase)
        {
            // Another callback at this tick can reset the decoder and rearm this one-shot.
            if(Enabled && clockRunning && !filters[phase].Enabled)
            {
                Qualify(phase);
            }
        }

        private void Qualify(int phase)
        {
            var bit = 1u << phase;
            if(((qualified ^ raw) & bit) == 0)
            {
                return;
            }
            qualified ^= bit;
            var levels = qualified ^ ((control >> 16) & 3);
            var mode = (control >> 4) & 3;
            bool increasing;
            if(mode < 2)
            {
                var distinct = ((levels & 1) != 0) != ((levels & 2) != 0);
                increasing = (phase == 0) == distinct;
                if(mode == 1)
                {
                    increasing = !increasing;
                }
            }
            else
            {
                var countPhase = (int)(mode - 2);
                if(phase != countPhase || (levels & bit) == 0)
                {
                    return;
                }
                increasing = (levels & (bit ^ 3u)) != 0;
            }
            if(++prescalerPhase < (1u << (int)((control >> 12) & 7)))
            {
                return;
            }
            prescalerPhase = 0;
            countingDown = !increasing;
            if(increasing ? Position >= Modulus : Position <= Initial)
            {
                Position = increasing ? Initial : Modulus;
                overflowedDown = countingDown;
                Overflow = true;
                Overflowed?.Invoke();
            }
            else
            {
                Position = increasing ? Position + 1 : Position - 1;
            }
        }

        private const uint Enable = 1;
        private const uint WritableControl = 0xff037031;
        private readonly YuntuCycleTimer[] filters = new YuntuCycleTimer[2];
        private bool clockRunning;
        private bool countingDown, overflowedDown;
        private uint clockDivider = 1;
        private uint control, raw, qualified, prescalerPhase;
    }
}
