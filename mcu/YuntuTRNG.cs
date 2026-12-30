using System;
using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    public sealed class YuntuTRNG : IDoubleWordPeripheral, IKnownSize
    {
        public YuntuTRNG(IMachine machine, YuntuSystemClock systemClock, YuntuIPC clocks, int clockIndex, ulong frequency)
        {
            this.machine = machine;
            this.systemClock = systemClock;
            this.clocks = clocks;
            this.clockIndex = clockIndex;
            ringFrequency = frequency;
            timer = new LimitTimer(machine.ClockSource, TimeInterval.TicksPerSecond, this, "TRNG entropy",
                limit: 1, workMode: WorkMode.OneShot, eventEnabled: true, autoUpdate: true);
            timer.LimitReached += Generate;
            systemClock.ClockChanged += UpdateSystemClock;
            Reset();
        }

        public long Size => 0x60;
        public GPIO IRQ { get; } = new GPIO();
        internal event Action ClockOutputChanged;
        internal ulong ClockOutputFrequency => (control & ClockOutput) != 0 ? ringFrequency / 10 : 0;

        public void SynchronizeTimedAccesses() => YuntuCortexM.InstallTimedAccessHooks(machine, this, offset => offset switch
        {
            Control => Access.Write,
            EntropyLast => Access.Read,
            _ => 0
        });

        public void Reset()
        {
            timer.Reset();
            sampleUsesSystemClock = false;
            sampleWork = (0, 1);
            control = DefaultControl;
            seedControl = DefaultSeedControl;
            frequencyMin = 0x640;
            frequencyMax = 0x6400;
            monobitLimit = DefaultMonobitLimit;
            ClearResult();
            ClockOutputChanged?.Invoke();
        }

        public uint ReadDoubleWord(long offset)
        {
            if(!CanAccessRegisters())
            {
                return 0;
            }
            switch(offset)
            {
                case Control: return control;
                case Status: return status | (sampleWork.Remaining.Sign > 0 ? Busy : 0);
                case SeedControl: return seedControl;
                case FrequencyMin: return frequencyMin;
                case FrequencyMax: return frequencyMax;
                case FrequencyCount: return frequencyCount;
                case MonobitCount: return monobitCount;
            }
            var timedCpu = offset == EntropyLast ? SynchronizeGuestAccess() : null;
            if(offset < EntropyFirst || offset > EntropyLast || (offset & 3) != 0 ||
                (status & EntropyValid) == 0)
            {
                return 0;
            }
            var word = BinaryPrimitives.ReadUInt32LittleEndian(entropy.AsSpan((int)(offset - EntropyFirst), 4));
            if(offset == EntropyLast)
            {
                StartBlock(timedCpu);
            }
            return word;
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            if(!CanAccessRegisters())
            {
                return;
            }
            if(offset == Control)
            {
                WriteControl(value, SynchronizeGuestAccess());
                return;
            }
            if((control & Unlock) == 0)
            {
                return;
            }
            switch(offset)
            {
                case SeedControl: seedControl = value; break;
                case FrequencyMin: frequencyMin = value & FrequencyMask; break;
                case FrequencyMax: frequencyMax = value & FrequencyMask; break;
                case MonobitLimit: monobitLimit = value; break;
            }
        }

        private void WriteControl(uint value, YuntuCortexM timedCpu)
        {
            var previousControl = control;
            var wasEnabled = (previousControl & Enable) != 0;
            var unlocked = ((control | value) & Unlock) != 0;
            var reset = unlocked && (value & SoftwareReset) != 0;
            var protectedBits = unlocked ? value : control;
            if(reset)
            {
                protectedBits = DefaultControl;
                seedControl = (seedControl & 0xffff0000) | (DefaultSeedControl & 0xffff);
                monobitLimit = DefaultMonobitLimit;
                value &= ~ClockOutput;
            }
            control = (value & (InterruptMask | Unlock | ClockOutput | Enable)) |
                (protectedBits & ProtectedControl);
            if((control & Enable) == 0)
            {
                timer.Enabled = false;
                sampleWork = (0, 1);
                ClearResult();
            }
            else if(reset || !wasEnabled)
            {
                StartBlock(timedCpu);
            }
            UpdateInterrupt();
            if(((control ^ previousControl) & ClockOutput) != 0)
            {
                ClockOutputChanged?.Invoke();
            }
        }

        private void ClearResult()
        {
            Array.Clear(entropy, 0, entropy.Length);
            status = frequencyCount = monobitCount = 0;
            UpdateInterrupt();
        }

        private YuntuCortexM SynchronizeGuestAccess()
        {
            if(!machine.GetSystemBus(this).TryGetTransactionInitiator(out var initiator)
                || initiator is not ICPU { OnPossessedThread: true } cpu)
            {
                return null;
            }
            var guest = cpu as YuntuCortexM;
            if(guest == null || !guest.TrySyncTimeBeforeTimedMMIO())
            {
                cpu.SyncTime();
            }
            return guest;
        }

        private void StartBlock(YuntuCortexM timedCpu)
        {
            ClearResult();
            retries = (int)((control >> 24) & 0xf);
            sampleWork = (0, 1);
            StartAttempt();
            if(timer.Enabled)
            {
                // The new block can finish before later instructions in the current CPU slice.
                timedCpu?.RequestTranslationBlockRestart(quiet: true);
            }
        }

        private void StartAttempt()
        {
            sampleCount = (ushort)seedControl;
            sampleDelay = Math.Max(1u, seedControl >> 16);
            sampleUsesSystemClock = (control & ForceSystemClock) != 0;
            var ringDivider = 1u << (int)((control >> 2) & 3);
            (sampleFrequency, sampleClockDivider) = sampleUsesSystemClock ? systemClock.SystemClockRatio : (ringFrequency, ringDivider);
            sampleWork.Remaining += (BigInteger)Math.Max(1, (int)sampleCount) * sampleDelay
                * TimeInterval.TicksPerSecond * sampleWork.Divider;
            ScheduleAttempt(machine.ClockSource.CurrentValue.Ticks);
        }

        private void UpdateSystemClock()
        {
            var clock = systemClock.SystemClockRatio;
            if(!sampleUsesSystemClock || sampleWork.Remaining.Sign <= 0 || clock == (sampleFrequency, sampleClockDivider))
            {
                return;
            }
            var now = machine.ClockSource.CurrentValue.Ticks;
            var remaining = SampleWorkAt(now);
            if(remaining.Remaining.Sign <= 0)
            {
                // A clock event on the completion tick cannot change the window that just elapsed.
                return;
            }
            sampleWork = remaining;
            (sampleFrequency, sampleClockDivider) = clock;
            ScheduleAttempt(now);
        }

        private (BigInteger Remaining, BigInteger Divider) SampleWorkAt(ulong now)
        {
            var elapsed = (BigInteger)(now - sampleClockStart) * sampleFrequency;
            var remaining = sampleWork.Remaining * sampleClockDivider - elapsed * sampleWork.Divider;
            var denominator = sampleWork.Divider * sampleClockDivider;
            var common = BigInteger.GreatestCommonDivisor(remaining, denominator);
            return (remaining / common, denominator / common);
        }

        private void ScheduleAttempt(ulong now)
        {
            sampleClockStart = now;
            if(sampleFrequency == 0)
            {
                timer.Enabled = false;
                return;
            }

            // Retain exact sample cycles in units of 1 / TicksPerSecond. Only the deadline
            // is rounded to nanoseconds, so the timer's native Fraction never sees a large phase product.
            var work = sampleWork.Remaining * sampleClockDivider;
            var rate = sampleWork.Divider * sampleFrequency;
            timer.Limit = (ulong)((work + rate - 1) / rate);
            timer.Enabled = true;
        }

        private void Generate()
        {
            if(timer.Enabled || sampleWork.Remaining.Sign <= 0)
            {
                return;
            }
            var now = machine.ClockSource.CurrentValue.Ticks;
            sampleWork = SampleWorkAt(now);
            if(sampleWork.Remaining.Sign > 0)
            {
                ScheduleAttempt(now);
                return;
            }
            // The ring oscillator is virtual. The sample window is the nominal frequency count.
            frequencyCount = sampleDelay;
            status = FrequencyValid;
            if(frequencyCount < frequencyMin || frequencyCount > frequencyMax)
            {
                status |= FrequencyError;
            }
            else
            {
                var samples = new byte[(sampleCount + 7) / 8];
                RandomNumberGenerator.Fill(samples);
                if(PassesHealthChecks(samples))
                {
                    SHA256.HashData(samples, entropy);
                    status |= EntropyValid;
                }
                else if(retries > 0)
                {
                    retries--;
                    StartAttempt();
                    return;
                }
                else
                {
                    status |= HardwareError;
                }
            }
            sampleWork = (0, 1);
            UpdateInterrupt();
        }

        private bool PassesHealthChecks(byte[] samples)
        {
            var ones = 0;
            var run = 0;
            var last = -1;
            var longest = 0;
            for(var i = 0; i < sampleCount; i++)
            {
                var bit = (samples[i / 8] >> (i & 7)) & 1;
                run = bit == last ? run + 1 : 1;
                last = bit;
                ones += bit;
                longest = Math.Max(longest, run);
            }
            var maximum = (int)(monobitLimit & 0xffff);
            var minimum = maximum - (int)(monobitLimit >> 16);
            var runLimit = (control >> 16) & 0xff;
            monobitCount = (ushort)(maximum - ones);
            return sampleCount >= 256 && ones > minimum && ones < maximum && longest <= runLimit;
        }

        private void UpdateInterrupt() => IRQ.Set((status & control & InterruptMask) != 0);

        private bool CanAccessRegisters()
        {
            if(clocks.SlowBusFrequency(clockIndex) != 0)
            {
                return true;
            }
            clocks.CheckGuestBusClockAccess(this, clockIndex);
            return false;
        }

        private const int Control = 0x00, Status = 0x04, SeedControl = 0x08, FrequencyMin = 0x0c;
        private const int FrequencyMax = 0x10, FrequencyCount = 0x14, MonobitLimit = 0x18, MonobitCount = 0x1c;
        private const int EntropyFirst = 0x40, EntropyLast = 0x5c;
        private const uint DefaultControl = 0x01220020, DefaultSeedControl = 0x0c8009c4, DefaultMonobitLimit = 0x010c0568;
        private const uint SoftwareReset = 1, Enable = 2, ClockOutput = 1 << 4, Unlock = 1 << 5, ForceSystemClock = 1 << 7;
        private const uint Busy = 1 << 5, FrequencyValid = 1 << 1;
        private const uint HardwareError = 1 << 8, EntropyValid = 1 << 9, FrequencyError = 1 << 10;
        private const uint ProtectedControl = 0x0fff008c, FrequencyMask = 0x3fffff;
        private const uint InterruptMask = HardwareError | EntropyValid | FrequencyError;
        private readonly IMachine machine;
        private readonly YuntuSystemClock systemClock;
        private readonly YuntuIPC clocks;
        private readonly int clockIndex;
        private readonly ulong ringFrequency;
        private readonly LimitTimer timer;
        private readonly byte[] entropy = new byte[32];
        private (BigInteger Remaining, BigInteger Divider) sampleWork;
        private ulong sampleClockStart, sampleFrequency;
        private uint control, seedControl, frequencyMin, frequencyMax, monobitLimit;
        private uint status, frequencyCount, monobitCount, sampleDelay, sampleClockDivider;
        private ushort sampleCount;
        private bool sampleUsesSystemClock;
        private int retries;
    }
}
