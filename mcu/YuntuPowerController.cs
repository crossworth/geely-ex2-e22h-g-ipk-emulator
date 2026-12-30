using System;
using System.Collections.Generic;
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.IRQControllers;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    public sealed class YuntuPowerController : IDoubleWordPeripheral, IKnownSize, IGPIOReceiver, IDisposable
    {
        public YuntuPowerController(IMachine machine, YuntuNVIC nvic, YuntuResetController resetController,
            YuntuSystemClock clock)
        {
            this.machine = machine;
            this.nvic = nvic;
            this.resetController = resetController;
            this.clock = clock;
            acknowledgeTimeout = new LimitTimer(machine.ClockSource, TimeInterval.TicksPerSecond, this, "PCU low-power acknowledgement",
                limit: 1, workMode: WorkMode.OneShot, eventEnabled: true, autoUpdate: true);
            acknowledgeTimeout.LimitReached += OnAcknowledgeTimeout;
            supplyTimer = new LimitTimer(machine.ClockSource, TimeInterval.TicksPerSecond, this, "VDD detector",
                limit: 1, workMode: WorkMode.OneShot, eventEnabled: true, autoUpdate: true);
            supplyTimer.LimitReached += UpdateSupply;
            machine.MachineReset += OnMachineReset;
        }

        public long Size => 0x10;
        public GPIO PowerDown { get; } = new GPIO();
        public GPIO IRQ { get; } = new GPIO();
        public bool IsPowerDown => clock.IsPowerDown;
        public uint LowPowerAcknowledgeTimeoutMicroseconds { get; set; }
        public const uint MaximumVDDMillivolts = 5500;
        public uint VDDMillivolts => (uint)SupplyAt(machine.ClockSource.CurrentValue.Ticks);

        public void SetVDDMillivolts(uint millivolts) => SetSupply(millivolts, 0);

        public void RampVDDMillivolts(uint millivolts, uint durationMicroseconds)
        {
            if(durationMicroseconds == 0) throw new ArgumentOutOfRangeException(nameof(durationMicroseconds));
            SetSupply(millivolts, durationMicroseconds);
        }

        public void SetResetThresholdsMillivolts(uint por, uint lvd)
        {
            if(por is < 1300 or > 2100) throw new ArgumentOutOfRangeException(nameof(por));
            if(lvd is < 2700 or > 2900) throw new ArgumentOutOfRangeException(nameof(lvd));
            machine.ClockSource.ExecuteInLock(() =>
            {
                porMillivolts = por;
                lvdMillivolts = lvd;
                UpdateSupply();
            });
        }

        internal bool LowPowerRequested => requestedMode != YuntuPowerMode.Active;
        internal YuntuPowerMode RequestedMode => requestedMode;
        internal event Action LowPowerRequestChanged;

        // Include STS so an STMIA reaching INTE retries before its first word in either window.
        public void SynchronizeInterruptWrites() => YuntuCortexM.InstallTimedAccessHooks(machine, this,
            offset => offset <= InterruptEnable ? Access.Write : 0);

        internal void RegisterLowPowerParticipant(Func<bool> acknowledged) => lowPowerParticipants.Add(acknowledged);

        internal void UnregisterLowPowerParticipant(Func<bool> acknowledged) => lowPowerParticipants.Remove(acknowledged);

        internal void RecheckLowPower()
        {
            if(!WaitingForLowPower)
            {
                return;
            }
            foreach(var acknowledged in lowPowerParticipants)
            {
                if(!acknowledged())
                {
                    return;
                }
            }
            // TLib may not have delivered the WFI exit callback yet. Use its wake condition,
            // which ignores PRIMASK, before committing the requested mode.
            if(nvic.MaskedInterruptPresent)
            {
                return;
            }
            ApplyPowerMode();
        }

        public void Reset()
        {
            acknowledgeTimeout.Reset();
            acknowledgeTimeoutArmed = false;
            control = interruptEnable = 0;
            stickyStatus &= ~HighVoltageDetectors;
            IRQ.Unset();
            UpdatePowerMode(inDeepSleep: false);
        }

        public void Dispose()
        {
            supplyTimer.LimitReached -= UpdateSupply;
            acknowledgeTimeout.LimitReached -= OnAcknowledgeTimeout;
            machine.MachineReset -= OnMachineReset;
        }

        public uint ReadDoubleWord(long offset)
        {
            switch(offset)
            {
                case StickyStatus: return stickyStatus;
                case Status: return StatusDefaults | detectorLevels;
                case InterruptEnable: return interruptEnable;
                case Control: return control;
                default: return 0;
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            if(offset is StickyStatus or InterruptEnable)
            {
                YuntuCortexM.SyncTimedAccess(machine.GetSystemBus(this));
            }
            switch(offset)
            {
                case StickyStatus:
                    stickyStatus &= ~value;
                    UpdateInterrupt();
                    break;
                case InterruptEnable:
                    interruptEnable = value & HighVoltageDetectors;
                    UpdateInterrupt();
                    break;
                case Control:
                    control = value & (HighVoltageResetEnable | FastRecovery | Standby | ReducedPerformance);
                    UpdatePowerMode(nvic.InDeepSleep.IsSet);
                    break;
            }
        }

        public void OnGPIO(int number, bool value)
        {
            // Inputs 1–3 are qualified overvoltage levels. Inputs 4–5 report
            // qualified Go/NoGo events in the full-performance clock supply domains.
            // Input 6 reports a qualified LVD reset event.
            uint detector;
            switch(number)
            {
                case 0:
                    UpdatePowerMode(value);
                    return;
                case 1: detector = HighVoltageVdd11; break;
                case 2: detector = HighVoltageVdd25; break;
                case 3: detector = HighVoltageVdd; break;
                case 4:
                case 5:
                    if(value && clock.PowerMode is YuntuPowerMode.Active or YuntuPowerMode.DeepSleep)
                    {
                        stickyStatus |= number == 4 ? GoNoGoVdd11 : GoNoGoVdd25;
                    }
                    return;
                case 6:
                    if(value)
                    {
                        resetController.RequestLowVoltageReset();
                    }
                    return;
                default: return;
            }
            if(!value)
            {
                detectorLevels &= ~detector;
                return;
            }
            if((detectorLevels & detector) != 0)
            {
                return;
            }
            detectorLevels |= detector;
            stickyStatus |= detector;
            UpdateInterrupt();
            if((control & HighVoltageResetEnable) != 0)
            {
                resetController.RequestHighVoltageReset();
            }
        }

        public void OnWakeRequest()
        {
            if(IsPowerDown)
            {
                // The power controller resets the core even when the WKU IRQ is masked in the NVIC.
                resetController.RequestPowerDownWake();
            }
        }

        private void SetSupply(uint millivolts, uint durationMicroseconds)
        {
            if(millivolts > MaximumVDDMillivolts) throw new ArgumentOutOfRangeException(nameof(millivolts));
            machine.ClockSource.ExecuteInLock(() =>
            {
                var now = machine.ClockSource.CurrentValue.Ticks;
                rampStartMillivolts = SupplyAt(now);
                rampStart = now;
                rampDuration = TimeInterval.FromMicroseconds(durationMicroseconds).Ticks;
                targetMillivolts = millivolts;
                UpdateSupply();
            });
        }

        private decimal SupplyAt(ulong now)
        {
            var elapsed = now - rampStart;
            if(elapsed >= rampDuration) return targetMillivolts;
            return rampStartMillivolts + (targetMillivolts - rampStartMillivolts) * elapsed / rampDuration;
        }

        private void UpdateSupply()
        {
            var now = machine.ClockSource.CurrentValue.Ticks;
            var voltage = SupplyAt(now);
            var recovery = lvdMillivolts + LVDHysteresisMillivolts;
            if(voltage <= lvdMillivolts)
            {
                startupDeadline = null;
                coldStart |= voltage <= porMillivolts;
                resetController.SetSupplyReset(true, coldStart);
            }
            else if(coldStart && voltage >= recovery)
            {
                // ME0x 6.2.7 gives typical T_POR at 96 MHz. Use LVD recovery as its time origin.
                startupDeadline ??= now + TimeInterval.FromMicroseconds(PowerOnMicroseconds).Ticks;
            }
            if((!coldStart && voltage >= recovery) || now >= startupDeadline)
            {
                startupDeadline = null;
                coldStart = false;
                resetController.SetSupplyReset(false, false);
            }

            // The external waveform continues across MCU resets. Wake only at a detector edge or T_POR.
            var next = startupDeadline;
            if(voltage > lvdMillivolts && targetMillivolts <= lvdMillivolts) ScheduleCrossing(lvdMillivolts);
            else if(voltage > porMillivolts && targetMillivolts <= porMillivolts) ScheduleCrossing(porMillivolts);
            else if(voltage < recovery && targetMillivolts >= recovery) ScheduleCrossing(recovery);

            supplyTimer.Enabled = false;
            if(next is ulong deadline)
            {
                supplyTimer.Limit = deadline - now;
                supplyTimer.ResetValue();
                supplyTimer.Enabled = true;
            }

            void ScheduleCrossing(uint threshold)
            {
                var span = Math.Abs(targetMillivolts - rampStartMillivolts);
                var distance = Math.Abs(threshold - rampStartMillivolts);
                var offset = (ulong)decimal.Ceiling(distance * rampDuration / span);
                // The detector is still on the near side. Recheck no earlier than the next tick.
                var crossing = Math.Max(now + 1, rampStart + Math.Min(offset, rampDuration));
                if(!next.HasValue || crossing < next.Value) next = crossing;
            }
        }

        private void UpdatePowerMode(bool inDeepSleep)
        {
            var mode = YuntuPowerMode.Active;
            if(inDeepSleep)
            {
                mode = (control & (ReducedPerformance | Standby)) switch
                {
                    ReducedPerformance => YuntuPowerMode.PowerDown,
                    ReducedPerformance | Standby => YuntuPowerMode.Standby,
                    _ => YuntuPowerMode.DeepSleep
                };
            }
            var previousMode = requestedMode;
            var timeout = LowPowerAcknowledgeTimeoutMicroseconds;
            if(mode != previousMode && mode != YuntuPowerMode.Active && timeout != 0
                && machine.GetSystemBus(this).TryGetCurrentCPU(out var cpu))
            {
                cpu.SyncTime();
            }
            requestedMode = mode;
            if(mode != previousMode)
            {
                CancelAcknowledgeTimeout();
                if(WaitingForLowPower && timeout != 0)
                {
                    acknowledgeTimeout.Limit = TimeInterval.FromMicroseconds(timeout).Ticks;
                    acknowledgeTimeoutArmed = true;
                    acknowledgeTimeout.Enabled = true;
                }
            }
            if(!LowPowerRequested)
            {
                ApplyPowerMode();
            }
            if(mode != previousMode)
            {
                LowPowerRequestChanged?.Invoke();
            }
            RecheckLowPower();
        }

        private void ApplyPowerMode()
        {
            CancelAcknowledgeTimeout();
            var powerDown = requestedMode == YuntuPowerMode.PowerDown;
            if(powerDown && !IsPowerDown)
            {
                // Only the two central 16 KiB banks keep power, regardless of the wake source.
                machine.SystemBus.WriteBytes(EmptySramBank, 0x1fff0000);
                machine.SystemBus.WriteBytes(EmptySramBank, 0x20004000);
            }
            // External IRQs can reach the core in DeepSleep and Standby. PowerDown wakes through reset.
            nvic.InPowerDown = powerDown;
            clock.SetPowerMode(requestedMode);
            PowerDown.Set(IsPowerDown);
        }

        private bool WaitingForLowPower => LowPowerRequested && clock.PowerMode != requestedMode;

        private void CancelAcknowledgeTimeout()
        {
            acknowledgeTimeoutArmed = false;
            if(acknowledgeTimeout.Enabled)
            {
                acknowledgeTimeout.Enabled = false;
            }
        }

        private void OnAcknowledgeTimeout()
        {
            // A request arriving on the expiry tick can cancel this deadline or arm a later one.
            if(!acknowledgeTimeoutArmed || acknowledgeTimeout.Enabled)
            {
                return;
            }
            acknowledgeTimeoutArmed = false;
            RecheckLowPower();
            if(WaitingForLowPower && !nvic.MaskedInterruptPresent)
            {
                resetController.ReportLowPowerAcknowledgeTimeout();
            }
        }

        private void UpdateInterrupt() => IRQ.Set((stickyStatus & interruptEnable) != 0);

        private void OnMachineReset(IMachine _)
        {
            if(resetController.WasPowerOnReset)
            {
                stickyStatus = PowerOnFlag;
            }
        }

        private readonly IMachine machine;
        private readonly YuntuNVIC nvic;
        private readonly YuntuResetController resetController;
        private readonly YuntuSystemClock clock;
        private readonly LimitTimer acknowledgeTimeout;
        private bool acknowledgeTimeoutArmed;
        private readonly List<Func<bool>> lowPowerParticipants = new List<Func<bool>>();
        private YuntuPowerMode requestedMode;
        private uint control, interruptEnable, detectorLevels;
        private uint stickyStatus = PowerOnFlag;

        private readonly LimitTimer supplyTimer;
        private decimal rampStartMillivolts;
        private uint targetMillivolts = 5000;
        private ulong rampStart, rampDuration;
        private bool coldStart;
        private ulong? startupDeadline;
        private const uint PowerOnMicroseconds = 350;

        // ME0x data sheet 6.2.6 gives typical POR and hysteresis, but only bounds for LVD.
        private uint porMillivolts = 1700;
        private uint lvdMillivolts = 2800;
        private const uint LVDHysteresisMillivolts = 20;

        private const int StickyStatus = 0x0;
        private const int Status = 0x4;
        private const int InterruptEnable = 0x8;
        private const int Control = 0xc;
        private const uint StatusDefaults = 0x03000000;
        private const uint ReducedPerformance = 1;
        private const uint Standby = 1 << 1;
        private const uint FastRecovery = 1 << 8;
        private const uint HighVoltageResetEnable = 1 << 15;
        private const uint HighVoltageVdd11 = 1 << 19;
        private const uint HighVoltageVdd25 = 1 << 11;
        private const uint HighVoltageVdd = 1 << 3;
        private const uint HighVoltageDetectors = HighVoltageVdd11 | HighVoltageVdd25 | HighVoltageVdd;
        private const uint GoNoGoVdd11 = 1 << 23;
        private const uint GoNoGoVdd25 = 1 << 15;
        private const uint PowerOnFlag = 1u << 31;
        private static readonly byte[] EmptySramBank = new byte[48 * 1024];
    }
}
