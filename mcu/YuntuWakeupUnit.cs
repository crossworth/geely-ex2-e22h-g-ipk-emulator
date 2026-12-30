using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    public sealed class YuntuWakeupUnit : IBytePeripheral, IDoubleWordPeripheral, IKnownSize, IGPIOReceiver, IDisposable
    {
        public const int PinCount = 32;

        public YuntuWakeupUnit(IMachine machine, YuntuPowerController power, YuntuResetController resetController,
            YuntuSystemClock clock, YuntuGPIO portA, YuntuPinControl resetPadMux, YuntuGPIO portE, YuntuIPC clocks, int clockIndex)
        {
            this.machine = machine;
            this.power = power;
            this.resetController = resetController;
            this.clock = clock;
            this.portA = portA;
            this.resetPadMux = resetPadMux;
            this.portE = portE;
            this.clocks = clocks;
            this.clockIndex = clockIndex;
            portA.ExternalInputObserved += ObserveResetPad;
            resetPadMux.OutputFunctionChanged += ResetPadFunctionChanged;
            portE.ExternalInputChanged += ObservePortE;
            portE.PadInputsChanged += ObservePortEBias;
            clock.ClockChanged += UpdateFilterClocks;
            machine.MachineReset += OnMachineReset;
        }

        public long Size => 0x2c;
        public GPIO IRQ { get; } = new GPIO();

        // LDMIA can reach PFR after reading one or more groups of four PCRs.
        public void SynchronizeTimedAccesses() => YuntuCortexM.InstallTimedAccessHooks(machine, this,
            offset => offset <= PinFlags ? Access.ReadAndWrite : Access.Write, _ => SysbusAccessWidth.Byte);

        // Wait for the RCU to identify the reset before changing the WKU retention domain.
        public void Reset()
        {
            ResetPackageResetPin();
            IRQ.Unset();
        }

        public void Dispose()
        {
            portA.ExternalInputObserved -= ObserveResetPad;
            resetPadMux.OutputFunctionChanged -= ResetPadFunctionChanged;
            portE.ExternalInputChanged -= ObservePortE;
            portE.PadInputsChanged -= ObservePortEBias;
            clock.ClockChanged -= UpdateFilterClocks;
            machine.MachineReset -= OnMachineReset;
        }

        // The caller supplies a reset-pin event after wake-filter qualification.
        public void ReportQualifiedResetPinWake()
        {
            machine.ClockSource.ExecuteInLock(() =>
            {
                if((resetPinControl & ResetPinWakeEnable) != 0)
                {
                    power.OnWakeRequest();
                }
            });
        }

        public void OnGPIO(int number, bool high)
        {
            if(number == PowerStateInput)
            {
                machine.ClockSource.ExecuteInLock(() => SetPowerDown(high));
                return;
            }
            if(number >= PinCount && number < PinCount + ModuleCount)
            {
                var source = 1u << (number - PinCount);
                moduleInputs = high ? moduleInputs | source : moduleInputs & ~source;
                if(high && (moduleEnable & source) != 0)
                {
                    power.OnWakeRequest();
                }
                return;
            }
            if((uint)number >= PinCount)
            {
                throw new ArgumentOutOfRangeException(nameof(number));
            }
            machine.ClockSource.ExecuteInLock(() => SetPinInput(number, high));
        }

        private void SetPowerDown(bool enabled)
        {
            powerDown = enabled;
            ResetPackageResetPin();
            if(enabled)
            {
                if((moduleInputs & moduleEnable) != 0)
                {
                    power.OnWakeRequest();
                }
                return;
            }
            // Pin detection goes static. Retain flags for firmware to read after wake.
            qualifiedLevels = inputLevels;
            foreach(var filter in filters)
            {
                if(filter != null)
                {
                    filter.Enabled = false;
                }
            }
        }

        private void ObserveResetPad(int pin, bool high, bool isTransition)
        {
            if(pin != ResetPad)
            {
                return;
            }
            machine.ClockSource.ExecuteInLock(() =>
            {
                // The ME0 PowerDown example enables unfiltered wake with the pad mux at reset.
                // The separately configured ALT7 path is handled by the RCU.
                if(!powerDown || resetPadMux.SelectedFunction(pin) != 0 || (resetPinControl & ResetPinWakeEnable) == 0)
                {
                    return;
                }

                var asserted = portA.HasExternalLevel(pin) && !portA.IsExternalHigh(pin);
                if(asserted == packageResetInputAsserted)
                {
                    return;
                }
                packageResetInputAsserted = asserted;
                if((resetPinControl & ResetPinFilterEnable) == 0 || FilterClocksStopped)
                {
                    QualifyPackageResetPin();
                    return;
                }
                if(packageResetInputAsserted == packageResetAsserted)
                {
                    if(packageResetFilter != null)
                    {
                        packageResetFilter.Enabled = false;
                    }
                    return;
                }
                if(packageResetFilter == null)
                {
                    packageResetFilter = new LimitTimer(machine.ClockSource, 1, this, "WKU RESET_b filter",
                        limit: FilterCycles, workMode: WorkMode.OneShot, eventEnabled: true);
                    packageResetFilter.LimitReached += OnPackageResetFilterElapsed;
                }
                else
                {
                    packageResetFilter.Reset();
                }
                UpdateFilterClock(PackageResetFilterSource, packageResetFilter);
                packageResetFilter.Enabled = true;
            });
        }

        private void OnPackageResetFilterElapsed()
        {
            if(powerDown && !packageResetFilter.Enabled)
            {
                QualifyPackageResetPin();
            }
        }

        private void QualifyPackageResetPin()
        {
            var released = packageResetAsserted && !packageResetInputAsserted;
            packageResetAsserted = packageResetInputAsserted;
            if(released)
            {
                power.OnWakeRequest();
            }
        }

        private void ResetPackageResetPin()
        {
            packageResetInputAsserted = packageResetAsserted = false;
            packageResetFilter?.Reset();
        }

        private void ResetPadFunctionChanged(int pin)
        {
            if(pin == ResetPad)
            {
                machine.ClockSource.ExecuteInLock(ResetPackageResetPin);
            }
        }

        private void ObservePortE(int pin, bool high)
        {
            if(pin == Pe3)
            {
                OnGPIO(Pe3WakeupChannel, high);
            }
        }

        private void ObservePortEBias(uint pins, bool _)
        {
            if((pins & (1u << Pe3)) == 0 || portE.HasExternalLevel(Pe3))
            {
                return;
            }
            machine.ClockSource.ExecuteInLock(() =>
            {
                // A pull configured before PowerDown establishes the baseline for the first external edge.
                if(!powerDown)
                {
                    SetPinInput(Pe3WakeupChannel, portE.IsPadInputHigh(Pe3));
                }
            });
        }

        private void SetPinInput(int number, bool high)
        {
            var bit = 1u << number;
            if(((inputLevels & bit) != 0) == high)
            {
                return;
            }
            inputLevels ^= bit;
            if(!powerDown)
            {
                qualifiedLevels = (qualifiedLevels & ~bit) | (inputLevels & bit);
                return;
            }
            if((controls[number] & FilterEnable) == 0 || FilterClocksStopped ||
               (controls[number] & EdgeMask) == 0)
            {
                QualifyPin(number);
                return;
            }
            if(((inputLevels ^ qualifiedLevels) & bit) == 0)
            {
                if(filters[number] != null)
                {
                    filters[number].Enabled = false;
                }
                return;
            }
            var filter = filters[number];
            if(filter == null)
            {
                filter = new LimitTimer(machine.ClockSource, 1, this, $"WKU pin {number} filter",
                    limit: FilterCycles, workMode: WorkMode.OneShot, eventEnabled: true);
                filter.LimitReached += () => OnFilterElapsed(number);
                filters[number] = filter;
            }
            else
            {
                // A new candidate starts a full window, including any partial clock tick.
                filter.Reset();
            }
            UpdateFilterClock(FilterSource(number), filter);
            filter.Enabled = true;
        }

        private void OnFilterElapsed(int pin)
        {
            // An earlier callback at this tick may have already started a new one-shot window.
            if(powerDown && !filters[pin].Enabled)
            {
                QualifyPin(pin);
            }
        }

        private void QualifyPin(int number)
        {
            var pin = 1u << number;
            if(((inputLevels ^ qualifiedLevels) & pin) == 0)
            {
                return;
            }
            qualifiedLevels ^= pin;
            var high = (qualifiedLevels & pin) != 0;
            var match = high ? RisingEdge : FallingEdge;
            if((controls[number] & match) == 0)
            {
                return;
            }
            flags |= pin;
            if((interruptMask & pin) != 0)
            {
                power.OnWakeRequest();
            }
            UpdateInterrupt();
        }

        public byte ReadByte(long offset) => (byte)(ReadDoubleWord(offset & ~3L) >> (8 * (int)(offset & 3)));

        public void WriteByte(long offset, byte value)
        {
            if(offset < PinCount)
            {
                YuntuCortexM.SyncTimedAccess(machine.GetSystemBus(this));
                clocks.CheckGuestBusClockAccess(this, clockIndex);
                WritePinControl((int)offset, value);
                UpdateInterrupt();
            }
            else if((offset & ~3L) == PinFlags)
            {
                WriteDoubleWord(PinFlags, (uint)value << (8 * (int)(offset & 3)));
            }
            else if(offset == ResetPinControl || offset == ModuleEnable)
            {
                WriteDoubleWord(offset, value);
            }
            else
            {
                // Reserved byte lanes still access the WKU's bus interface.
                clocks.CheckGuestBusClockAccess(this, clockIndex);
            }
        }

        public uint ReadDoubleWord(long offset)
        {
            if(offset <= PinFlags)
            {
                YuntuCortexM.SyncTimedAccess(machine.GetSystemBus(this));
            }
            clocks.CheckGuestBusClockAccess(this, clockIndex);
            if(offset < PinCount && (offset & 3) == 0)
            {
                return (uint)controls[offset] | ((uint)controls[offset + 1] << 8) |
                       ((uint)controls[offset + 2] << 16) | ((uint)controls[offset + 3] << 24);
            }
            switch(offset)
            {
                case PinFlags: return flags;
                case ResetPinControl: return resetPinControl;
                case ModuleEnable: return moduleEnable;
                default: return 0;
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            YuntuCortexM.SyncTimedAccess(machine.GetSystemBus(this));
            clocks.CheckGuestBusClockAccess(this, clockIndex);
            if(offset < PinCount && (offset & 3) == 0)
            {
                for(var lane = 0; lane < 4; lane++)
                {
                    WritePinControl((int)offset + lane, (byte)(value >> (8 * lane)));
                }
            }
            else
            {
                switch(offset)
                {
                    case PinFlags: flags &= ~value; break;
                    case ResetPinControl:
                        var configuration = value & (ResetPinWakeEnable | ResetPinFilterEnable | SelectCrystal);
                        if(configuration != resetPinControl)
                        {
                            ResetPackageResetPin();
                            resetPinControl = configuration;
                        }
                        break;
                    case ModuleEnable:
                        moduleEnable = value & 0xf;
                        if((moduleEnable & moduleInputs) != 0)
                        {
                            power.OnWakeRequest();
                        }
                        break;
                }
            }
            UpdateInterrupt();
        }

        private void WritePinControl(int pin, byte value)
        {
            var previous = controls[pin];
            controls[pin] = (byte)(value & 0x1f);
            var mask = 1u << pin;
            interruptMask = (value & InterruptEnable) != 0 ? interruptMask | mask : interruptMask & ~mask;
            if(((previous ^ value) & (FilterEnable | SelectCrystal)) != 0 || (value & EdgeMask) == 0)
            {
                if(filters[pin] != null)
                {
                    filters[pin].Enabled = false;
                }
                qualifiedLevels = (qualifiedLevels & ~mask) | (inputLevels & mask);
            }
        }

        private bool FilterClocksStopped => clock.SourceFrequency(Sirc) == 0 && clock.SourceFrequency(Sxosc) == 0;

        private void UpdateFilterClocks()
        {
            var pending = inputLevels ^ qualifiedLevels;
            for(var pin = 0; pin < PinCount && pending >> pin != 0; pin++)
            {
                var filter = filters[pin];
                if((pending & (1u << pin)) == 0 || filter == null)
                {
                    continue;
                }
                if(FilterClocksStopped)
                {
                    filter.Enabled = false;
                    QualifyPin(pin);
                }
                else
                {
                    UpdateFilterClock(FilterSource(pin), filter);
                }
            }
            if(packageResetFilter == null || packageResetInputAsserted == packageResetAsserted)
            {
                return;
            }
            if(FilterClocksStopped)
            {
                packageResetFilter.Enabled = false;
                QualifyPackageResetPin();
            }
            else
            {
                UpdateFilterClock(PackageResetFilterSource, packageResetFilter);
            }
        }

        private void UpdateFilterClock(int source, LimitTimer filter)
        {
            var frequency = clock.SourceFrequency(source);
            if(frequency != 0 && filter.Frequency != frequency)
            {
                filter.Frequency = frequency;
            }
            // Gate counting independently of the one-shot state. A due callback may already be queued.
            var clocked = frequency != 0;
            if(filter.Clocked != clocked)
            {
                filter.Clocked = clocked;
            }
        }

        private int FilterSource(int pin) => (controls[pin] & SelectCrystal) != 0 ? Sxosc : Sirc;
        private int PackageResetFilterSource => (resetPinControl & SelectCrystal) != 0 ? Sxosc : Sirc;

        private void UpdateInterrupt() => IRQ.Set((flags & interruptMask) != 0);

        private void OnMachineReset(IMachine _)
        {
            if(!resetController.WasPowerDownWake)
            {
                Array.Clear(controls, 0, controls.Length);
                flags = interruptMask = moduleEnable = 0;
                resetPinControl = 4;
                qualifiedLevels = inputLevels;
                foreach(var filter in filters)
                {
                    filter?.Reset();
                }
            }
            UpdateInterrupt();
        }

        private readonly IMachine machine;
        private readonly YuntuPowerController power;
        private readonly YuntuResetController resetController;
        private readonly YuntuSystemClock clock;
        private readonly YuntuGPIO portA;
        private readonly YuntuPinControl resetPadMux;
        private readonly YuntuGPIO portE;
        private readonly YuntuIPC clocks;
        private readonly int clockIndex;
        private readonly byte[] controls = new byte[PinCount];
        private readonly LimitTimer[] filters = new LimitTimer[PinCount];
        private LimitTimer packageResetFilter;
        private bool powerDown, packageResetInputAsserted, packageResetAsserted;
        private uint inputLevels, qualifiedLevels, flags, interruptMask, moduleEnable, moduleInputs;
        private uint resetPinControl = 4;

        private const int PinFlags = 0x20;
        private const int ResetPinControl = 0x24;
        private const uint ResetPinWakeEnable = 1;
        private const uint ResetPinFilterEnable = 1 << 2;
        private const int ResetPad = 5;
        private const int ModuleEnable = 0x28;
        private const int ModuleCount = 4;
        private const int PowerStateInput = PinCount + ModuleCount;
        private const int Pe3 = 3;
        private const int Pe3WakeupChannel = 4;
        private const int Sirc = 2, Sxosc = 4;
        // The data sheet identifies the filter clocks but does not give the qualification depth.
        private const ulong FilterCycles = 2;
        private const byte RisingEdge = 1;
        private const byte FallingEdge = 2;
        private const byte EdgeMask = RisingEdge | FallingEdge;
        private const byte FilterEnable = 1 << 2;
        private const byte SelectCrystal = 1 << 3;
        private const byte InterruptEnable = 1 << 4;
    }
}
