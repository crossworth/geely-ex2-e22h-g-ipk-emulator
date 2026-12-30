using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.Miscellaneous;

namespace Antmicro.Renode.Peripherals.Timers
{
    public sealed class YuntuPeriodicTimer : IDoubleWordPeripheral, IKnownSize, IGPIOReceiver
    {
        public YuntuPeriodicTimer(IMachine machine, YuntuIPC clocks, int clockIndex)
        {
            this.machine = machine;
            this.clocks = clocks;
            this.clockIndex = clockIndex;
            Connections = new GPIO[ChannelCount];
            for(var i = 0; i < ChannelCount; i++)
            {
                var channel = i;
                Connections[i] = new GPIO();
                timers[i] = new YuntuCycleTimer(machine.ClockSource, this, $"channel{i}", limit: MaximumSourceCycles);
                timers[i].LimitReached += () => Expire(channel);
            }
            clocks.Connect(clockIndex, UpdateClock, Reset);
            Reset();
        }

        public GPIO Channel0 => Connections[0];
        public GPIO Channel1 => Connections[1];
        public GPIO Channel2 => Connections[2];
        public GPIO Channel3 => Connections[3];
        public GPIO Trigger0 => Triggers[0];
        public GPIO Trigger1 => Triggers[1];
        public GPIO Trigger2 => Triggers[2];
        public GPIO Trigger3 => Triggers[3];
        private GPIO[] Connections { get; }
        private GPIO[] Triggers { get; } = new[] { new GPIO(), new GPIO(), new GPIO(), new GPIO() };
        public long Size => 0x140;

        public void SynchronizeTimedAccesses() => YuntuCortexM.InstallTimedAccessHooks(machine, this, GetTimedAccess);

        public void OnGPIO(int number, bool value)
        {
            if(number != 0 || value == debugHalted)
            {
                return;
            }
            debugHalted = value;
            for(var channel = 0; channel < ChannelCount; channel++)
            {
                UpdateTimer(channel, false);
            }
            DeliverPendingTimeouts();
        }

        public void Reset()
        {
            var generation = ++resetGeneration;
            moduleControl = 0;
            for(var channel = 0; channel < ChannelCount; channel++)
            {
                timers[channel].Reset();
                start[channel] = controls[channel] = 0;
                Reload(channel);
                flags[channel] = pendingTimeouts[channel] = false;
            }
            UpdateClock();
            // Every channel is in reset before an IRQ or trigger consumer can observe the module.
            for(var channel = 0; channel < ChannelCount && generation == resetGeneration; channel++)
            {
                UpdateInterrupt(channel);
                if(generation != resetGeneration) return;
                Triggers[channel].Unset();
            }
        }

