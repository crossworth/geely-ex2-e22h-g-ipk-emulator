using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    public sealed class YuntuResetController : IDoubleWordPeripheral, IKnownSize, IGPIOReceiver, IDisposable
    {
        public YuntuResetController(IMachine machine, ICPU cpu, YuntuSystemClock clock)
        {
            this.machine = machine;
            this.cpu = cpu;
            this.clock = clock;
            filter = new LimitTimer(machine.ClockSource, 1, this, "RESET_b filter", limit: 1,
                workMode: WorkMode.OneShot, eventEnabled: true);
            filter.LimitReached += QualifyFilteredPin;
            clock.ClockChanged += OnClockChanged;
            machine.MachineReset += OnMachineReset;
            Reset();
        }

        public long Size => 8;
        public bool WasPowerOnReset => (lastReason & ResetReason.PowerOn) != 0;
        public bool WasPowerDownWake => lastReason == ResetReason.PowerDownWake;
        public bool WasInternalReset => !WasPowerOnReset && !WasPinReset;
        internal bool WasPinReset => (lastReason & ResetReason.Pin) != 0;
        internal bool IsSoftwareResetInProgress { get; private set; }
        internal bool PowerLossPending => (nextReason & (ResetReason.PowerOn | ResetReason.LowVoltage)) != 0;
        // Asserted means the RCU is driving RESET_b low.
        public GPIO ResetPinPullLow { get; } = new GPIO();
        public event Action ResetPinReleased;

        // An STMIA starting at RSSR must retry before acknowledging the reset flags.
        public void SynchronizePinFilterWrites() => YuntuCortexM.InstallTimedAccessHooks(machine, this, _ => Access.Write);

        public void ConnectResetPad(YuntuGPIO port, YuntuPinControl mux)
        {
            if(resetPort != null)
            {
                throw new InvalidOperationException("The RESET_b pad is already connected");
            }
            resetPort = port;
            resetMux = mux;
            resetPort.ExternalInputObserved += OnResetPadInput;
            resetMux.OutputFunctionChanged += UpdateResetPadInput;
            resetMux.SynchronizePadWrite(ResetPad);
            UpdateResetPadInput(ResetPad);
        }

        public void Reset()
        {
            DriveResetPin((pinFilter & ResetPinOutputEnable) != 0);
            lastReason = nextReason == ResetReason.None ? ResetReason.PowerOn : nextReason;
            // RSSR holds unacknowledged causes across warm resets. Only the current
            // event determines which power domains retain state.
            if((lastReason & (ResetReason.PowerOn | ResetReason.LowVoltage)) != 0)
            {
                status = (uint)ResetReason.PowerOn; // POR and LVD share bit 0.
            }
            status |= (uint)(lastReason & ~(ResetReason.PowerDownWake | ResetReason.LowVoltage));
            // A direct machine reset does not release external sources or undo a drop below POR.
            nextReason = resetHolds == ResetReason.None ? ResetReason.None
                : lastReason & (ResetReason.Pin | ResetReason.LowVoltage | ResetReason.PowerOn);
            resetGeneration++;
            pinFilter = ResetPinDefaults;
            filter.Reset();
        }

        public void Dispose()
        {
            clock.ClockChanged -= OnClockChanged;
            machine.MachineReset -= OnMachineReset;
            if(resetPort != null && resetMux != null)
            {
                resetPort.ExternalInputObserved -= OnResetPadInput;
                resetMux.OutputFunctionChanged -= UpdateResetPadInput;
            }
        }

        public uint ReadDoubleWord(long offset)
        {
            switch(offset)
            {
                case Status: return status;
                case PinFilter: return pinFilter;
                default: return 0;
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            switch(offset)
            {
                case Status: status &= ~value; break;
                case PinFilter:
                    value &= 0x0003ff03;
                    var filterInputs = FilterInputs | (FilterUsesLowPowerEnable ? FilterInDeepSleep : 0);
                    if(((pinFilter ^ value) & filterInputs) != 0)
                    {
                        var bus = machine.GetSystemBus(this);
                        var timedCpu = bus.TryGetTransactionInitiator(out var initiator)
                            && initiator is YuntuCortexM guest && guest.TrySyncTimeBeforeTimedMMIO() ? guest : null;
                        if(timedCpu == null && bus.TryGetCurrentCPU(out var currentCpu))
                        {
                            currentCpu.SyncTime();
                        }
                        var wasQualifiedHigh = qualifiedPinHigh;
                        pinFilter = value;
                        EvaluatePin();
                        if(filter.Enabled || qualifiedPinHigh != wasQualifiedHigh)
                        {
                            timedCpu?.RequestTranslationBlockRestart(quiet: true);
                        }
                    }
                    else
                    {
                        pinFilter = value;
                    }
                    break;
            }
        }

        public void OnGPIO(int number, bool value)
        {
            if(heldInReset || !value)
            {
                return;
            }
            else if(number == 0)
            {
                RequestReset(ResetReason.Software);
            }
            else if(number == 1)
            {
                RequestReset(ResetReason.Watchdog);
            }
            else if(number == 2)
            {
                RequestReset(ResetReason.Lockup);
            }
            else if(number == 4)
            {
                RequestReset(ResetReason.ClockMonitor);
            }
        }

        public void SetResetPin(bool high)
        {
            machine.ClockSource.ExecuteInLock(() => SetPinSource(ref rawPinHigh, high));
        }

        private void OnResetPadInput(int pin, bool high, bool isTransition) => UpdateResetPadInput(pin);

        private void UpdateResetPadInput(int pin)
        {
            if(pin != ResetPad) return;
            machine.ClockSource.ExecuteInLock(() =>
            {
                var high = !resetMux.IsSelected(pin, ResetFunction)
                    || !resetPort.HasExternalLevel(pin) || resetPort.IsExternalHigh(pin);
                SetPinSource(ref resetPadHigh, high);
            });
        }

        private void SetPinSource(ref bool sourceHigh, bool high)
        {
            var wasHigh = InputHigh;
            sourceHigh = high;
            if(InputHigh != wasHigh)
            {
                EvaluatePin();
            }
        }

        private bool PinInputEnabled => (pinFilter & ResetPinInputEnable) != 0;
        private bool InputHigh => (rawPinHigh && resetPadHigh) || !PinInputEnabled;
        private bool FilterUsesLowPowerEnable => clock.PowerMode is YuntuPowerMode.DeepSleep or YuntuPowerMode.Standby;
        private ulong FilterFrequency => (pinFilter & FilterEnable) != 0 && PinInputEnabled &&
            (!FilterUsesLowPowerEnable || (pinFilter & FilterInDeepSleep) != 0)
            ? clock.SourceFrequency(Sirc) : 0;

        private void EvaluatePin()
        {
            filter.Reset();
            if(InputHigh == qualifiedPinHigh)
            {
                return;
            }
            var frequency = FilterFrequency;
            if(frequency == 0)
            {
                QualifyPin();
                return;
            }
            // Treat FLTVAL as a terminal count, starting at zero.
            filter.Limit = ((pinFilter & FilterCounterMask) >> 8) + 1;
            filter.Frequency = frequency;
            filter.ResetValue();
            filter.Enabled = true;
        }

        private void OnClockChanged()
        {
            if(filter.Enabled && FilterFrequency == 0)
            {
                filter.Enabled = false;
                QualifyPin();
            }
        }

        private void QualifyFilteredPin()
        {
            // A filter write can rearm the one-shot while its previous expiry is queued.
            if(!filter.Enabled)
            {
                QualifyPin();
            }
        }

        private void QualifyPin()
        {
            var high = InputHigh;
            if(qualifiedPinHigh != high)
            {
                qualifiedPinHigh = high;
                SetResetHold(ResetReason.Pin, !high);
            }
        }

        internal void SetSupplyReset(bool asserted, bool powerOn)
        {
            // A deeper drop can turn a pending LVD reset into a cold start.
            if(powerOn) nextReason |= ResetReason.PowerOn;
            SetResetHold(ResetReason.LowVoltage, asserted);
        }

        private void SetResetHold(ResetReason source, bool asserted)
        {
            var previous = resetHolds;
            resetHolds = asserted ? resetHolds | source : resetHolds & ~source;
            if(previous == resetHolds) return;
            // Latch even a pulse released before the next synchronization point.
            if(asserted) nextReason |= source;
            if(previous == ResetReason.None || resetHolds == ResetReason.None) SynchronizeReset();
        }

        private void ApplyReset()
        {
            if(resetHolds != ResetReason.None)
            {
                heldInReset = true;
                // A core already in PowerDown is stopped at WFI. Keep its Renode time sink registered.
                if(cpu.Clocked && !clock.IsPowerDown)
                {
                    resumeCpuClock = true;
                    cpu.Clocked = false;
                }
                return;
            }
            if(heldInReset)
            {
                // Restore the clock before resetting so Renode restarts the core with a runnable time sink.
                // This runs in the synchronized phase before another CPU time grant.
                heldInReset = false;
                if(resumeCpuClock)
                {
                    resumeCpuClock = false;
                    cpu.Clocked = true;
                }
            }
            var releasePin = (nextReason & ResetReason.Pin) != 0;
            ResetMachine();
            if(releasePin) ResetPinReleased?.Invoke();
        }

        private void OnMachineReset(IMachine _)
        {
            DriveResetPin(false);
            EvaluatePin();
            if(resetHolds != ResetReason.None) SynchronizeReset();
        }

        private void DriveResetPin(bool pullLow)
        {
            if(ResetPinPullLow.IsSet == pullLow) return;
            resetPort?.SetPeripheralDrive(1u << ResetPad, ResetFunction, pullLow ? false : (bool?)null);
            ResetPinPullLow.Set(pullLow);
        }

        public void RequestPowerDownWake()
        {
            if(!heldInReset && nextReason == ResetReason.None)
            {
                RequestReset(ResetReason.PowerDownWake);
            }
        }

        public void RequestHighVoltageReset() => RequestReset(ResetReason.HighVoltage);

        // Inject a qualified power-on event while the emulated machine is running.
        public void RequestPowerOnReset()
            => machine.ClockSource.ExecuteInLock(() => RequestReset(ResetReason.PowerOn));

        public void ReportLowPowerAcknowledgeTimeout()
            => machine.ClockSource.ExecuteInLock(() => RequestReset(ResetReason.LowPowerAcknowledge));

        public void RequestDebugReset() => RequestReset(ResetReason.Debug);

        internal void RequestLowVoltageReset() => RequestReset(ResetReason.LowVoltage);

        private void RequestReset(ResetReason reason)
        {
            var alreadyPending = nextReason != ResetReason.None;
            nextReason |= reason;
            if(!alreadyPending) SynchronizeReset();
        }

        private void SynchronizeReset()
        {
            var generation = resetGeneration;
            machine.LocalTimeSource.ExecuteInNearestSyncedState(_ =>
            {
                if(resetGeneration == generation)
                {
                    ApplyReset();
                }
            });
        }

        private void ResetMachine()
        {
            var powerOn = (nextReason & ResetReason.PowerOn) != 0;
            if(powerOn || (nextReason & ResetReason.LowVoltage) != 0)
            {
                // Model loss of SRAM power deterministically, including the PowerDown retention banks.
                machine.SystemBus.WriteBytes(EmptySram, SramBase);
            }
            if(!powerOn)
            {
                clock.PrepareWarmReset(causedByClockMonitor: (nextReason & ResetReason.ClockMonitor) != 0);
            }
            // Keep the cause visible to peripheral Reset() calls even after RCU.Reset() consumes it.
            IsSoftwareResetInProgress = nextReason == ResetReason.Software;
            try
            {
                // Assert the package output before resetting its pin multiplexer.
                DriveResetPin((pinFilter & ResetPinOutputEnable) != 0);
                machine.Reset();
            }
            finally
            {
                IsSoftwareResetInProgress = false;
            }
        }

        private const int Status = 0;
        private const int PinFilter = 4;
        private const int Sirc = 2;
        private const int ResetPad = 5;
        private const uint ResetFunction = 7;
        private const uint ResetPinInputEnable = 1 << 17;
        private const uint ResetPinOutputEnable = 1 << 16;
        private const uint FilterEnable = 1;
        private const uint FilterInDeepSleep = 1 << 1;
        private const uint FilterCounterMask = 0xff00;
        private const uint FilterInputs = ResetPinInputEnable | FilterEnable | FilterCounterMask;
        private const uint ResetPinDefaults = 0x0002ff00;
        private const uint SramBase = 0x1fff0000;
        private static readonly byte[] EmptySram = new byte[128 * 1024];
        private readonly IMachine machine;
        private readonly ICPU cpu;
        private readonly YuntuSystemClock clock;
        private YuntuGPIO resetPort;
        private YuntuPinControl resetMux;
        private readonly LimitTimer filter;
        private ResetReason lastReason;
        private ResetReason nextReason;
        private ResetReason resetHolds;
        private uint status, pinFilter, resetGeneration;
        private bool rawPinHigh = true;
        private bool resetPadHigh = true;
        private bool qualifiedPinHigh = true;
        private bool heldInReset;
        private bool resumeCpuClock;

        [Flags]
        private enum ResetReason : uint
        {
            None = 0,
            PowerOn = 1,
            Pin = 1 << 1,
            Software = 1 << 8,
            Debug = 1 << 9,
            Lockup = 1 << 16,
            ClockMonitor = 1 << 17,
            Watchdog = 1 << 18,
            LowPowerAcknowledge = 1 << 19,
            HighVoltage = 1 << 20,
            // Keep LVD separate from cold POR in the retention domain.
            LowVoltage = 1u << 30,
            // Wake resets the core without adding a flag to RSSR.
            PowerDownWake = 1u << 31,
        }
    }
}
