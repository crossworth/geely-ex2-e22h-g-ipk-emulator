using System;
using System.Collections.Generic;
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.Miscellaneous;

namespace Antmicro.Renode.Peripherals.Timers
{
    public sealed class YuntuTimer : IDoubleWordPeripheral, IKnownSize, IGPIOReceiver, INumberedGPIOOutput
    {
        public YuntuTimer(IMachine machine, YuntuIPC clocks, int clockIndex)
        {
            this.machine = machine;
            this.clocks = clocks;
            this.clockIndex = clockIndex;
            Connections = new Dictionary<int, IGPIO>
            {
                { 0, new GPIO() }, { 1, new GPIO() }, { 2, new GPIO() }, { 3, new GPIO() }
            };
            timer = new YuntuCycleTimer(machine.ClockSource, this, "TMR comparison", limit: CounterPeriod * 256,
                trackExpiry: true);
            timer.LimitReached += Advance;
            clocks.Connect(clockIndex, UpdateClock);
            Reset();
        }

        public long Size => 0x4c;
        public IReadOnlyDictionary<int, IGPIO> Connections { get; }

        public void SynchronizeTimedAccesses() => YuntuCortexM.InstallTimedAccessHooks(machine, this, GetTimedAccess);

        public void Reset()
        {
            machine.ClockSource.ExecuteInLock(() =>
            {
                timer.Reset();
                control = prescaler = 0;
                enabledChannels = channelFlags = 0;
                Array.Clear(compares, 0, compares.Length);
                foreach(var irq in Connections.Values)
                {
                    irq.Unset();
                }
                Schedule(0, 0);
                UpdateClock();
            });
        }

        public void OnGPIO(int number, bool value)
        {
            if(number == 0 && value != debugHalted)
            {
                debugHalted = value;
                UpdateClock();
            }
        }

