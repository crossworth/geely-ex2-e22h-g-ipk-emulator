using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Peripherals.Timers;

namespace Antmicro.Renode.Peripherals.GPIOPort
{
    public sealed class YuntuClockOutput : IPeripheral, IDisposable
    {
        public YuntuClockOutput(IMachine machine, YuntuSystemClock clock, YuntuTRNG trng,
            YuntuGPIO portB, YuntuPinControl muxB, YuntuGPIO portE, YuntuPinControl muxE)
        {
            this.machine = machine;
            this.clock = clock;
            this.trng = trng;
            this.portB = portB;
            this.muxB = muxB;
            this.portE = portE;
            this.muxE = muxE;
            timer = new YuntuCycleTimer(machine.ClockSource, this, "SCU clock output", 1);
            timer.LimitReached += Toggle;
            clock.ClockChanged += UpdateClock;
            clock.ClockOutputChanged += UpdateClock;
            trng.ClockOutputChanged += UpdateRouting;
            muxB.FunctionChanged += OnPortBFunctionChanged;
            muxE.FunctionChanged += OnPortEFunctionChanged;
            UpdateClock();
        }

        public void Reset()
        {
            timer.Reset();
            level = false;
            UpdateClock();
        }

        public void Dispose()
        {
            clock.ClockChanged -= UpdateClock;
            clock.ClockOutputChanged -= UpdateClock;
            trng.ClockOutputChanged -= UpdateRouting;
            muxB.FunctionChanged -= OnPortBFunctionChanged;
            muxE.FunctionChanged -= OnPortEFunctionChanged;
            timer.LimitReached -= Toggle;
        }

        private void OnPortBFunctionChanged(int pin)
        {
            if(pin == PinB)
            {
                UpdateRouting();
            }
        }

        private void OnPortEFunctionChanged(int pin)
        {
            if(pin == PinE)
            {
                UpdateRouting();
            }
        }

        private void UpdateRouting()
        {
            if(machine.GetSystemBus(clock).TryGetCurrentCPU(out var cpu))
            {
                cpu.SyncTime();
            }
            UpdateClock();
        }

        private void UpdateClock()
        {
            var (frequency, divider) = clock.ClockOutput;
            if(clock.ClockOutputSource == TRNGRingOscillator)
            {
                frequency = trng.ClockOutputFrequency;
            }
            // Consider only the output pads bonded on the board's LQFP64 package.
            var routed = muxB.IsSelected(PinB, FunctionB) || muxE.IsSelected(PinE, FunctionE);
            if(frequency == 0 || !routed)
            {
                timer.Enabled = false;
                level = false;
            }
            else if(!timer.Enabled || timer.Frequency != 2 * frequency || timer.Limit != divider)
            {
                clockRestartedAt = machine.ClockSource.CurrentValue.Ticks;
                timer.Enabled = false;
                timer.SetFrequency(2 * frequency);
                timer.Limit = divider;
                timer.ResetValue();
                timer.Enabled = true;
                level = false;
            }
            DrivePads(timer.Enabled ? level : (bool?)null);
        }

        private void Toggle()
        {
            // A clock change can replace an interval whose edge Renode has already queued.
            if(!timer.Enabled || clockRestartedAt == machine.ClockSource.CurrentValue.Ticks)
            {
                return;
            }
            level = !level;
            DrivePads(level);
        }

        private void DrivePads(bool? drive)
        {
            portB.SetPeripheralDrive(1u << PinB, FunctionB, drive);
            portE.SetPeripheralDrive(1u << PinE, FunctionE, drive);
        }

        private const int PinB = 5, PinE = 10;
        private const int TRNGRingOscillator = 6;
        private const uint FunctionB = 5, FunctionE = 2;
        private readonly IMachine machine;
        private readonly YuntuSystemClock clock;
        private readonly YuntuTRNG trng;
        private readonly YuntuGPIO portB, portE;
        private readonly YuntuPinControl muxB, muxE;
        private readonly YuntuCycleTimer timer;
        private ulong clockRestartedAt;
        private bool level;
    }
}
