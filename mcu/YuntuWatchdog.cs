using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.Miscellaneous;

namespace Antmicro.Renode.Peripherals.Timers
{
    public sealed class YuntuWatchdog : IDoubleWordPeripheral, IKnownSize, IGPIOReceiver, IDisposable
    {
        public YuntuWatchdog(IMachine machine, YuntuSystemClock clock)
        {
            this.machine = machine;
            this.clock = clock;
            counter = new YuntuCycleTimer(machine.ClockSource, this, "watchdog", limit: ResetTimeout);
            counter.LimitReached += Expire;
            clock.ClockChanged += UpdateCounting;
            Reset();
        }

        public long Size => 0x1c;
        public GPIO IRQ { get; } = new GPIO();
        public GPIO ResetRequest { get; } = new GPIO();

        public void SynchronizeTimedAccesses()
        {
            if(machine["sysbus.cpu"] is YuntuCortexM { SupportsMMIOPrefixSync: true })
            {
                return;
            }
            var bus = machine.SystemBus;
            foreach(var point in machine.GetPeripheralRegistrationPoints(bus, this))
            {
                if(point is BusRangeRegistration region && region.Offset == 0)
                {
                    var address = region.Range.StartAddress;
                    bus.AddWatchpointHook(address + Service, SysbusAccessWidth.DoubleWord, Access.Write, YuntuCortexM.BeforeTimedAccess);
                    bus.AddWatchpointHook(address + Control, SysbusAccessWidth.DoubleWord, Access.Write, YuntuCortexM.BeforeTimedAccess);
                    bus.AddWatchpointHook(address + Timeout, SysbusAccessWidth.DoubleWord, Access.Write, YuntuCortexM.BeforeTimedAccess);
                    bus.AddWatchpointHook(address + Count, SysbusAccessWidth.DoubleWord, Access.ReadAndWrite, YuntuCortexM.BeforeTimedAccess);
                    bus.AddWatchpointHook(address + InterruptFlag, SysbusAccessWidth.DoubleWord, Access.ReadAndWrite, YuntuCortexM.BeforeTimedAccess);
                }
            }
        }

        public void Dispose() => clock.ClockChanged -= UpdateCounting;

        public void OnGPIO(int number, bool value)
        {
            if(number != DebugHaltInput || debugHalted == value)
            {
                return;
            }
            debugHalted = value;
            UpdateCounting();
        }

        public void Reset()
        {
            counter.Reset();
            control = ResetForInvalidAccess | DisableInDebug;
            lockBits = SoftLock;
            timeout = ResetTimeout;
            window = 0;
            lastReloadTick = null;
            firstKey = 0;
            refreshStartedOutsideWindow = false;
            timeoutInterrupt = false;
            secondPeriod = false;
            IRQ.Unset();
            ResetRequest.Unset();
        }

