using System;
using System.Numerics;
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Time;
using Antmicro.Renode.Utilities;

namespace Antmicro.Renode.Peripherals.Timers
{
    public sealed class YuntuCycleTimer : LimitTimer
    {
        public YuntuCycleTimer(IClockSource clockSource, IPeripheral owner, string name, ulong limit,
            Direction direction = Direction.Descending, WorkMode workMode = WorkMode.Periodic, bool trackExpiry = false)
            : base(clockSource, 1, owner, name, limit: limit, direction: direction, workMode: workMode,
                eventEnabled: true, autoUpdate: true)
        {
            this.clockSource = clockSource;
            this.trackExpiry = trackExpiry;
            expiry = OnLimitReached;
            restorePhaseAtExpiry = RestorePhaseAtExpiry;
            reloadAtExpiry = ReloadAtExpiry;
        }

        public override bool Enabled
        {
            get => base.Enabled;
            set
            {
                if(base.Enabled == value)
                {
                    return;
                }
                var now = clockSource.CurrentValue.Ticks;
                var previousTick = phaseTick;
                if(!value)
                {
                    suspendedPhase = PhaseAt(now);
                }
                phaseTick = now;
                base.Enabled = value;
                // Preserve the armed deadline for an expiry queued before a gate change.
                // Reopening on the same tick consumes no time and need not move that deadline.
                if(value && (previousTick != now || !deadline.HasValue))
                {
                    RememberDeadline();
                }
            }
        }

        public new ulong Limit
        {
            get => base.Limit;
            set
            {
                base.Limit = value;
                RememberDeadline();
            }
        }

        public new ulong Value
        {
            get => base.Value;
            set
            {
                base.Value = value;
                RememberDeadline();
            }
        }

        public new void ResetValue()
        {
            base.ResetValue();
            RememberDeadline();
        }

        public override void Reset()
        {
            base.Reset();
            ResetPhase();
            RememberDeadline();
        }

        // Fraction of the current cycle, in units of 1 / TimeInterval.TicksPerSecond.
        // One-shot timers are disabled before their expiry callback runs.
        internal ulong CyclePhase => Enabled ? PhaseAt(clockSource.CurrentValue.Ticks)
            : completing ? expiryPhase : suspendedPhase;

        // Elapsed source cycles since the ideal expiry, in the same units as CyclePhase.
        internal ulong CycleOffset => completing && !discardExpiryCarry
            ? expiryWholeCycles * TimeInterval.TicksPerSecond + expiryPhase : CyclePhase;

        public void SetFrequency(ulong value)
        {
            Frequency = value;
            ResetPhase();
            RememberDeadline();
        }

        internal void SetFrequencyPreservingPhase(ulong value)
        {
            clockSource.ExecuteInLock(() =>
            {
                var offset = CycleOffset;
                Frequency = value;
                SetCyclePhase(offset % TimeInterval.TicksPerSecond, offset / TimeInterval.TicksPerSecond);
            });
        }

        // Keep the remaining device-clock cycles when a one-shot changes its carrier ratio.
        internal void RetimeCountdown(ulong frequency, ulong previousDivider, ulong divider)
        {
            if(previousDivider == divider)
            {
                if(Frequency != frequency)
                {
                    SetFrequencyPreservingPhase(frequency);
                }
                return;
            }
            const ulong scale = TimeInterval.TicksPerSecond;
            // Clock entries use whole subcycle units. Keep the error from rounding up so
            // that another divider change does not convert an already rounded countdown.
            var (error, denominator) = countdownRounding;
            // Within an expiry callback, whole carrier cycles have not yet been applied to Value.
            var remaining = (BigInteger)Value * scale - CycleOffset;
            var numerator = (remaining * denominator - error) * divider;
            denominator *= previousDivider;
            var rounded = BigInteger.DivRem(numerator, denominator, out var remainder);
            if(!remainder.IsZero)
            {
                rounded++;
            }
            var cycles = (ulong)((rounded + scale - 1) / scale);
            SetFrequency(frequency);
            RestartPhase();
            SetNextInterval(cycles);
            SetCyclePhase((ulong)((BigInteger)cycles * scale - rounded));

            if(!remainder.IsZero)
            {
                error = denominator - remainder;
                var common = BigInteger.GreatestCommonDivisor(error, denominator);
                countdownRounding = (error / common, denominator / common);
            }
        }

        public void SetDivider(ulong value)
        {
            if(Divider != value)
            {
                Divider = value;
                ResetPhase();
                RememberDeadline();
            }
        }

        public void RestartPhase()
        {
            ResetPhase();
            clockSource.ExchangeClockEntryWith(expiry, entry =>
            {
                entry.ValueResiduum = Fraction.Zero;
                return entry;
            });
            RememberDeadline();
        }