        public uint ReadDoubleWord(long offset)
        {
            if((GetTimedAccess(offset) & Access.Read) != 0)
            {
                YuntuCortexM.SyncTimedAccess(machine.GetSystemBus(this));
            }
            clocks.CheckGuestBusClockAccess(this, clockIndex);
            timer.SynchronizeExpiry();
            switch(offset)
            {
                case Control: return control;
                case Prescaler: return prescaler;
                case Counter: return Count(out _);
            }
            if(offset < ChannelBase || offset >= Size)
            {
                return 0;
            }
            var channel = (int)((offset - ChannelBase) / ChannelStride);
            switch(offset % ChannelStride)
            {
                case ChannelControl: return IsEnabled(channel) ? 1u : 0u;
                case ChannelFlag: return (channelFlags >> channel) & 1u;
                case ChannelCompare: return compares[channel];
                default: return 0;
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            var access = GetTimedAccess(offset);
            var cpu = access != 0 ? YuntuCortexM.SyncTimedAccess(machine.GetSystemBus(this)) : null;
            clocks.CheckGuestBusClockAccess(this, clockIndex);
            machine.ClockSource.ExecuteInLock(() => WriteRegister(offset, value));
            if(timer.Enabled && (offset < ChannelBase || offset % ChannelStride != ChannelFlag))
            {
                // The next match may now precede the end of the current translation block.
                cpu?.RequestTranslationBlockRestart(quiet: true);
            }
        }

        private void WriteRegister(long offset, uint value)
        {
            timer.SynchronizeExpiry();
            switch(offset)
            {
                case Control:
                    control = value & (Enable | DisableInDebug);
                    UpdateClock();
                    return;
                case Prescaler:
                    value &= 0xff;
                    if(value != prescaler)
                    {
                        var count = Count(out var progress);
                        prescaler = value;
                        Schedule(count, progress % clockDivider);
                    }
                    return;
                case Counter:
                    Count(out var phase);
                    Schedule(value, phase);
                    return;
            }
            if(offset < ChannelBase || offset >= Size)
            {
                return;
            }
            var channel = (int)((offset - ChannelBase) / ChannelStride);
            switch(offset % ChannelStride)
            {
                case ChannelControl:
                    var count = Count(out var phase);
                    var mask = 1u << channel;
                    enabledChannels = (enabledChannels & ~mask) | ((value & 1u) << channel);
                    Schedule(count, phase);
                    break;
                case ChannelFlag:
                    if((value & 1) != 0)
                    {
                        channelFlags &= ~(1u << channel);
                        Connections[channel].Unset();
                    }
                    break;
                case ChannelCompare:
                    var position = Count(out var prescalerPhase);
                    compares[channel] = value;
                    Schedule(position, prescalerPhase);
                    break;
            }
        }

        private uint Count(out ulong phase)
        {
            var remaining = timer.GetValueAndLimit(out var limit);
            var elapsed = limit - remaining;
            phase = elapsed % Divider;
            return unchecked(start + (uint)(elapsed / Divider));
        }

        private void Schedule(uint count, ulong phase)
        {
            var next = CounterPeriod - count;
            for(var channel = 0; channel < ChannelCount; channel++)
            {
                if(IsEnabled(channel) && compares[channel] > count)
                {
                    next = Math.Min(next, compares[channel] - count);
                }
            }
            start = count;
            endpoint = unchecked((uint)(count + next));
            timer.SetNextInterval(next * Divider, phase);
        }

        private void Advance()
        {
            var count = endpoint;
            Schedule(count, 0);
            uint matches = 0;
            for(var channel = 0; channel < ChannelCount; channel++)
            {
                if(IsEnabled(channel) && compares[channel] == count)
                {
                    matches |= 1u << channel;
                }
            }
            // All comparators see the same tick before an IRQ consumer can rewrite or acknowledge them.
            channelFlags |= matches;
            for(var channel = 0; channel < ChannelCount; channel++)
            {
                if((matches & channelFlags & (1u << channel)) != 0)
                {
                    Connections[channel].Set();
                }
            }
        }

        private void UpdateClock()
        {
            timer.SynchronizeExpiry();
            var (frequency, divider) = clocks.SlowBusClock(clockIndex);
            if(clockDivider != divider)
            {
                var count = Count(out var progress);
                // Reload the bus divider while preserving completed bus cycles in the prescaler.
                var busCycles = progress / clockDivider;
                clockDivider = divider;
                timer.RestartPhase();
                Schedule(count, busCycles * divider);
            }
            if(frequency != 0 && timer.Frequency != frequency)
            {
                timer.SetFrequency(frequency);
            }
            timer.Enabled = frequency != 0 && (control & Enable) != 0
                && !(debugHalted && (control & DisableInDebug) != 0);
        }

        private static Access GetTimedAccess(long offset) => offset switch
        {
            Control or Prescaler => Access.Write,
            Counter => Access.ReadAndWrite,
            >= ChannelBase when offset % ChannelStride == ChannelFlag => Access.ReadAndWrite,
            >= ChannelBase when offset % ChannelStride is ChannelCompare or ChannelControl => Access.Write,
            _ => 0,
        };

        private bool IsEnabled(int channel) => (enabledChannels & (1u << channel)) != 0;
        private ulong Divider => (prescaler + 1UL) * clockDivider;

        private const ulong CounterPeriod = 1UL << 32;
        private const int ChannelCount = 4;
        private const int Control = 0, Prescaler = 4, Counter = 8, ChannelBase = 0x10, ChannelStride = 0x10;
        private const int ChannelControl = 0, ChannelFlag = 4, ChannelCompare = 8;
        private const uint Enable = 1, DisableInDebug = 1 << 1;
        private readonly IMachine machine;
        private readonly YuntuIPC clocks;
        private readonly int clockIndex;
        private readonly YuntuCycleTimer timer;
        private readonly uint[] compares = new uint[ChannelCount];
        private uint control, prescaler, start, endpoint, enabledChannels, channelFlags;
        private uint clockDivider = 1;
        private bool debugHalted;
    }
}