        public uint ReadDoubleWord(long offset)
        {
            if((offset is Count or InterruptFlag) && SyncNativeTime() == null)
            {
                SyncTime();
            }
            switch(offset)
            {
                case Service: return 0;
                case Control: return control;
                case Lock: return lockBits;
                case Timeout: return timeout;
                case Window: return window;
                case Count: return Enabled ? (uint)counter.Value : 0;
                case InterruptFlag: return timeoutInterrupt ? 1u : 0;
                default:
                    InvalidAccess();
                    return 0;
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            var timedAccess = offset is Service or Control or Timeout or InterruptFlag
                || (offset == Count && (control & ResetForInvalidAccess) != 0);
            var timedCpu = timedAccess ? SyncNativeTime() : null;
            if(timedCpu == null)
            {
                SyncTime();
            }
            if(offset != Service)
            {
                firstKey = 0;
            }
            switch(offset)
            {
                case Service:
                    WriteService((ushort)value);
                    break;
                case Control:
                    if(lockBits == 0)
                    {
                        WriteControl(value, timedCpu);
                    }
                    break;
                case Lock:
                    lockBits |= value & (HardLock | SoftLock);
                    break;
                case Timeout:
                    if(lockBits == 0)
                    {
                        timeout = value;
                    }
                    break;
                case Window:
                    if(lockBits == 0)
                    {
                        window = value;
                    }
                    break;
                case InterruptFlag:
                    if((value & 1) != 0)
                    {
                        timeoutInterrupt = false;
                        IRQ.Unset();
                    }
                    break;
                default:
                    InvalidAccess();
                    break;
            }
        }

        private bool Enabled => (control & Enable) != 0;
        private bool RefreshWindowClosed => (control & EnableWindow) != 0 && counter.Value >= window;

        private void WriteControl(uint value, YuntuCortexM timedCpu)
        {
            var wasEnabled = Enabled;
            var wasCounting = timedCpu != null && counter.Enabled;
            var previousSource = control & SelectSxosc;
            control = value & ControlMask;
            if(!Enabled || !wasEnabled)
            {
                secondPeriod = false;
            }
            if(!wasEnabled && Enabled)
            {
                Reload();
            }
            UpdateCounting();
            IRQ.Set(timeoutInterrupt && (control & InterruptBeforeReset) != 0);
            if(timedCpu != null && wasEnabled && counter.Enabled && (!wasCounting || previousSource != (control & SelectSxosc)))
            {
                // An already enabled watchdog can gain a new deadline without a reload.
                timedCpu.RequestTranslationBlockRestart(quiet: true);
            }
        }

        private void UpdateCounting()
        {
            var frequency = clock.SourceFrequency((control & SelectSxosc) != 0 ? SxoscSource : SircSource);
            if(frequency != 0 && counter.Frequency != frequency)
            {
                counter.SetFrequency(frequency);
            }
            counter.Enabled = Enabled && frequency != 0 && !ResetRequest.IsSet &&
                !(debugHalted && (control & DisableInDebug) != 0) &&
                // A WFI request can precede mode entry while the PCU waits for peripherals.
                !(clock.IsInLowPowerMode && (control & DisableInDeepSleep) != 0);
        }

        private void WriteService(ushort key)
        {
            var previous = firstKey;
            var startedOutsideWindow = refreshStartedOutsideWindow;
            firstKey = key == UnlockStart || key == RefreshStart ? key : (ushort)0;
            refreshStartedOutsideWindow = key == RefreshStart && Enabled && RefreshWindowClosed;
            if(previous == UnlockStart && key == UnlockEnd)
            {
                lockBits &= ~SoftLock;
            }
            else if(previous == RefreshStart && key == RefreshEnd && Enabled)
            {
                if(startedOutsideWindow || RefreshWindowClosed)
                {
                    AssertReset();
                    return;
                }
                secondPeriod = false;
                Reload();
            }
        }

        private void Expire()
        {
            // Another clock callback may request reset or service the watchdog before this queued expiry runs.
            if(!Enabled || ResetRequest.IsSet || lastReloadTick == machine.ClockSource.CurrentValue.Ticks)
            {
                return;
            }
            if((control & InterruptBeforeReset) == 0 || secondPeriod)
            {
                AssertReset();
                return;
            }
            secondPeriod = true;
            timeoutInterrupt = true;
            Reload(restartPhase: false);
            IRQ.Set();
        }

        private void Reload(bool restartPhase = true)
        {
            if(restartPhase)
            {
                lastReloadTick = machine.ClockSource.CurrentValue.Ticks;
                counter.RestartPhase();
            }
            counter.SetNextInterval(Math.Max(timeout, 1u));
            if(restartPhase && machine.GetSystemBus(this).TryGetCurrentCPU(out var cpu) && cpu is TranslationCPU translatingCPU)
            {
                translatingCPU.RequestTranslationBlockRestart(quiet: true);
            }
        }

        private void InvalidAccess()
        {
            if((control & ResetForInvalidAccess) != 0)
            {
                AssertReset();
            }
        }

        private void AssertReset()
        {
            counter.Enabled = false;
            ResetRequest.Set();
        }

        private void SyncTime()
        {
            if(machine.GetSystemBus(this).TryGetCurrentCPU(out var cpu))
            {
                cpu.SyncTime();
            }
        }

        private YuntuCortexM SyncNativeTime()
        {
            var bus = machine.GetSystemBus(this);
            return bus.TryGetTransactionInitiator(out var initiator)
                && initiator is YuntuCortexM { SupportsMMIOPrefixSync: true } cpu
                && cpu.TrySyncTimeBeforeTimedMMIO() ? cpu : null;
        }

        private readonly IMachine machine;
        private readonly YuntuSystemClock clock;
        private readonly YuntuCycleTimer counter;
        private ulong? lastReloadTick;
        private uint control, lockBits, timeout, window;
        private ushort firstKey;
        private bool refreshStartedOutsideWindow;
        private bool timeoutInterrupt, secondPeriod;
        private bool debugHalted;

        private const int DebugHaltInput = 0;
        private const int Service = 0x0;
        private const int Control = 0x4;
        private const int Lock = 0x8;
        private const int Timeout = 0xc;
        private const int Window = 0x10;
        private const int Count = 0x14;
        private const int InterruptFlag = 0x18;
        private const uint Enable = 1;
        private const uint DisableInDebug = 1 << 1;
        private const uint DisableInDeepSleep = 1 << 2;
        private const uint SelectSxosc = 1 << 3;
        private const uint InterruptBeforeReset = 1 << 4;
        private const uint EnableWindow = 1 << 5;
        private const uint ResetForInvalidAccess = 1 << 6;
        private const uint ControlMask = 0x7f;
        private const uint SoftLock = 1;
        private const uint HardLock = 1 << 1;
        private const uint ResetTimeout = 0x300;
        private const int SircSource = 2, SxoscSource = 4;
        private const ushort UnlockStart = 0xb631;
        private const ushort UnlockEnd = 0xc278;
        private const ushort RefreshStart = 0xa518;
        private const ushort RefreshEnd = 0xd826;
    }
}