        // Renode queues simultaneous expiries before dispatch. A callback for a timer
        // rearmed at this tick belongs to the previous run, even if the clock is gated.
        internal bool StartedThisTick => startedAt == clockSource.CurrentValue.Ticks;

        public void StartOneShot(ulong cycles)
        {
            if(completing)
            {
                startedAt = clockSource.CurrentValue.Ticks;
                suspendedPhase = PhaseAt(startedAt);
            }
            else
            {
                RestartPhase();
                startedAt = phaseTick;
            }
            SetNextInterval(cycles);
            Enabled = true;
        }

        internal void StartOneShot(ulong cycles, ulong initialOffset)
        {
            StartOneShot(cycles);
            SetCyclePhase(initialOffset % TimeInterval.TicksPerSecond, initialOffset / TimeInterval.TicksPerSecond);
        }

        internal void ResumeWithOffset(ulong offset)
        {
            clockSource.ExecuteInLock(() =>
            {
                var elapsed = CyclePhase + offset;
                SetCyclePhase(elapsed % TimeInterval.TicksPerSecond, elapsed / TimeInterval.TicksPerSecond);
                Enabled = true;
            });
        }

        internal void SetNextInterval(ulong cycles, ulong elapsedCycles = 0)
        {
            if(elapsedCycles != 0)
            {
                ReloadWithElapsedCycles(cycles, elapsedCycles);
                RememberDeadline();
            }
            else if(!completing)
            {
                Limit = cycles;
                return;
            }
            else
            {
                expiryInterval = cycles;
                clockSource.ExchangeClockEntryWith(expiry, reloadAtExpiry);
            }
            if(EmulationManager.Instance.CurrentEmulation.TryGetExecutionContext(out _, out var cpu))
            {
                (cpu as IControllableCPU)?.RequestReturn();
            }
        }

        // Renode reloads all due timers before calling any of their handlers. A register
        // access from an earlier handler must see the completed interval exactly once.
        internal void SynchronizeExpiry()
        {
            if(trackExpiry && !completing)
            {
                OnLimitReached();
            }
        }

        protected override void OnLimitReached()
        {
            if(trackExpiry && (!deadline.HasValue || !Enabled))
            {
                return;
            }
            // BaseClockSource resets the counter at the next whole nanosecond. A PLL ratio
            // represented by a carrier above 1 GHz can lose whole ticks as well as a fraction.
            var now = clockSource.CurrentValue.Ticks;
            var wholeCycles = 0UL;
            var phase = PhaseAt(now);
            if(deadline is { } armed)
            {
                var elapsed = (UInt128)(now - armed.Tick) * armed.Frequency + armed.Fraction;
                var required = (UInt128)armed.Remaining * TimeInterval.TicksPerSecond;
                // A reset or an earlier handler can rearm the counter before the queued callback.
                if(trackExpiry && elapsed < required)
                {
                    return;
                }
                if(elapsed >= required)
                {
                    var excess = elapsed - required;
                    wholeCycles = (ulong)(excess / TimeInterval.TicksPerSecond);
                    phase = (ulong)(excess % TimeInterval.TicksPerSecond);
                }
            }
            DispatchExpiry(phase, wholeCycles);
        }

        // A peripheral gated on its deadline can finish the pending operation on wake.
        // Rearming from that operation must carry the original sub-tick phase, not the time spent gated.
        internal void ResumeDeferredExpiry(ulong offset, Action complete)
        {
            phaseTick = clockSource.CurrentValue.Ticks;
            suspendedPhase = offset % TimeInterval.TicksPerSecond;
            DispatchExpiry(suspendedPhase, offset / TimeInterval.TicksPerSecond, complete);
        }

        private void DispatchExpiry(ulong phase, ulong wholeCycles, Action complete = null)
        {
            expiryPhase = phase;
            if(expiryPhase != 0)
            {
                clockSource.ExchangeClockEntryWith(expiry, restorePhaseAtExpiry);
            }
            expiryWholeCycles = wholeCycles;
            completing = true;
            discardExpiryCarry = false;
            try
            {
                if(complete == null)
                {
                    base.OnLimitReached();
                }
                else
                {
                    complete();
                }
            }
            finally
            {
                completing = false;
                if(wholeCycles != 0 && !discardExpiryCarry)
                {
                    // Apply the carry once to the interval selected by the expiry handler.
                    clockSource.ExchangeClockEntryWith(expiry, entry => CarryCycles(entry, wholeCycles));
                }
                RememberDeadline();
            }
        }