        public uint ReadDoubleWord(long offset)
        {
            if((GetTimedAccess(offset) & Access.Read) != 0)
            {
                YuntuCortexM.SyncTimedAccess(machine.GetSystemBus(this));
            }
            clocks.CheckGuestBusClockAccess(this, clockIndex);
            if(offset == 0) return moduleControl;
            if(offset < ChannelsBase) return 0;
            var channel = (int)(offset - ChannelsBase) / ChannelStride;
            switch(offset % ChannelStride)
            {
                case ChannelStartOffset: return start[channel];
                case ChannelCurrentOffset: return CurrentCount(channel, clockDivider);
                case ChannelControlOffset: return controls[channel];
                case ChannelFlagOffset: return flags[channel] ? 1u : 0u;
                default: return 0;
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            var timedCpu = GetTimedAccess(offset) != 0 ? YuntuCortexM.SyncTimedAccess(machine.GetSystemBus(this)) : null;
            clocks.CheckGuestBusClockAccess(this, clockIndex);
            if(clocks.IsResetAsserted(clockIndex)) return;
            if(offset == 0)
            {
                var previousControl = moduleControl;
                moduleControl = value & 3;
                var enabling = (previousControl & TimerEnable) == 0 && (moduleControl & TimerEnable) != 0;
                var deadlineArmed = false;
                for(var i = 0; i < ChannelCount; i++)
                {
                    UpdateTimer(i, enabling && Enabled(i));
                    deadlineArmed |= timedCpu != null && previousControl != moduleControl && timers[i].Enabled;
                }
                DeliverPendingTimeouts();
                if(deadlineArmed)
                {
                    timedCpu.RequestTranslationBlockRestart(quiet: true);
                }
                return;
            }
            if(offset < ChannelsBase) return;
            var channel = (int)(offset - ChannelsBase) / ChannelStride;
            switch(offset % ChannelStride)
            {
                case ChannelStartOffset:
                    start[channel] = value;
                    break;
                case ChannelCurrentOffset:
                    var cyclesToNextTick = timers[channel].Value % clockDivider;
                    pendingTimeouts[channel] = false;
                    lastRearmTick[channel] = machine.ClockSource.CurrentValue.Ticks;
                    timers[channel].Value = (ulong)value * clockDivider + (cyclesToNextTick == 0 ? clockDivider : cyclesToNextTick);
                    if(timers[channel].Enabled)
                    {
                        timedCpu?.RequestTranslationBlockRestart(quiet: true);
                    }
                    break;
                case ChannelControlOffset:
                    var inactive = !Enabled(channel);
                    var previousChannelControl = controls[channel];
                    controls[channel] = value & (channel == 0 ? 3u : 7u);
                    if(((previousChannelControl ^ controls[channel]) & TimerChain) != 0)
                    {
                        lastRearmTick[channel] = machine.ClockSource.CurrentValue.Ticks;
                    }
                    UpdateTimer(channel, inactive && Enabled(channel));
                    UpdateInterrupt(channel);
                    if(timedCpu != null && ((previousChannelControl ^ controls[channel]) & (TimerEnable | TimerChain)) != 0
                        && timers[channel].Enabled)
                    {
                        timedCpu.RequestTranslationBlockRestart(quiet: true);
                    }
                    break;
                case ChannelFlagOffset:
                    if((value & TimeoutFlag) != 0) flags[channel] = false;
                    UpdateInterrupt(channel);
                    break;
            }
        }

        private void Expire(int channel)
        {
            // A trigger consumer can stop or rearm another channel whose old expiry is already queued.
            if(!Independent(channel) || lastRearmTick[channel] == machine.ClockSource.CurrentValue.Ticks)
            {
                return;
            }
            // Renode has already counted the last cycle. Reload here to retain its fractional
            // phase, even if a simultaneous trigger has suspended the peripheral clock.
            Reload(channel);
            if(!timers[channel].Enabled)
            {
                pendingTimeouts[channel] = true;
                return;
            }
            DeliverTimeout(channel);
        }

        private void DeliverPendingTimeouts()
        {
            for(var channel = 0; channel < ChannelCount; channel++)
            {
                if(pendingTimeouts[channel] && timers[channel].Enabled)
                {
                    pendingTimeouts[channel] = false;
                    DeliverTimeout(channel);
                }
            }
        }

        private void DeliverTimeout(int channel)
        {
            var generation = resetGeneration;
            // Decide which timers expired before a downstream callback can reconfigure the chain or clear a flag.
            var lastExpired = LatchTimeouts(channel);
            for(; channel <= lastExpired && generation == resetGeneration; channel++)
            {
                var trigger = Triggers[channel];
                trigger.Set();
                // A downstream trigger or IRQ callback can reset the module before this expiry returns.
                if(generation != resetGeneration) return;
                trigger.Unset();
                if(generation != resetGeneration) return;
                UpdateInterrupt(channel);
            }
        }

        private int LatchTimeouts(int channel)
        {
            while(true)
            {
                flags[channel] |= (controls[channel] & 2) != 0;
                var next = channel + 1;
                if(next == ChannelCount || !Enabled(next) || (controls[next] & TimerChain) == 0)
                {
                    return channel;
                }
                var remaining = timers[next].Value;
                if(remaining > clockDivider)
                {
                    timers[next].Value = remaining - clockDivider;
                    return channel;
                }
                channel = next;
                Reload(channel);
            }
        }

        private uint CurrentCount(int channel, uint divider)
        {
            var cycles = timers[channel].Value;
            return cycles == 0 ? 0 : (uint)((cycles - 1) / divider);
        }

        private void Reload(int channel) => timers[channel].SetNextInterval(((ulong)start[channel] + 1) * clockDivider);

        private void UpdateTimer(int channel, bool reload)
        {
            if(reload)
            {
                // EN/TEN starts a new interval after a partial tick was abandoned.
                lastRearmTick[channel] = machine.ClockSource.CurrentValue.Ticks;
                timers[channel].RestartPhase();
                Reload(channel);
            }
            var debugStopped = debugHalted && (moduleControl & Freeze) != 0;
            var independent = Independent(channel);
            if(!independent || reload) pendingTimeouts[channel] = false;
            timers[channel].Enabled = clockRunning && !debugStopped && independent;
        }

        private static Access GetTimedAccess(long offset) => offset switch
        {
            0 => Access.Write,
            >= ChannelsBase when offset % ChannelStride is ChannelCurrentOffset or ChannelFlagOffset => Access.ReadAndWrite,
            >= ChannelsBase when offset % ChannelStride is ChannelStartOffset or ChannelControlOffset => Access.Write,
            _ => 0,
        };

        private void UpdateClock()
        {
            var (frequency, divider) = clocks.SlowBusClock(clockIndex);
            clockRunning = frequency != 0;
            var previousDivider = clockDivider;
            clockDivider = divider;
            for(var channel = 0; channel < ChannelCount; channel++)
            {
                if(previousDivider != divider)
                {
                    // A divider change keeps TCV and begins a new divided cycle.
                    var count = CurrentCount(channel, previousDivider);
                    timers[channel].RestartPhase();
                    timers[channel].SetNextInterval(((ulong)count + 1) * divider);
                }
                if(clockRunning && timers[channel].Frequency != frequency)
                {
                    timers[channel].SetFrequency(frequency);
                }
                UpdateTimer(channel, false);
            }
            DeliverPendingTimeouts();
        }

        private void UpdateInterrupt(int channel) => Connections[channel].Set(flags[channel] && (controls[channel] & 2) != 0);
        private bool Enabled(int channel) => (moduleControl & controls[channel] & 1) != 0;
        private bool Independent(int channel) => Enabled(channel) && (controls[channel] & TimerChain) == 0;

        private const int ChannelCount = 4;
        private const ulong MaximumSourceCycles = (1UL << 32) * 16 * 16 * 16;
        private const long ChannelsBase = 0x100;
        private const int ChannelStride = 0x10, ChannelStartOffset = 0, ChannelCurrentOffset = 0x4;
        private const int ChannelControlOffset = 0x8, ChannelFlagOffset = 0xc;
        private const uint TimerEnable = 1, TimerChain = 1 << 2;
        private const uint Freeze = 1 << 1;
        private const uint TimeoutFlag = 1;
        private readonly IMachine machine;
        private readonly YuntuIPC clocks;
        private readonly int clockIndex;
        private readonly YuntuCycleTimer[] timers = new YuntuCycleTimer[ChannelCount];
        private readonly uint[] start = new uint[ChannelCount];
        private readonly uint[] controls = new uint[ChannelCount];
        private readonly bool[] flags = new bool[ChannelCount];
        private readonly bool[] pendingTimeouts = new bool[ChannelCount];
        private readonly ulong[] lastRearmTick = new ulong[ChannelCount];
        private uint moduleControl;
        private uint resetGeneration;
        private uint clockDivider = 1;
        private bool clockRunning;
        private bool debugHalted;
    }
}
