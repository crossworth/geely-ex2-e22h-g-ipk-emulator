using System;
using Antmicro.Renode.Core;

namespace Antmicro.Renode.Peripherals.GPIOPort
{
    public sealed class YuntuSPIPads : IPeripheral, IDisposable
    {
        public YuntuSPIPads(IMachine machine, YuntuPinControl muxA, YuntuPinControl muxB, YuntuPinControl muxC,
            YuntuPinControl muxD, YuntuPinControl muxE, YuntuGPIO gpioA, YuntuGPIO gpioB, YuntuGPIO gpioC,
            YuntuGPIO gpioD, YuntuGPIO gpioE)
        {
            this.machine = machine;
            multiplexers = new[] { muxA, muxB, muxC, muxD, muxE };
            gpioPorts = new[] { gpioA, gpioB, gpioC, gpioD, gpioE };
            tiedClockPads = new uint[gpioPorts.Length];
            inputObserved = new Action<int, bool, bool>[gpioPorts.Length];
            for(var index = 0; index < gpioPorts.Length; index++)
            {
                var port = (Port)index;
                inputObserved[index] = (pin, _, _) => NotifySlaveInput(port, pin);
                gpioPorts[index].ExternalInputObserved += inputObserved[index];
                multiplexers[index].OutputFunctionChanged += NotifyMuxChanged;
            }
        }

        public event Action RoutingChanged;
        internal event Action<int> SlaveInputsChanged;

        public void Reset()
        {
        }

        public void Dispose()
        {
            for(var index = 0; index < gpioPorts.Length; index++)
            {
                gpioPorts[index].ExternalInputObserved -= inputObserved[index];
                multiplexers[index].OutputFunctionChanged -= NotifyMuxChanged;
            }
        }

        public bool HasClockFeedback(int instance)
        {
            var selected = false;
            foreach(var (port, pin, function) in ClockPads[instance])
            {
                if(multiplexers[(int)port].IsSelected(pin, function))
                {
                    if(selected || (tiedClockPads[(int)port] & (1u << pin)) != 0) return false;
                    selected = true;
                }
            }
            return selected;
        }

        public void SetClockPadTied(int port, int pin, bool tied)
        {
            if((uint)port >= gpioPorts.Length) throw new ArgumentOutOfRangeException(nameof(port));
            if((uint)pin >= 32) throw new ArgumentOutOfRangeException(nameof(pin));
            machine.ClockSource.ExecuteInLock(() =>
            {
                var bit = 1u << pin;
                var previous = tiedClockPads[port];
                tiedClockPads[port] = tied ? previous | bit : previous & ~bit;
                if(tiedClockPads[port] != previous) RoutingChanged?.Invoke();
            });
        }

        public bool IsSINSelected(int instance) => IsSelected(SINPads[instance]);
        public bool IsSOUTSelected(int instance) => IsSelected(SOUTPads[instance]);
        public bool IsClockSelected(int instance) => IsSelected(ClockPads[instance]);
        public bool IsChipSelectSelected(int instance, int pcs) => IsSelected(ChipSelectPads[instance][pcs]);

        internal bool? ReadSlaveClock(int instance) => ReadPadInput(ClockPads[instance], requireKnownLevel: true);

        internal bool? ReadSlaveChipSelect(int instance, int pcs)
            => ReadPadInput(ChipSelectPads[instance][pcs], requireKnownLevel: true);

        internal uint ReadData(int instance, bool onSout, int lanes, bool requireKnownLevel)
        {
            if(lanes == 1) return ReadLine((onSout ? SOUTPads : SINPads)[instance]);
            var data = ReadLine(SOUTPads[instance]) | (ReadLine(SINPads[instance]) << 1);
            if(lanes == 4)
            {
                data |= (ReadLine(ChipSelectPads[instance][2]) << 2) | (ReadLine(ChipSelectPads[instance][3]) << 3);
            }
            return data;

            // Unbonded lanes use the same idle level as an unconnected serial input.
            uint ReadLine((Port Port, int Pin, uint Function)[] routes)
                => (ReadPadInput(routes, requireKnownLevel) ?? true) ? 1u : 0u;
        }

        public void DriveClock(int instance, bool? level)
            => DrivePads(ClockPads[instance], level, ref clockDriveGeneration[instance]);

        public void DriveChipSelect(int instance, int pcs, bool? level)
            => DrivePads(ChipSelectPads[instance][pcs], level, ref selectDriveGeneration[instance, pcs]);

        internal void DriveDataOutput(int instance, bool onSin, bool chipSelectAsData, int lanes, uint? data)
        {
            ref var current = ref dataDriveGeneration[instance];
            // Parallel transfers use fixed data lanes rather than the serial PINCFG.
            if(!DrivePads(SINPads[instance], lanes > 1 ? Level(1) : onSin ? Level(0) : null, ref current)) return;
            if(!DrivePads(SOUTPads[instance], lanes > 1 || !onSin ? Level(0) : null, ref current)) return;
            if(chipSelectAsData)
            {
                var generation = current;
                DriveChipSelect(instance, 2, lanes == 4 ? Level(2) : null);
                if(current == generation) DriveChipSelect(instance, 3, lanes == 4 ? Level(3) : null);
            }

            bool? Level(int lane) => data.HasValue ? (data.Value & (1u << lane)) != 0 : null;
        }