        private static ClockEntry CarryCycles(ClockEntry entry, ulong cycles)
        {
            // Renode dispatches each timer at most once per nanosecond. ME05 intervals
            // are longer than that even when their carrier is a scaled representation.
            if(cycles >= RemainingCycles(entry))
            {
                return entry;
            }
            return entry.With(value: entry.Direction == Direction.Ascending ? entry.Value + cycles : entry.Value - cycles);
        }

        private static ulong RemainingCycles(ClockEntry entry)
            => entry.Direction == Direction.Ascending ? entry.Period - entry.Value : entry.Value;

        // Record this when programming a periodic timer. Renode reloads its counter before
        // dispatching callbacks, so the live entry no longer identifies an expiry queued for this tick.
        internal ulong? GetExpiryTick()
        {
            var entry = clockSource.GetClockEntry(expiry);
            if(!entry.Enabled || !entry.Clocked)
            {
                return null;
            }
            var required = (UInt128)RemainingCycles(entry) * TimeInterval.TicksPerSecond;
            var offset = CycleOffset;
            var delay = required <= offset ? 0UL : (ulong)((required - offset - 1) / entry.Frequency + 1);
            return clockSource.CurrentValue.Ticks + delay;
        }

        private void RememberDeadline()
        {
            if(completing)
            {
                return;
            }
            if(!trackExpiry && Frequency / Divider <= TimeInterval.TicksPerSecond)
            {
                deadline = null;
                return;
            }
            clockSource.ExecuteInLock(CaptureDeadline);
        }

        private void CaptureDeadline()
        {
            var entry = clockSource.GetClockEntry(expiry);
            if(!entry.Enabled || !entry.Clocked)
            {
                deadline = null;
                return;
            }
            var fraction = (ulong)((UInt128)entry.ValueResiduum.Numerator * TimeInterval.TicksPerSecond
                / entry.ValueResiduum.Denominator);
            deadline = (clockSource.CurrentValue.Ticks, entry.Frequency, RemainingCycles(entry), fraction);
        }

        private ClockEntry RestorePhaseAtExpiry(ClockEntry entry)
        {
            entry.ValueResiduum = new Fraction(expiryPhase, TimeInterval.TicksPerSecond);
            return entry;
        }

        private ClockEntry ReloadAtExpiry(ClockEntry entry)
            => ReloadInterval(entry, expiryInterval, 0);

        private void ReloadWithElapsedCycles(ulong cycles, ulong elapsedCycles)
            => clockSource.ExchangeClockEntryWith(expiry, entry => ReloadInterval(entry, cycles, elapsedCycles));

        private ClockEntry ReloadInterval(ClockEntry entry, ulong cycles, ulong elapsedCycles)
        {
            return entry.With(period: cycles, value: AutoUpdate
                ? (entry.Direction == Direction.Ascending ? elapsedCycles : cycles - elapsedCycles)
                : (ulong?)null);
        }

        private void ResetPhase()
        {
            discardExpiryCarry = true;
            suspendedPhase = 0;
            phaseTick = clockSource.CurrentValue.Ticks;
            countdownRounding = (BigInteger.Zero, BigInteger.One);
        }

        private void SetCyclePhase(ulong phase, ulong elapsedCycles = 0)
        {
            discardExpiryCarry = true;
            phaseTick = clockSource.CurrentValue.Ticks;
            suspendedPhase = phase;
            clockSource.ExchangeClockEntryWith(expiry, entry =>
            {
                entry.ValueResiduum = new Fraction(phase, TimeInterval.TicksPerSecond);
                return elapsedCycles == 0 ? entry : CarryCycles(entry, elapsedCycles);
            });
            RememberDeadline();
        }

        private ulong PhaseAt(ulong now)
        {
            var elapsed = (now - phaseTick) % TimeInterval.TicksPerSecond;
            return (suspendedPhase + elapsed * (Frequency / Divider)) % TimeInterval.TicksPerSecond;
        }

        private readonly IClockSource clockSource;
        private readonly bool trackExpiry;
        private readonly Action expiry;
        private readonly Func<ClockEntry, ClockEntry> restorePhaseAtExpiry, reloadAtExpiry;
        // Expiry callbacks run under the clock source lock and consume these values synchronously.
        private ulong expiryPhase, expiryWholeCycles, expiryInterval;
        private ulong phaseTick, suspendedPhase;
        private ulong startedAt = ulong.MaxValue;
        private (BigInteger Error, BigInteger Denominator) countdownRounding = (BigInteger.Zero, BigInteger.One);
        private (ulong Tick, ulong Frequency, ulong Remaining, ulong Fraction)? deadline;
        private bool completing, discardExpiryCarry;
    }
}
