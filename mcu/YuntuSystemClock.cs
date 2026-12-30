using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.IRQControllers;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;
using Antmicro.Renode.Utilities;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    public sealed class YuntuSystemClock : IDoubleWordPeripheral, IKnownSize
    {
        public YuntuSystemClock(IMachine machine, ulong crystalFrequency, NVIC nvic, ulong bypassClockFrequency = 0,
            uint fxoscStartupMicroseconds = 500)
        {
            this.machine = machine;
            this.crystalFrequency = crystalFrequency;
            fxoscBypassClockFrequency = bypassClockFrequency;
            fxoscStartupTicks = TimeInterval.FromMicroseconds(fxoscStartupMicroseconds).Ticks;
            this.nvic = nvic;
            pllLockTimer = new YuntuCycleTimer(machine.ClockSource, this, "PLL lock", limit: PllLockInputCycles,
                workMode: WorkMode.OneShot);
            pllLockTimer.LimitReached += LockPll;
            fircStartupTimer = new YuntuCycleTimer(machine.ClockSource, this, "FIRC startup", limit: FircStartupCycles,
                workMode: WorkMode.OneShot);
            fircStartupTimer.LimitReached += StartFircClock;
            sircStartupTimer = new YuntuCycleTimer(machine.ClockSource, this, "SIRC startup", limit: SircStartupCycles,
                workMode: WorkMode.OneShot);
            sircStartupTimer.LimitReached += StartSircClock;
            fxoscStartupTimer = new YuntuCycleTimer(machine.ClockSource, this, "FXOSC startup", limit: 1,
                workMode: WorkMode.OneShot);
            fxoscStartupTimer.LimitReached += StartFxoscClock;
            sxoscStartupTimer = new YuntuCycleTimer(machine.ClockSource, this, "SXOSC startup", limit: SxoscStartupSeconds,
                workMode: WorkMode.OneShot);
            sxoscStartupTimer.LimitReached += StartSxoscClock;
            for(var channel = 0; channel < monitors.Length; channel++)
            {
                var channelIndex = channel;
                var monitor = new LimitTimer(machine.ClockSource, SircHz, this, $"CMU{channel}", limit: ReferenceCycles,
                    workMode: WorkMode.OneShot, eventEnabled: true);
                monitor.LimitReached += () => CompleteClockMonitorWindow(channelIndex);
                monitors[channel] = monitor;
            }
            Reset();
        }

        public long Size => 0x68;
        public GPIO ClockMonitorIRQ { get; } = new GPIO();
        public GPIO ClockMonitorReset { get; } = new GPIO();
        public event Action ClockChanged;
        public event Action ClockOutputChanged;

        public void SynchronizeClockWrites()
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
                    for(var offset = 0; offset < Size; offset += 4)
                    {
                        if(IsTimedWrite(offset))
                        {
                            bus.AddWatchpointHook(region.Range.StartAddress + (uint)offset, SysbusAccessWidth.DoubleWord,
                                Access.Write, YuntuCortexM.BeforeTimedAccess);
                        }
                    }
                }
            }
        }
        public bool IsPowerDown => powerMode == YuntuPowerMode.PowerDown;
        internal YuntuPowerMode PowerMode => powerMode;
        internal bool IsDeepSleep => powerMode == YuntuPowerMode.DeepSleep;
        internal bool IsInLowPowerMode => powerMode != YuntuPowerMode.Active;
        public ulong CoreClockFrequency => SystemFrequency / Divider(16);
        internal ulong CoreBusFrequency => powerMode == YuntuPowerMode.Active ? CoreClockFrequency : 0;
        internal (ulong Frequency, uint Divider) CoreClock
        {
            get
            {
                var (frequency, divider) = SystemClockRatio;
                return (frequency, divider * Divider(16));
            }
        }
        internal (ulong Frequency, uint Divider) CoreBusClock
        {
            get
            {
                var (frequency, divider) = CoreClock;
                return (powerMode == YuntuPowerMode.Active ? frequency : 0, divider);
            }
        }
        // The PLL predivider and CORE divider each range from 1 to 16, with a fixed PLL /2.
        // Using lcm(1..16) twice keeps the same phase unit across every clock switch.
        internal const ulong CoreDividerScale = 2UL * 720720 * 720720;
        internal static readonly UInt128 CoreCycleUnit = (UInt128)CoreDividerScale * TimeInterval.TicksPerSecond;
        internal UInt128 CoreBusRate => powerMode == YuntuPowerMode.Active ? CoreRate : 0;
        internal UInt128 CoreRate
        {
            get
            {
                var (frequency, divider) = CoreClock;
                return (UInt128)frequency * (CoreDividerScale / divider);
            }
        }

        internal static UInt128 AdvanceCoreCycles(ulong ticks, UInt128 rate, ref UInt128 phase)
        {
            var (cycles, remainder) = UInt128.DivRem(ticks * rate + phase, CoreCycleUnit);
            phase = remainder;
            return cycles;
        }

        internal static ulong TicksUntilCoreCycles(ulong cycles, UInt128 rate, UInt128 phase)
            => (ulong)((cycles * CoreCycleUnit - phase + rate - 1) / rate);

        public ulong FastBusFrequency => CoreBusFrequency / Divider(8);
        internal (ulong Frequency, uint Divider) FastBusClock
        {
            get
            {
                var (frequency, divider) = CoreBusClock;
                return (frequency, divider * Divider(8));
            }
        }
        public ulong SlowBusFrequency
        {
            get
            {
                var (frequency, divider) = SlowBusClock;
                return frequency / divider;
            }
        }
        internal (ulong Frequency, uint Divider) SlowBusClock
        {
            get
            {
                var (frequency, divider) = SystemClockRatio;
                return (powerMode == YuntuPowerMode.Active ? frequency : 0, divider * SlowBusDivider);
            }
        }
        internal int ClockOutputSource => (int)(registers[Output / 4] & 7);
        public (ulong Frequency, ulong Divider) ClockOutput
        {
            get
            {
                var config = registers[Output / 4];
                var source = ClockOutputSource;
                // The SVD specifies bypass for 0 and 1 and only supports even divisors.
                var outputDivider = Math.Max(1u, (config >> 8) & 0xfe);
                if(source == 7)
                {
                    // Combine the hardware dividers before converting the output period to virtual time.
                    var (frequency, divider) = SystemClockRatio;
                    return DivideClockOutput(powerMode == YuntuPowerMode.Active ? frequency : 0,
                        divider, outputDivider * Divider(16));
                }
                if(source == 5 && pllLocked)
                {
                    var (frequency, divider) = PllClockRatio;
                    return DivideClockOutput(frequency, divider, outputDivider);
                }
                return (SourceFrequency(source), outputDivider);
            }
        }

        private static (ulong Frequency, ulong Divider) DivideClockOutput(ulong frequency, uint sourceDivider, uint outputDivider)
        {
            var divider = (ulong)sourceDivider * outputDivider;
            if(sourceDivider == 1 || frequency == 0)
            {
                return (frequency, divider);
            }
            // Retain the period with the smallest source rate so rounding an edge loses fewer source cycles.
            var ratio = new Fraction(frequency, divider);
            return (ratio.Numerator, ratio.Denominator);
        }

        public void Reset()
        {
            var monitorStatus = retainClockMonitorStatusOnReset ? registers[CmuStatus / 4] : 0;
            // A powered crystal continues operating across a warm reset, including a startup already in progress.
            var retainSxosc = retainSxoscEnableOnReset && (registers[Sxosc / 4] & ActiveEnable) != 0;
            // The ME0 SDK skips all SXOSC_CTRL setup, including the low-power enables, if EN is already set.
            var sxoscConfig = retainSxosc ? registers[Sxosc / 4] : 0;
            if(!retainSxosc)
            {
                sxoscStartupTimer.Reset();
                sxoscCrystalReady = false;
            }
            retainClockMonitorStatusOnReset = false;
            retainSxoscEnableOnReset = false;
            Array.Clear(registers, 0, registers.Length);
            registers[CmuStatus / 4] = monitorStatus;
            registers[Dividers / 4] = 0x00010001;
            registers[Sirc / 4] = 0xf;
            registers[Fxosc / 4] = 0x1810;
            registers[Sxosc / 4] = sxoscConfig;
            pllLockTimer.Reset();
            pllLocked = false;
            fircStartupTimer.Reset();
            fircReady = powerMode == YuntuPowerMode.Active;
            fxoscStartupTimer.Reset();
            fxoscReady = false;
            sircStartupTimer.Reset();
            sircReady = true;
            activeSystemSource = FircSource;
            for(var channel = 0; channel < monitors.Length; channel++)
            {
                registers[CompareHigh(channel)] = 0xffff;
                monitors[channel].Reset();
                monitorFlagOffsets[channel] = NoClockMonitorFault;
            }
            Array.Clear(monitorReferences, 0, monitorReferences.Length);
            ClockMonitorIRQ.Unset();
            ApplyClockChange();
        }

        public uint ReadDoubleWord(long offset)
        {
            switch(offset)
            {
                case Status:
                    if(pllLockTimer.Enabled || fircStartupTimer.Enabled || fxoscStartupTimer.Enabled || sxoscStartupTimer.Enabled)
                    {
                        SyncTime();
                    }
                    return ReadyStatus;
                case DividerStatus: return registers[Dividers / 4];
                case CmuStatus:
                    SyncTime();
                    return registers[CmuStatus / 4];
                default: return registers[offset / 4];
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            switch(offset)
            {
                case Status:
                case DividerStatus:
                case 0x24:
                case 0x28:
                case 0x30:
                case 0x34:
                case 0x38:
                case 0x3c:
                    return;
                case SystemSource: value &= 3; break;
                case Dividers: value &= 0x000f0f0f; break;
                case Firc: value &= ActiveEnable | DeepSleepEnable; break;
                // Bit 0 has a documented reset value of one but no named field.
                case Sirc: value &= 0x0000000f; break;
                case Fxosc: value &= 0x00007f13; break;
                case Sxosc: value &= SxoscGain | SxoscCrystalMode | PowerDownEnable | SxoscDeepSleepEnable
                    | SxoscStandbyEnable | ActiveEnable; break;
                case Pll: value &= PllConfigurationMask | ActiveEnable | DeepSleepEnable; break;
                case Output: value &= 0x0000ff07; break;
                case CmuControl: value &= 0x00070f0f; break;
                case CmuStatus: break;
                default:
                    if(offset >= CmuCompare)
                    {
                        value &= 0xffff;
                    }
                    break;
            }
            var timedWrite = IsTimedWrite(offset);
            var bus = machine.GetSystemBus(this);
            var timedCpu = timedWrite && bus.TryGetTransactionInitiator(out var initiator)
                && initiator is YuntuCortexM cpu && cpu.TrySyncTimeBeforeTimedMMIO() ? cpu : null;
            if(offset != CmuStatus && registers[offset / 4] == value)
            {
                return;
            }
            if(timedWrite && timedCpu == null)
            {
                SyncTime();
            }
            if(offset == CmuStatus)
            {
                registers[CmuStatus / 4] &= ~value;
                if(registers[CmuStatus / 4] == 0)
                {
                    ClockMonitorIRQ.Unset();
                }
                UpdateClockMonitors();
                timedCpu?.RequestTranslationBlockRestart(quiet: true);
                return;
            }
            if(offset == Fxosc && ((registers[Fxosc / 4] ^ value) & FxoscCrystalMode) != 0)
            {
                fxoscStartupTimer.Enabled = false;
                fxoscReady = false;
            }
            registers[offset / 4] = value;
            if(offset <= Pll)
            {
                UpdateSystemClocks();
            }
            else if(offset == Output)
            {
                ClockOutputChanged?.Invoke();
            }
            else if(offset >= CmuControl)
            {
                UpdateClockMonitors();
            }
            // Clock consumers can introduce an earlier deadline after the store.
            timedCpu?.RequestTranslationBlockRestart(quiet: true);
        }

        internal void SetPowerMode(YuntuPowerMode mode)
        {
            if(powerMode != mode)
            {
                powerMode = mode;
                UpdateSystemClocks();
            }
        }

        internal void PrepareWarmReset(bool causedByClockMonitor)
        {
            // SXOSC enable is in the POR reset domain. CMUSTS records the event that caused a CMU reset.
            retainSxoscEnableOnReset = true;
            retainClockMonitorStatusOnReset = causedByClockMonitor;
        }

        // Supply a loss event that has already passed the hardware detector's qualification.
        public void ReportClockLoss(int channel) => ReportQualifiedClockLoss(channel, ClockLossFlagOffset);
        public void ReportReferenceClockLoss(int channel) => ReportQualifiedClockLoss(channel, ReferenceLossFlagOffset);

        public void SetFxoscBypassClockFrequency(ulong frequency)
        {
            machine.ClockSource.ExecuteInLock(() =>
            {
                if(fxoscBypassClockFrequency == frequency)
                {
                    return;
                }
                fxoscBypassClockFrequency = frequency;
                if(!FxoscUsesCrystal)
                {
                    UpdateSystemClocks();
                }
            });
        }

        public void SetSxoscBypassClockFrequency(ulong frequency)
        {
            machine.ClockSource.ExecuteInLock(() =>
            {
                if(sxoscBypassClockFrequency == frequency)
                {
                    return;
                }
                sxoscBypassClockFrequency = frequency;
                if(SxoscEnabled && !SxoscUsesCrystal)
                {
                    ApplyClockChange();
                }
            });
        }

        public ulong SourceFrequency(int source)
        {
            switch(source)
            {
                case 1: return fircReady ? FircHz : 0;
                case 2: return sircReady ? SircHz : 0;
                case 3: return fxoscReady ? FxoscInputFrequency : 0;
                case 4: return SxoscFrequency;
                case 5: return pllLocked ? PllFrequency : 0;
                default: return 0;
            }
        }

        internal (ulong Frequency, uint Divider) SourceClockRatio(int source)
        {
            if(source != 5)
            {
                return (SourceFrequency(source), 1);
            }
            var (frequency, divider) = PllClockRatio;
            return (pllLocked ? frequency : 0, divider);
        }

        private void ApplyClockChange()
        {
            var frequency = CoreClockFrequency;
            if(nvic.Frequency != frequency)
            {
                nvic.Frequency = frequency;
            }
            UpdateClockMonitors();
            ClockChanged?.Invoke();
        }

        private void SyncTime()
        {
            if(machine.GetSystemBus(this).TryGetCurrentCPU(out var cpu))
            {
                cpu.SyncTime();
            }
        }

        private static bool IsTimedWrite(long offset) => offset == SystemSource || offset == Dividers
            || (offset >= Firc && offset <= Pll) || offset == Output || offset >= CmuControl;

        private void UpdateClockMonitors()
        {
            var control = registers[CmuControl / 4];
            for(var channel = 0; channel < monitors.Length; channel++)
            {
                var monitor = monitors[channel];
                var enabled = (control & (1u << channel)) != 0;
                var resetEnabled = (control & (1u << (8 + channel))) != 0;
                var referenceSource = (control & (1u << (16 + channel))) != 0 ? 3 : 2;
                var frequency = SourceFrequency(referenceSource);
                var previousReference = monitorReferences[channel];
                if(!enabled || previousReference.Source != referenceSource)
                {
                    monitorReferences[channel] = default;
                    previousReference = default;
                }
                int? flagOffset = null;
                if(enabled && frequency != 0)
                {
                    monitorReferences[channel] = (referenceSource, frequency);
                    flagOffset = GetClockMonitorFlagOffset(channel, frequency);
                }
                else if(enabled && powerMode == YuntuPowerMode.Active && previousReference.Frequency != 0)
                {
                    // Use a window at the last observed rate. The reference-loss timeout is undocumented.
                    frequency = previousReference.Frequency;
                    flagOffset = ReferenceLossFlagOffset;
                }
                if(!flagOffset.HasValue || (!resetEnabled &&
                    (registers[CmuStatus / 4] & (1u << (flagOffset.Value + channel))) != 0))
                {
                    monitorFlagOffsets[channel] = NoClockMonitorFault;
                    monitor.Enabled = false;
                    continue;
                }
                if(monitor.Enabled && monitor.Frequency == frequency && monitorFlagOffsets[channel] == flagOffset.Value)
                {
                    continue;
                }
                monitor.Reset();
                monitor.Frequency = frequency;
                monitorFlagOffsets[channel] = flagOffset.Value;
                monitor.Enabled = true;
            }
        }

        private void CompleteClockMonitorWindow(int channel)
        {
            var flagOffset = monitorFlagOffsets[channel];
            if(flagOffset != NoClockMonitorFault && !monitors[channel].Enabled)
            {
                monitorFlagOffsets[channel] = NoClockMonitorFault;
                SignalClockMonitorFault(channel, flagOffset);
            }
        }

        private int? GetClockMonitorFlagOffset(int channel, ulong reference)
        {
            var (measured, divider) = channel switch
            {
                0 => SlowBusClock,
                1 => (SourceFrequency(1), 1u),
                2 => (pllLocked ? PllClockNumerator : 0, PllClockDivider),
                _ => (SourceFrequency(3), 1u)
            };
            if(measured == 0)
            {
                // A full reference window without a monitored edge qualifies loss of clock.
                return ClockLossFlagOffset;
            }
            // The vendor SDK computes the thresholds in measured cycles per 128 reference cycles.
            // Keep the PLL and bus dividers in the denominator so a shared oscillator cancels exactly.
            var cycles = measured * ReferenceCycles / (reference * divider);
            return cycles < registers[CompareHigh(channel) + 1] || cycles > registers[CompareHigh(channel)]
                ? 0
                : (int?)null;
        }

        private void ReportQualifiedClockLoss(int channel, int flagOffset)
        {
            if((uint)channel >= (uint)monitors.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(channel));
            }
            machine.ClockSource.ExecuteInLock(() => SignalClockMonitorFault(channel, flagOffset));
        }

        private void SignalClockMonitorFault(int channel, int flagOffset)
        {
            var control = registers[CmuControl / 4];
            if((control & (1u << channel)) == 0)
            {
                return;
            }
            registers[CmuStatus / 4] |= 1u << (flagOffset + channel);
            ClockMonitorIRQ.Set();
            if((control & (1u << (8 + channel))) != 0)
            {
                ClockMonitorReset.Set();
                ClockMonitorReset.Unset();
            }
        }

        private static int CompareHigh(int channel) => CmuCompare / 4 + channel * 2;

        private bool FxoscUsesCrystal => (registers[Fxosc / 4] & FxoscCrystalMode) != 0;

        private bool FxoscEnabled => powerMode switch
        {
            YuntuPowerMode.Active => activeSystemSource == FxoscSource || registers[SystemSource / 4] == FxoscSource
                || (registers[Fxosc / 4] & ActiveEnable) != 0 || (PllEnabled && !PllUsesFirc),
            YuntuPowerMode.DeepSleep => (registers[Fxosc / 4] & DeepSleepEnable) != 0,
            _ => false
        };

        private ulong FxoscInputFrequency
        {
            get
            {
                if(!FxoscUsesCrystal)
                {
                    return fxoscBypassClockFrequency;
                }
                // The ME0 startup gain table specifies zero transconductance at GMSEL=0.
                return (registers[Fxosc / 4] & FxoscGainMask) != 0 ? crystalFrequency : 0;
            }
        }

        private void UpdateFxoscStartup()
        {
            if(!FxoscEnabled || FxoscInputFrequency == 0)
            {
                fxoscStartupTimer.Enabled = false;
                fxoscReady = false;
            }
            else if(!FxoscUsesCrystal || fxoscStartupTicks == 0)
            {
                fxoscStartupTimer.Enabled = false;
                fxoscReady = true;
            }
            else if(!fxoscReady && !fxoscStartupTimer.Enabled)
            {
                fxoscStartupTimer.SetFrequency(TimeInterval.TicksPerSecond);
                fxoscStartupTimer.StartOneShot(fxoscStartupTicks);
            }
        }

        private void StartFxoscClock()
        {
            fxoscReady = true;
            UpdateSystemClocks();
        }

        private bool PllUsesFirc => (registers[Pll / 4] & PllFircReference) != 0;
        private ulong PllReferenceFrequency => PllUsesFirc ? FircHz : FxoscInputFrequency;

        private bool PllEnabled => powerMode switch
        {
            YuntuPowerMode.Active => registers[SystemSource / 4] == PllSource || activeSystemSource == PllSource
                || (registers[Pll / 4] & ActiveEnable) != 0,
            YuntuPowerMode.DeepSleep => (registers[Pll / 4] & DeepSleepEnable) != 0 &&
                (registers[(PllUsesFirc ? Firc : Fxosc) / 4] & DeepSleepEnable) != 0,
            _ => false
        };

        private void UpdatePllLock()
        {
            var referenceFrequency = PllReferenceFrequency;
            if(!PllEnabled || referenceFrequency == 0 || (PllUsesFirc ? !fircReady : !fxoscReady))
            {
                pllLockTimer.Enabled = false;
                pllLocked = false;
                return;
            }
            var configuration = registers[Pll / 4] & PllConfigurationMask;
            if(configuration == pllLockConfiguration && pllLockTimer.Frequency == referenceFrequency &&
                (pllLocked || pllLockTimer.Enabled))
            {
                return;
            }
            pllLocked = false;
            pllLockConfiguration = configuration;
            pllLockTimer.Enabled = false;
            pllLockTimer.SetFrequency(referenceFrequency);
            // Count at the original reference rate so a fractional predivider never rounds the frequency.
            pllLockTimer.StartOneShot(PllLockInputCycles * PllReferenceDivider);
        }

        private void LockPll()
        {
            // A reference change can rearm the one-shot while its previous expiry is queued.
            if(pllLockTimer.Enabled)
            {
                return;
            }
            pllLocked = true;
            UpdateSystemClocks();
        }

        private void UpdateSystemClocks()
        {
            UpdateSxoscStartup();
            UpdateSircStartup();
            UpdateFircStartup();
            UpdateFxoscStartup();
            var previousSource = activeSystemSource;
            UpdatePllLock();
            UpdateSystemSource();
            if(previousSource != activeSystemSource)
            {
                UpdateFircStartup();
                UpdateFxoscStartup();
                if(previousSource == PllSource)
                {
                    UpdatePllLock();
                }
            }
            ApplyClockChange();
        }

        private bool IsSystemSourceReady(uint source)
            => source switch
            {
                FircSource => fircReady,
                PllSource => pllLocked,
                FxoscSource => fxoscReady,
                _ => sircReady
            };

        private void UpdateSystemSource()
        {
            var requested = registers[SystemSource / 4];
            if(IsSystemSourceReady(requested))
            {
                activeSystemSource = requested;
            }
            else if(powerMode == YuntuPowerMode.Active &&
                ((activeSystemSource == PllSource && !pllLocked) || (activeSystemSource == FxoscSource && !fxoscReady)))
            {
                activeSystemSource = FircSource;
            }
        }

        private uint ReadyStatus => activeSystemSource | (pllLocked ? PllLocked : 0) | (fircReady ? FircReady : 0)
            | (fxoscReady ? FxoscReady : 0) | (SxoscFrequency != 0 ? SxoscReady : 0);

        private void UpdateFircStartup()
        {
            if(powerMode == YuntuPowerMode.Active && activeSystemSource == FircSource)
            {
                // The existing PCU wake and PLL fallback paths resume with a running system clock.
                fircStartupTimer.Enabled = false;
                fircReady = true;
                return;
            }

            var enabled = powerMode switch
            {
                YuntuPowerMode.Active => registers[SystemSource / 4] == FircSource ||
                    (registers[Firc / 4] & ActiveEnable) != 0 || (PllEnabled && PllUsesFirc),
                YuntuPowerMode.DeepSleep => (registers[Firc / 4] & DeepSleepEnable) != 0,
                _ => false
            };
            if(!enabled)
            {
                fircStartupTimer.Enabled = false;
                fircReady = false;
            }
            else if(!fircReady && !fircStartupTimer.Enabled)
            {
                fircStartupTimer.SetFrequency(FircHz);
                fircStartupTimer.StartOneShot(FircStartupCycles);
            }
        }

        private void StartFircClock()
        {
            fircReady = true;
            UpdateSystemClocks();
        }

        private void UpdateSircStartup()
        {
            var retain = powerMode switch
            {
                YuntuPowerMode.DeepSleep => DeepSleepEnable,
                YuntuPowerMode.Standby => SircStandbyEnable,
                YuntuPowerMode.PowerDown => PowerDownEnable,
                _ => 0u
            };
            if(retain == 0 || (registers[Sirc / 4] & retain) == 0)
            {
                // The PCU enters Active after the always-on SIRC is available.
                sircStartupTimer.Enabled = false;
                sircReady = retain == 0;
            }
            else if(!sircReady && !sircStartupTimer.Enabled)
            {
                sircStartupTimer.SetFrequency(SircHz);
                sircStartupTimer.StartOneShot(SircStartupCycles);
            }
        }

        private void StartSircClock()
        {
            sircReady = true;
            UpdateSystemClocks();
        }

        private void UpdateSxoscStartup()
        {
            if(!SxoscEnabled || !SxoscUsesCrystal)
            {
                sxoscStartupTimer.Enabled = false;
                sxoscCrystalReady = false;
            }
            else if(!sxoscCrystalReady && !sxoscStartupTimer.Enabled)
            {
                sxoscStartupTimer.StartOneShot(SxoscStartupSeconds);
            }
        }

        private void StartSxoscClock()
        {
            sxoscCrystalReady = true;
            ApplyClockChange();
        }

        private ulong SxoscFrequency
        {
            get
            {
                if(!SxoscEnabled)
                {
                    return 0;
                }
                if(!SxoscUsesCrystal)
                {
                    return sxoscBypassClockFrequency;
                }
                return sxoscCrystalReady ? SxoscHz : 0;
            }
        }

        private bool SxoscUsesCrystal => (registers[Sxosc / 4] & SxoscCrystalMode) != 0;

        private bool SxoscEnabled
        {
            get
            {
                var retain = powerMode switch
                {
                    YuntuPowerMode.DeepSleep => SxoscDeepSleepEnable,
                    YuntuPowerMode.Standby => SxoscStandbyEnable,
                    YuntuPowerMode.PowerDown => PowerDownEnable,
                    _ => 0u
                };
                var required = ActiveEnable | retain;
                return (registers[Sxosc / 4] & required) == required;
            }
        }

        internal ulong SystemFrequency
        {
            get
            {
                switch(activeSystemSource)
                {
                    case FircSource: return FircHz;
                    case PllSource: return PllFrequency;
                    case FxoscSource: return FxoscInputFrequency;
                    default: return SircHz;
                }
            }
        }

        // A source can remain selected while its oscillator is stopped in low power.
        internal (ulong Frequency, uint Divider) SystemClockRatio
            => !IsSystemSourceReady(activeSystemSource) ? (0UL, 1u)
                : activeSystemSource == PllSource ? PllClockRatio : (SystemFrequency, 1u);

        private (ulong Frequency, uint Divider) PllClockRatio
        {
            get
            {
                var ratio = new Fraction(PllClockNumerator, PllClockDivider);
                return (ratio.Numerator, (uint)ratio.Denominator);
            }
        }

        private ulong PllFrequency => PllClockNumerator / PllClockDivider;
        private ulong PllClockNumerator => PllReferenceFrequency * (((registers[Pll / 4] >> 16) & 0x3f) + 1);
        private uint PllClockDivider => 2 * PllReferenceDivider;
        private uint PllReferenceDivider => ((registers[Pll / 4] >> 8) & 0xf) + 1;
        private uint SlowBusDivider => Divider(16) * Divider(8) * Divider(0);
        private uint Divider(int shift) => ((registers[Dividers / 4] >> shift) & 0xf) + 1;

        private const int SystemSource = 0, Dividers = 4, Status = 8, DividerStatus = 0xc;
        private const int Firc = 0x10, Sirc = 0x14, Fxosc = 0x18, Sxosc = 0x1c, Pll = 0x20;
        private const int Output = 0x2c;
        private const int CmuControl = 0x40, CmuStatus = 0x44, CmuCompare = 0x48;
        private const uint FircSource = 0, PllSource = 1, FxoscSource = 2;
        private const uint PllFircReference = 1 << 4, PllConfigurationMask = 0x003f0f10;
        private const ulong PllLockInputCycles = 5120;
        private const ulong FircStartupCycles = 288; // ME0 datasheet startup bound of 3 µs at 96 MHz.
        private const ulong SircStartupCycles = 120; // ME0 datasheet startup bound of 10 µs at 12 MHz.
        private const ulong SxoscStartupSeconds = 1; // 32.768 kHz crystal startup bound in the ME0 datasheet.
        private const ulong ReferenceCycles = 128;
        private const int NoClockMonitorFault = -1, ReferenceLossFlagOffset = 8, ClockLossFlagOffset = 16;
        private const uint FircReady = 1 << 2, FxoscReady = 1 << 3, SxoscReady = 1 << 4, PllLocked = 1 << 5;
        private const uint ActiveEnable = 1, DeepSleepEnable = 1 << 1;
        private const uint SircStandbyEnable = 1 << 2, SxoscStandbyEnable = 1 << 1, SxoscDeepSleepEnable = 1 << 2;
        private const uint PowerDownEnable = 1 << 3;
        private const uint FxoscCrystalMode = 1 << 4, FxoscGainMask = 0xf << 8;
        private const uint SxoscCrystalMode = 1 << 4, SxoscGain = 1 << 8;
        private const ulong FircHz = 96000000, SircHz = 12000000, SxoscHz = 32768;
        private readonly IMachine machine;
        private readonly ulong crystalFrequency;
        private readonly ulong fxoscStartupTicks;
        private readonly NVIC nvic;
        private readonly uint[] registers = new uint[0x68 / 4];
        private readonly LimitTimer[] monitors = new LimitTimer[4];
        private readonly int[] monitorFlagOffsets = new int[4];
        private readonly (int Source, ulong Frequency)[] monitorReferences = new (int, ulong)[4];
        private readonly YuntuCycleTimer pllLockTimer;
        private readonly YuntuCycleTimer fircStartupTimer;
        private readonly YuntuCycleTimer sircStartupTimer;
        private readonly YuntuCycleTimer fxoscStartupTimer;
        private readonly YuntuCycleTimer sxoscStartupTimer;
        private ulong fxoscBypassClockFrequency, sxoscBypassClockFrequency;
        private uint activeSystemSource, pllLockConfiguration;
        private YuntuPowerMode powerMode;
        private bool pllLocked, fircReady, sircReady, fxoscReady;
        private bool sxoscCrystalReady;
        private bool retainClockMonitorStatusOnReset;
        private bool retainSxoscEnableOnReset;
    }

    internal enum YuntuPowerMode
    {
        Active,
        DeepSleep,
        Standby,
        PowerDown
    }
}
