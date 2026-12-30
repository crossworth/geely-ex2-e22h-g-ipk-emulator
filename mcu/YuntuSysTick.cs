using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.IRQControllers;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Timers
{
    public sealed class YuntuSysTick : IGPIOReceiver, IDisposable
    {
        public YuntuSysTick(IMachine machine, NVIC nvic, YuntuSystemClock clock)
        {
            this.machine = machine;
            this.nvic = nvic;
            this.clock = clock;
            timer = new LimitTimer(machine.ClockSource, TimeInterval.TicksPerSecond, this, "SysTick deadline",
                workMode: WorkMode.OneShot, eventEnabled: true);
            timer.LimitReached += Expire;
            foreach(var register in Registers)
            {
                nvic.RegisterCollection.AddBeforeReadHook(register, ReadRegister);
                nvic.RegisterCollection.AddBeforeWriteHook(register, WriteRegister);
            }
            clock.ClockChanged += UpdateFrequency;
            Reset();
        }

        public void SynchronizeTimedAccesses() => YuntuCortexM.InstallTimedAccessHooks(machine, nvic, offset => offset switch
        {
            Control or Current => Access.ReadAndWrite,
            Reload => Access.Write,
            _ => 0,
        });

        public void Reset()
        {
            control = reload = periodStart = 0;
            remaining = 0;
            countFlag = false;
            timer.Reset();
            synchronizedAt = machine.ClockSource.CurrentValue.Ticks;
            rate = clock.CoreRate;
        }

        public void Dispose()
        {
            clock.ClockChanged -= UpdateFrequency;
            timer.LimitReached -= Expire;
            foreach(var register in Registers)
            {
                nvic.RegisterCollection.RemoveBeforeReadHook(register);
                nvic.RegisterCollection.RemoveBeforeWriteHook(register);
            }
        }

        public void OnGPIO(int number, bool value)
        {
            AdvanceCounter();
            switch(number)
            {
                case DeepSleepInput: deepSleep = value; break;
                case ProcessorStoppedInput: processorStopped = value; break;
                default: return;
            }
            ScheduleDeadline();
        }

        private uint? ReadRegister(long offset)
        {
            var guestAccess = SyncGuestTime(out _);
            AdvanceCounter();
            if(offset == Control)
            {
                var result = control | ProcessorClock | (countFlag ? CountFlag : 0);
                if(guestAccess)
                {
                    countFlag = false;
                }
                return result;
            }
            return offset == Reload ? reload : CurrentValue;
        }

        private uint? WriteRegister(long offset, uint value)
        {
            SyncGuestTime(out var timedCpu);
            AdvanceCounter();
            var wasRunning = Running;
            var previousRemaining = remaining;
            switch(offset)
            {
                case Control:
                    control = value & (Enable | TickInterrupt);
                    break;
                case Reload:
                    reload = value & ReloadMask;
                    if(CurrentValue == 0)
                    {
                        BeginPeriod(Phase);
                    }
                    break;
                case Current:
                    countFlag = false;
                    BeginPeriod(Phase);
                    break;
            }
            ScheduleDeadline();
            if(timedCpu != null && Running && (!wasRunning || remaining < previousRemaining))
            {
                // Let the new deadline bound execution after the entire guest instruction retires.
                timedCpu.RequestTranslationBlockRestart(quiet: true);
            }
            // Keep the NVIC's built-in counter and interrupt disabled.
            return 0;
        }

        // The first clock loads RELOAD while VAL is zero. Subsequent clocks count down to the next exception.
        private uint CurrentValue
        {
            get
            {
                var cycles = (uint)((remaining + CycleUnit - 1) / CycleUnit);
                return cycles == periodStart ? 0 : cycles;
            }
        }

        private UInt128 Phase => (CycleUnit - remaining % CycleUnit) % CycleUnit;

        private void BeginPeriod(UInt128 elapsed)
        {
            periodStart = reload == 0 ? 0 : reload + 1;
            var period = periodStart * CycleUnit;
            remaining = period == 0 ? 0 : period - elapsed % period;
        }

        private void Expire()
        {
            AdvanceCounter();
            ScheduleDeadline();
        }

        private void AdvanceCounter()
        {
            var now = machine.ClockSource.CurrentValue.Ticks;
            var elapsed = now - synchronizedAt;
            synchronizedAt = now;
            if(!Running || elapsed == 0)
            {
                return;
            }
            var passed = elapsed * rate;
            if(passed < remaining)
            {
                remaining -= passed;
                return;
            }
            // Keep the fraction of one source cycle elapsed before the deadline was observable.
            BeginPeriod(passed - remaining);
            countFlag = true;
            if((control & TickInterrupt) != 0)
            {
                nvic.SetPendingIRQ(SysTickException);
            }
        }

        private bool Running => (control & Enable) != 0 && remaining != 0 && rate != 0 && !processorStopped &&
            !(deepSleep && nvic.HaltSystickOnDeepSleep);

        private void ScheduleDeadline()
        {
            var running = Running;
            if(running)
            {
                timer.Value = (ulong)((remaining + rate - 1) / rate);
            }
            if(timer.Enabled != running)
            {
                timer.Enabled = running;
            }
        }

        private void UpdateFrequency()
        {
            var newRate = clock.CoreRate;
            if(rate == newRate)
            {
                return;
            }
            AdvanceCounter();
            rate = newRate;
            ScheduleDeadline();
        }

        private bool SyncGuestTime(out YuntuCortexM timedCpu)
        {
            timedCpu = null;
            // Debugger accesses can carry the CPU bus context without running on the CPU thread.
            if(!machine.GetSystemBus(nvic).TryGetCurrentCPU(out var cpu) || !cpu.OnPossessedThread)
            {
                return false;
            }
            if(cpu is YuntuCortexM yuntuCpu && yuntuCpu.TrySyncTimeBeforeTimedMMIO())
            {
                timedCpu = yuntuCpu;
            }
            else
            {
                cpu.SyncTime();
            }
            return true;
        }

        private readonly IMachine machine;
        private readonly NVIC nvic;
        private readonly YuntuSystemClock clock;
        private readonly LimitTimer timer;
        private UInt128 rate, remaining;
        private ulong synchronizedAt;
        private uint control, reload, periodStart;
        private bool countFlag, deepSleep, processorStopped;

        private static readonly long[] Registers = { Control, Reload, Current };
        private const long Control = 0x10, Reload = 0x14, Current = 0x18;
        private const uint Enable = 1, TickInterrupt = 2, ProcessorClock = 4, CountFlag = 1 << 16;
        private const uint ReloadMask = 0x00ffffff;
        private static readonly UInt128 CycleUnit = YuntuSystemClock.CoreCycleUnit;
        private const int DeepSleepInput = 0, ProcessorStoppedInput = 1, SysTickException = 15;
    }
}