        private bool DrivePads((Port Port, int Pin, uint Function)[] pads, bool? level, ref uint current)
        {
            var generation = ++current;
            foreach(var (port, pin, function) in pads)
            {
                gpioPorts[(int)port].SetPeripheralDrive(1u << pin, function, level);
                // A GPIO callback can supersede this output before we reach its alternate pads.
                if(current != generation) return false;
            }
            return true;
        }

        private void NotifyMuxChanged(int _) => RoutingChanged?.Invoke();

        private void NotifySlaveInput(Port port, int pin)
        {
            var notify = SlaveInputsChanged;
            var function = multiplexers[(int)port].SelectedFunction(pin);
            if(notify == null || function < 2)
            {
                return;
            }
            var pad = (port, pin, function);
            for(var instance = 0; instance < ClockPads.Length; instance++)
            {
                if(Array.IndexOf(ClockPads[instance], pad) >= 0)
                {
                    notify(instance);
                    continue;
                }
                foreach(var pcs in ChipSelectPads[instance])
                {
                    if(Array.IndexOf(pcs, pad) >= 0)
                    {
                        notify(instance);
                        break;
                    }
                }
            }
        }

        private bool? ReadPadInput((Port Port, int Pin, uint Function)[] pads, bool requireKnownLevel)
        {
            bool? level = null;
            foreach(var (port, pin, function) in pads)
            {
                var mux = multiplexers[(int)port];
                if(!mux.IsSelected(pin, function))
                {
                    continue;
                }
                var gpio = gpioPorts[(int)port];
                if(level.HasValue || (requireKnownLevel && !gpio.HasExternalLevel(pin) && !mux.HasPull(pin)))
                {
                    return null;
                }
                level = gpio.IsPadInputHigh(pin);
            }
            return level;
        }

        private bool IsSelected((Port Port, int Pin, uint Function)[] pads)
        {
            foreach(var (port, pin, function) in pads)
            {
                if(multiplexers[(int)port].IsSelected(pin, function))
                {
                    return true;
                }
            }
            return false;
        }

        private readonly IMachine machine;
        private readonly YuntuPinControl[] multiplexers;
        private readonly YuntuGPIO[] gpioPorts;
        private readonly Action<int, bool, bool>[] inputObserved;
        private readonly uint[] dataDriveGeneration = new uint[ClockPads.Length];
        private readonly uint[] clockDriveGeneration = new uint[ClockPads.Length];
        private readonly uint[,] selectDriveGeneration = new uint[ClockPads.Length, 4];
        // A pad tied to either rail cannot return the generated transitions.
        private readonly uint[] tiedClockPads;
        private enum Port { A, B, C, D, E }

        // LQFP64 signal alternatives from the YTM32B1ME0x datasheet, Rev. 2.2, table 31.
        private static readonly (Port, int, uint)[][] ClockPads =
        {
            new[] { (Port.B, 2, 3u), (Port.D, 15, 4u), (Port.E, 0, 2u) },
            new[] { (Port.E, 9, 3u) },
            new[] { (Port.C, 15, 3u) },
            new[] { (Port.B, 7, 4u), (Port.A, 12, 4u) },
            new[] { (Port.C, 2, 5u), (Port.C, 16, 4u) },
            new[] { (Port.A, 7, 6u) },
        };
        private static readonly (Port, int, uint)[][] SINPads =
        {
            new[] { (Port.B, 3, 3u), (Port.D, 16, 4u), (Port.E, 1, 2u) },
            new[] { (Port.E, 3, 3u) },
            new[] { (Port.C, 0, 3u) },
            new[] { (Port.B, 6, 4u), (Port.A, 11, 4u) },
            new[] { (Port.D, 7, 5u), (Port.C, 15, 4u) },
            new[] { (Port.A, 6, 6u) },
        };
        private static readonly (Port, int, uint)[][] SOUTPads =
        {
            new[] { (Port.B, 1, 3u), (Port.B, 4, 3u), (Port.E, 2, 2u) },
            new[] { (Port.D, 2, 3u), (Port.E, 0, 5u) },
            new[] { (Port.C, 1, 3u) },
            new[] { (Port.E, 3, 5u), (Port.A, 10, 4u) },
            new[] { (Port.D, 6, 5u), (Port.C, 14, 4u) },
            new[] { (Port.E, 7, 6u) },
        };
        private static readonly (Port, int, uint)[] Unbonded = Array.Empty<(Port, int, uint)>();
        private static readonly (Port, int, uint)[][][] ChipSelectPads =
        {
            new[] { new[] { (Port.B, 0, 3u), (Port.B, 5, 4u) }, new[] { (Port.B, 5, 3u) }, new[] { (Port.E, 6, 2u) }, Unbonded },
            new[] { new[] { (Port.D, 3, 3u), (Port.E, 1, 5u) }, new[] { (Port.A, 6, 3u) }, Unbonded, Unbonded },
            new[] { new[] { (Port.C, 14, 3u), (Port.E, 11, 2u) }, new[] { (Port.E, 10, 3u) }, Unbonded, Unbonded },
            new[] { new[] { (Port.A, 13, 4u) }, new[] { (Port.E, 8, 5u), (Port.C, 5, 4u) }, Unbonded, Unbonded },
            new[] { new[] { (Port.C, 3, 5u), (Port.C, 17, 4u) }, new[] { (Port.D, 5, 5u) }, Unbonded, Unbonded },
            new[] { new[] { (Port.C, 8, 6u) }, new[] { (Port.C, 9, 6u) }, new[] { (Port.D, 4, 6u) }, Unbonded },
        };
    }
}
