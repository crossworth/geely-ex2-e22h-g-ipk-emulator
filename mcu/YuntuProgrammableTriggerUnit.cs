using System;
using System.Collections.Generic;
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Timers
{
    public sealed class YuntuProgrammableTriggerUnit : IDoubleWordPeripheral, IKnownSize, IGPIOReceiver, INumberedGPIOOutput
    {
        public YuntuProgrammableTriggerUnit(IMachine machine, YuntuIPC clocks, int clockIndex)
        {
            this.machine = machine;
            this.clocks = clocks;
            this.clockIndex = clockIndex;
            var connections = new Dictionary<int, IGPIO>();
            for(var channel = 0; channel < ChannelCount; channel++)
            {
                connections.Add(channel, new GPIO());
            }
            Connections = connections;
            timer = new YuntuCycleTimer(machine.ClockSource, this, "PTU compare", 1,
                workMode: WorkMode.OneShot);
            timer.LimitReached += Match;
            clocks.Connect(clockIndex, UpdateClock, Reset);
            Reset();
        }

        public long Size => 0x198;
        public IReadOnlyDictionary<int, IGPIO> Connections { get; }
        public GPIO IRQ { get; } = new GPIO();
        public GPIO DMARequest { get; } = new GPIO();
        public GPIO Pulse { get; } = new GPIO();

        public void SynchronizeTimedAccesses() => YuntuCortexM.InstallTimedAccessHooks(machine, this, GetTimedAccess);

        public void Reset()
        {
            timer.Reset();
            control = prescaler = interruptEnable = flags = channels = channelFlags = pulseEnable = 0;
            modulo = bufferedModulo = interruptDelay = bufferedInterruptDelay = 0xffff;
            pulseDelay = bufferedPulseDelay = 0;
            Array.Clear(delays, 0, delays.Length);
            Array.Clear(bufferedDelays, 0, bufferedDelays.Length);
            Stop();
            foreach(var output in Connections.Values)
            {
                output.Unset();
            }
            Pulse.Unset();
            UpdateClock();
            UpdateSignals();
        }

        public void OnGPIO(int number, bool value)
        {
            if(number != 0 || externalTriggerHigh == value)
            {
                return;
            }
            externalTriggerHigh = value;
            if(value && (control & SoftwareSource) == 0)
            {
                Trigger();
            }
        }

        public uint ReadDoubleWord(long offset)
        {
            var synchronized = TrySyncNativeTime(offset, Access.Read, out var cpu);
            clocks.CheckGuestBusClockAccess(this, clockIndex);
            if(!synchronized)
            {
                cpu?.SyncTime();
            }
            switch(offset)
            {
                case Control: return control;
                case Prescaler: return prescaler;
                case InterruptEnable: return interruptEnable;
                case Status: return flags;
                case Modulo: return modulo;
                case Counter: return Count(out _) & 0xffff;
                case InterruptDelay: return interruptDelay;
                case ChannelControl: return channels;
                case ChannelStatus: return channelFlags << 16;
                case PulseEnable: return pulseEnable;
                case PulseDelay: return pulseDelay;
                default:
                    return IsChannelDelay(offset) ? delays[(offset - ChannelDelay) / 4] : 0;
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            var synchronized = TrySyncNativeTime(offset, Access.Write, out var cpu);
            clocks.CheckGuestBusClockAccess(this, clockIndex);
            if(clocks.IsResetAsserted(clockIndex))
            {
                return;
            }
            if(!synchronized)
            {
                cpu?.SyncTime();
            }
            switch(offset)
            {
                case Control:
                    WriteControl(value);
                    UpdateSignals();
                    break;
                case Prescaler:
                    WritePrescaler(value);
                    break;
                case InterruptEnable:
                    interruptEnable = value & 1;
                    UpdateSignals();
                    break;
                case Status:
                    flags &= ~(value & 1);
                    UpdateSignals();
                    break;
                case ChannelControl:
                    channels = value & 0xffff;
                    Reschedule();
                    break;
                case ChannelStatus:
                    channelFlags &= ~((value >> 16) & 0xff);
                    break;
                case PulseEnable:
                    pulseEnable = value & 1;
                    if(pulseEnable == 0)
                    {
                        Pulse.Unset();
                    }
                    Reschedule();
                    break;
                default:
                    if((control & LoadPending) == 0)
                    {
                        WriteBuffered(offset, value);
                    }
                    break;
            }
            if(timer.Enabled && (offset is Control or Prescaler or ChannelControl or PulseEnable) && cpu is TranslationCPU translatingCPU)
            {
                // The committed write can move the next compare into the current CPU slice.
                translatingCPU.RequestTranslationBlockRestart(quiet: true);
            }
        }

        private void WriteControl(uint value)
        {
            var old = control;
            control = (value & 0x7d) | (old & LoadPending);
            if((control & Enable) == 0)
            {
                control &= ~LoadPending;
                Stop();
                Pulse.Unset();
                return;
            }
            if((old & Enable) == 0 || (value & LoadPending) != 0)
            {
                control |= LoadPending;
            }
            if((control & (LoadPending | LoadAtRollover | LoadAtTrigger)) == LoadPending)
            {
                Load();
                Reschedule();
            }
            if((value & SoftwareTrigger) != 0 && (control & SoftwareSource) != 0)
            {
                Trigger();
            }
        }

        private void WriteBuffered(long offset, uint value)
        {
            switch(offset)
            {
                case Modulo: bufferedModulo = value & 0xffff; break;
                case InterruptDelay: bufferedInterruptDelay = value & 0xffff; break;
                case PulseDelay: bufferedPulseDelay = value; break;
                default:
                    if(IsChannelDelay(offset))
                    {
                        bufferedDelays[(offset - ChannelDelay) / 4] = value & 0xffff;
                    }
                    break;
            }
        }

        private void Load()
        {
            modulo = bufferedModulo;
            interruptDelay = bufferedInterruptDelay;
            pulseDelay = bufferedPulseDelay;
            Array.Copy(bufferedDelays, delays, ChannelCount);
            control &= ~LoadPending;
        }

        private void Trigger()
        {
            if((control & Enable) == 0 || clocks.FastBusClock(clockIndex).Frequency == 0)
            {
                return;
            }
            if((control & (LoadPending | LoadAtTrigger)) == (LoadPending | LoadAtTrigger))
            {
                Load();
                Reschedule();
            }
            if(!running)
            {
                StartCycle(triggerInput: true);
            }
            else
            {
                EmitPretriggers(CapturePretriggers(count: null, triggerInput: true));
            }
        }

        private void StartCycle(bool triggerInput = false)
        {
            cycleGeneration++;
            running = true;
            if(ProcessMatches(0, triggerInput))
            {
                ScheduleAfter(0);
            }
        }

        private void Stop()
        {
            cycleGeneration++;
            running = false;
            compareCount = null;
            timer.Enabled = false;
        }

        private void Match()
        {
            // A queued callback can outlive a reset and reach a newly armed but gated one-shot.
            if(!running || timer.Enabled || lastRearmTick == machine.ClockSource.CurrentValue.Ticks)
            {
                return;
            }
            var count = scheduledCount;
            if(count == CounterPeriod)
            {
                StartCycle();
                return;
            }
            if(!ProcessMatches(count))
            {
                return;
            }
            if(count == EndCount)
            {
                if((control & (LoadPending | LoadAtRollover)) == (LoadPending | LoadAtRollover))
                {
                    Load();
                }
                if((control & Continuous) != 0)
                {
                    StartCycle();
                }
                else
                {
                    // Normal completion stops the counter. Pulse-out retains the last compare level.
                    Stop();
                }
            }
            else
            {
                ScheduleAfter(count);
            }
        }

        private bool ProcessMatches(uint count, bool triggerInput = false)
        {
            // The one-shot has already reloaded by the time its compare callback runs.
            var generation = cycleGeneration;
            var previousCompareCount = compareCount;
            compareCount = count;
            try
            {
                // All compares on this tick are visible before a connected peripheral receives an edge.
                var pretriggers = CapturePretriggers(count, triggerInput);
                if(interruptDelay == count)
                {
                    flags |= 1;
                    UpdateSignals();
                }
                if(generation != cycleGeneration)
                {
                    return false;
                }
                EmitPretriggers(pretriggers);
                if(generation == cycleGeneration && pulseEnable != 0)
                {
                    if((pulseDelay & 0xffff) == count)
                    {
                        Pulse.Set();
                    }
                    if(generation == cycleGeneration && (pulseDelay >> 16) == count)
                    {
                        Pulse.Unset();
                    }
                }
                return generation == cycleGeneration;
            }
            finally
            {
                if(generation == cycleGeneration)
                {
                    compareCount = previousCompareCount;
                }
            }
        }

        private uint CapturePretriggers(uint? count, bool triggerInput)
        {
            uint pretriggers = 0;
            for(var channel = 0; channel < ChannelCount; channel++)
            {
                var mask = 1u << channel;
                if((channels & mask) == 0)
                {
                    continue;
                }
                var matched = count == delays[channel];
                if(matched)
                {
                    channelFlags |= mask;
                }
                var delayEnabled = (channels & (mask << ChannelCount)) != 0;
                if(delayEnabled ? matched : triggerInput)
                {
                    pretriggers |= mask;
                }
            }
            return pretriggers;
        }

        private void EmitPretriggers(uint pretriggers)
        {
            // Signal consumers may reset or restart the counter before this batch completes.
            var generation = cycleGeneration;
            for(var channel = 0; pretriggers != 0 && generation == cycleGeneration; channel++, pretriggers >>= 1)
            {
                if((pretriggers & 1) != 0)
                {
                    Connections[channel].Set();
                    Connections[channel].Unset();
                }
            }
        }

        private void Reschedule()
        {
            if(running && !ComparePending)
            {
                var count = Count(out var prescalerProgress);
                ScheduleAfter(count, rearm: false, prescalerProgress: prescalerProgress);
            }
        }

        private void WritePrescaler(uint value)
        {
            var count = Count(out _);
            var previousDivider = Divider;
            prescaler = value & 0x1f;
            if(running && !ComparePending && Divider != previousDivider)
            {
                timer.RestartPhase();
                ScheduleAfter(count, rearm: false);
            }
        }

        private uint Count(out ulong prescalerProgress)
        {
            prescalerProgress = 0;
            if(!running)
            {
                return 0;
            }
            if(compareCount is uint count)
            {
                return count;
            }
            if(ComparePending)
            {
                return scheduledCount;
            }
            var divider = Divider;
            var remaining = timer.Value;
            var countsToMatch = (remaining + divider - 1) / divider;
            prescalerProgress = countsToMatch * divider - remaining;
            return scheduledCount - (uint)countsToMatch;
        }

        private void ScheduleAfter(uint count, bool rearm = true, ulong prescalerProgress = 0)
        {
            var next = count < EndCount ? EndCount : CounterPeriod;
            next = EarlierMatch(next, count, interruptDelay);
            for(var channel = 0; channel < ChannelCount; channel++)
            {
                if((channels & (1u << channel)) != 0)
                {
                    next = EarlierMatch(next, count, delays[channel]);
                }
            }
            if(pulseEnable != 0)
            {
                next = EarlierMatch(next, count, pulseDelay & 0xffff);
                next = EarlierMatch(next, count, pulseDelay >> 16);
            }
            scheduledCount = next;
            // Count source-clock cycles so the prescaler ratio stays exact.
            var cycles = (next - count) * Divider;
            if(rearm)
            {
                lastRearmTick = machine.ClockSource.CurrentValue.Ticks;
                timer.StartOneShot(cycles);
                clockPaused = clocks.FastBusClock(clockIndex).Frequency == 0;
                if(clockPaused)
                {
                    timer.Enabled = false;
                }
            }
            else
            {
                timer.Limit = cycles - prescalerProgress;
            }
        }

        private void UpdateClock()
        {
            var (frequency, divider) = clocks.FastBusClock(clockIndex);
            // Renode disables all expired one-shots before dispatching the first callback.
            // A clock change from a peer must not restart a compare already due this tick.
            var pending = ComparePending;
            if(running && !pending && divider != busDivider)
            {
                var count = Count(out var prescalerProgress);
                // A bus divider change preserves the complete pulses already seen by PRS.
                var completePulses = prescalerProgress / busDivider;
                busDivider = divider;
                timer.RestartPhase();
                ScheduleAfter(count, rearm: false, prescalerProgress: completePulses * divider);
            }
            else
            {
                busDivider = divider;
            }
            if(frequency != 0 && timer.Frequency != frequency)
            {
                timer.SetFrequency(frequency);
            }
            if(!pending)
            {
                clockPaused = frequency == 0;
                timer.Enabled = running && !clockPaused;
            }
        }

        private bool TrySyncNativeTime(long offset, Access access, out ICPU cpu)
        {
            var bus = machine.GetSystemBus(this);
            bus.TryGetCurrentCPU(out cpu);
            return cpu is YuntuCortexM { SupportsMMIOPrefixSync: true } yuntuCpu && (GetTimedAccess(offset) & access) != 0
                && bus.TryGetTransactionInitiator(out var initiator) && ReferenceEquals(initiator, yuntuCpu)
                && yuntuCpu.TrySyncTimeBeforeTimedMMIO();
        }

        private static Access GetTimedAccess(long offset) => offset switch
        {
            Counter => Access.Read,
            Prescaler or InterruptEnable or ChannelControl or PulseEnable => Access.Write,
            Control or Status or Modulo or InterruptDelay or ChannelStatus or PulseDelay => Access.ReadAndWrite,
            _ when IsChannelDelay(offset) && offset % sizeof(uint) == 0 => Access.ReadAndWrite,
            _ => 0,
        };

        private void UpdateSignals()
        {
            IRQ.Set((control & DMAEnable) == 0 && (flags & interruptEnable) != 0);
            // An IRQ consumer may reconfigure CTRL before the DMA level is published.
            DMARequest.Set((control & DMAEnable) != 0 && flags != 0);
        }

        private bool ComparePending => running && !clockPaused && !timer.Enabled;
        private ulong Divider => (Multipliers[prescaler & 3] << (int)(prescaler >> 2)) * busDivider;
        private uint EndCount => Math.Max(1u, modulo);
        private static uint EarlierMatch(uint next, uint count, uint match) => match > count ? Math.Min(next, match) : next;
        private static bool IsChannelDelay(long offset) => offset >= ChannelDelay && offset < ChannelDelay + ChannelCount * 4;

        private const int Control = 0, Prescaler = 4, InterruptEnable = 8, Status = 0xc;
        private const int Modulo = 0x10, Counter = 0x14, InterruptDelay = 0x18;
        private const int ChannelControl = 0x20, ChannelStatus = 0x24, ChannelDelay = 0x28;
        private const int PulseEnable = 0x190, PulseDelay = 0x194, ChannelCount = 8;
        private const uint CounterPeriod = 1u << 16;
        private const uint Enable = 1, LoadPending = 2, LoadAtRollover = 4, LoadAtTrigger = 8;
        private const uint Continuous = 0x10, SoftwareSource = 0x20, DMAEnable = 0x40, SoftwareTrigger = 0x80;
        private static readonly uint[] Multipliers = { 1, 10, 20, 40 };
        private readonly uint[] delays = new uint[ChannelCount], bufferedDelays = new uint[ChannelCount];
        private readonly IMachine machine;
        private readonly YuntuIPC clocks;
        private readonly int clockIndex;
        private readonly YuntuCycleTimer timer;
        private uint control, prescaler, interruptEnable, flags, channels, channelFlags, pulseEnable;
        private uint modulo, bufferedModulo, interruptDelay, bufferedInterruptDelay, pulseDelay, bufferedPulseDelay;
        private uint scheduledCount, busDivider = 1;
        private ulong cycleGeneration, lastRearmTick;
        private uint? compareCount;
        private bool running, externalTriggerHigh, clockPaused;
    }
}
