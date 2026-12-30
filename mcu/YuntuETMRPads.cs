using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Peripherals.Timers;

namespace Antmicro.Renode.Peripherals.GPIOPort
{
    public sealed class YuntuETMRPads : IPeripheral, IGPIOReceiver
    {
        public YuntuETMRPads(IMachine machine, YuntuChipIntegration integration,
            YuntuEnhancedTimer timer0, YuntuEnhancedTimer timer1, YuntuEnhancedTimer timer2,
            YuntuEnhancedTimer timer3, YuntuEnhancedTimer timer4, YuntuEnhancedTimer timer5,
            YuntuGPIO gpioA, YuntuGPIO gpioB, YuntuGPIO gpioC, YuntuGPIO gpioD, YuntuGPIO gpioE,
            YuntuPinControl muxA, YuntuPinControl muxB, YuntuPinControl muxC, YuntuPinControl muxD, YuntuPinControl muxE)
        {
            this.integration = integration;
            timers = new[] { timer0, timer1, timer2, timer3, timer4, timer5 };
            ports = new[] { gpioA, gpioB, gpioC, gpioD, gpioE };
            multiplexers = new[] { muxA, muxB, muxC, muxD, muxE };
            foreach(var (port, pin, _, timer, channel) in Routes)
            {
                inputUpdates[port, pin] += _ => UpdatePadChannel(timer, channel);
            }
            foreach(var (port, pin, _, input) in ClockPins)
            {
                inputUpdates[port, pin] += allowEdge => UpdateClockInput(input, allowEdge);
            }
            foreach(var (port, pin, _, timer, phase) in QuadraturePins)
            {
                inputUpdates[port, pin] += _ => UpdateQuadraturePhase(timer, phase);
            }
            foreach(var (port, pin, _, timer, input) in FaultPins)
            {
                inputUpdates[port, pin] += _ => UpdatePadFault(timer, input);
            }
            for(var port = 0; port < ports.Length; port++)
            {
                var index = port;
                ports[port].PadInputsChanged += (pins, muxChanged) => UpdatePadInputs(index, pins, muxChanged);
                multiplexers[port].FunctionChanged += pin => UpdatePadOutput(index, pin);
            }
            integration.TimerCaptureSourcesChanged += UpdateInternalRoutes;
            integration.TimerFaultSourcesChanged += UpdateFaultRoutes;
            integration.TimerOutputModulationChanged += UpdateOutputModulation;
            for(var timer = 0; timer < timers.Length; timer++)
            {
                var index = timer;
                timers[timer].PadOutputChanged += (channel, level) => OutputChanged(index, channel, level);
            }
            foreach(var route in Routes)
            {
                ports[route.Port].SetPeripheralDrive(1u << route.Pin, route.Alt, null);
            }
            machine.MachineReset += RestoreOutputRoutes;
        }

        public void SynchronizeInputWrites()
        {
            for(var port = 0; port < multiplexers.Length; port++)
            {
                for(var pin = 0; pin < PinsPerPort; pin++)
                {
                    if(inputUpdates[port, pin] != null)
                    {
                        multiplexers[port].SynchronizePadWrite(pin);
                    }
                }
            }
        }

        public void Reset()
        {
            comparator = false;
            Array.Clear(padLevels, 0, padLevels.Length);
            Array.Clear(padFaults, 0, padFaults.Length);
            Array.Clear(tmuFaults, 0, tmuFaults.Length);
            clockLevels = 0;
            for(var timer = 0; timer < timers.Length; timer++)
            {
                for(var channel = 0; channel < 8; channel++)
                {
                    timers[timer].SetCaptureInput(channel, false);
                }
                for(var input = 0; input < 4; input++)
                {
                    timers[timer].SetFaultInput(input, false);
                }
            }
            for(var timer = 1; timer <= 2; timer++)
            {
                timers[timer].SetQuadraturePhase(0, false);
                timers[timer].SetQuadraturePhase(1, false);
            }
        }

        public void OnGPIO(int number, bool value)
        {
            if(number == 0)
            {
                comparator = value;
                UpdateInternalRoutes();
                return;
            }
            var source = number - 1;
            if((uint)source >= tmuFaults.Length * 3)
            {
                throw new ArgumentOutOfRangeException(nameof(number));
            }
            var timer = source / 3;
            var input = source % 3;
            var bit = 1u << input;
            tmuFaults[timer] = value ? tmuFaults[timer] | bit : tmuFaults[timer] & ~bit;
            DriveFault(timer, input);
        }

        private void UpdatePadInputs(int port, uint pins, bool muxChanged)
        {
            while(pins != 0)
            {
                var pin = BitOperations.TrailingZeroCount(pins);
                pins &= pins - 1;
                inputUpdates[port, pin]?.Invoke(!muxChanged);
            }
        }

        private void UpdatePadOutput(int port, int pin)
        {
            foreach(var route in Routes)
            {
                if(route.Port == port && route.Pin == pin)
                {
                    UpdateOutputRouting(route.Timer, route.Channel);
                }
            }
        }

        private void RestoreOutputRoutes(IMachine _)
        {
            foreach(var group in Routes.GroupBy(route => (route.Timer, route.Channel)))
            {
                UpdateOutputRouting(group.Key.Timer, group.Key.Channel);
            }
        }

        private void UpdateOutputRouting(int timer, int channel)
        {
            var routed = OutputRoutes[(timer, channel)].Any(route => multiplexers[route.Port].IsSelected(route.Pin, route.Alt));
            var peripheral = timers[timer];
            var carrierTarget = ModulatedTimer(timer, channel);
            peripheral.SetOutputRouted(channel, routed || (carrierTarget.HasValue && ModulationMask(carrierTarget.Value) != 0));
            if(routed)
            {
                DriveOutputs(timer, channel, peripheral.GetPadOutput(channel));
            }
        }

        private void OutputChanged(int timer, int channel, bool? level)
        {
            DriveOutputs(timer, channel, level);
            var carrierTarget = ModulatedTimer(timer, channel);
            if(carrierTarget.HasValue)
            {
                RefreshOutputs(carrierTarget.Value, ModulationMask(carrierTarget.Value));
            }
        }

        private void UpdateOutputModulation(uint changed)
        {
            if((changed & 0xff) != 0)
            {
                UpdateOutputRouting(1, CarrierChannel);
                RefreshOutputs(0, changed & 0xff);
            }
            if((changed >> 8) != 0)
            {
                UpdateOutputRouting(2, CarrierChannel);
                RefreshOutputs(3, changed >> 8);
            }
        }

        private void RefreshOutputs(int timer, uint channels)
        {
            for(var channel = 0; channels >> channel != 0; channel++)
            {
                if((channels & (1u << channel)) != 0)
                {
                    DriveOutputs(timer, channel, timers[timer].GetPadOutput(channel));
                }
            }
        }

        private uint ModulationMask(int timer) => timer == 0 ? integration.TimerOutputModulation & 0xff
            : timer == 3 ? integration.TimerOutputModulation >> 8 : 0;

        private static int? ModulatedTimer(int timer, int channel)
        {
            if(channel != CarrierChannel)
            {
                return null;
            }
            switch(timer)
            {
                case 1: return 0;
                case 2: return 3;
                default: return null;
            }
        }

        private void DriveOutputs(int timer, int channel, bool? level)
        {
            if(!OutputRoutes.TryGetValue((timer, channel), out var routes))
            {
                return;
            }
            var delivered = false;
            foreach(var route in routes)
            {
                if(!multiplexers[route.Port].IsSelected(route.Pin, route.Alt))
                {
                    continue;
                }
                // A GPIO observer on the first pad can reset or reconfigure the timer synchronously.
                if(delivered)
                {
                    level = timers[timer].GetPadOutput(channel);
                }
                if(level == true && (ModulationMask(timer) & (1u << channel)) != 0)
                {
                    level = timers[timer == 0 ? 1 : 2].GetPadOutput(CarrierChannel) == true;
                }
                ports[route.Port].SetPeripheralDrive(1u << route.Pin, route.Alt, level);
                delivered = true;
            }
        }

        private void UpdatePadFault(int timer, int input)
        {
            var high = false;
            foreach(var route in FaultPins)
            {
                if(route.Timer == timer && route.Input == input && IsPadHigh(route.Port, route.Pin, route.Alt))
                {
                    high = true;
                    break;
                }
            }
            var bit = 1u << input;
            padFaults[timer] = high ? padFaults[timer] | bit : padFaults[timer] & ~bit;
            DriveFault(timer, input);
        }

        private void UpdateFaultRoutes()
        {
            for(var timer = 0; timer < tmuFaults.Length; timer++)
            {
                for(var input = 0; input < 3; input++)
                {
                    DriveFault(timer, input);
                }
            }
        }

        private void DriveFault(int timer, int input)
        {
            var fromTmu = timer < tmuFaults.Length && input < 3 &&
                ((integration.TimerFaultSources >> (4 * timer + input)) & 1) != 0;
            var levels = fromTmu ? tmuFaults[timer] : padFaults[timer];
            timers[timer].SetFaultInput(input, (levels & (1u << input)) != 0);
        }

        private void UpdateQuadraturePhase(int timer, int phase)
        {
            var high = false;
            foreach(var route in QuadraturePins)
            {
                if(route.Timer == timer && route.Phase == phase && IsPadHigh(route.Port, route.Pin, route.Alt))
                {
                    high = true;
                    break;
                }
            }
            timers[timer].SetQuadraturePhase(phase, high);
        }

        private void UpdateClockInput(int input, bool allowEdge)
        {
            var high = false;
            foreach(var clock in ClockPins)
            {
                if(clock.Input == input && IsPadHigh(clock.Port, clock.Pin, clock.Alt))
                {
                    high = true;
                    break;
                }
            }
            var bit = 1u << input;
            var rising = high && (clockLevels & bit) == 0;
            clockLevels = high ? clockLevels | bit : clockLevels & ~bit;
            // Selecting a clock pad establishes its current level before counting new edges.
            if(!allowEdge || !rising)
            {
                return;
            }
            for(var timer = 0; timer < timers.Length; timer++)
            {
                if(integration.TimerClockSelect(timer) == input)
                {
                    timers[timer].ClockInputEdge();
                }
            }
        }

        private void UpdatePadChannel(int timer, int channel)
        {
            var high = false;
            foreach(var route in OutputRoutes[(timer, channel)])
            {
                if(IsPadHigh(route.Port, route.Pin, route.Alt))
                {
                    high = true;
                    break;
                }
            }
            var bit = 1u << channel;
            padLevels[timer] = high ? padLevels[timer] | bit : padLevels[timer] & ~bit;
            DriveCapture(timer, channel);
            if((timer == 1 && channel == 1) || (timer == 2 && channel == 0))
            {
                DriveCapture(2, 1);
            }
        }

        private void UpdateInternalRoutes()
        {
            DriveCapture(1, 0);
            DriveCapture(2, 0);
            DriveCapture(2, 1);
        }

        private void DriveCapture(int timer, int channel)
        {
            var high = PadHigh(timer, channel);
            var options = integration.TimerCaptureSources;
            if((timer == 1 && channel == 0 && (options & (1 << 8)) != 0) ||
               (timer == 2 && channel == 0 && (options & (1 << 10)) != 0))
            {
                high = comparator;
            }
            else if(timer == 2 && channel == 1 && (options & (1 << 12)) != 0)
            {
                high ^= PadHigh(2, 0) ^ PadHigh(1, 1);
            }
            timers[timer].SetCaptureInput(channel, high);
        }

        private bool PadHigh(int timer, int channel) => (padLevels[timer] & (1u << channel)) != 0;
        private bool IsPadHigh(int port, int pin, uint alt) =>
            multiplexers[port].IsSelected(pin, alt) && ports[port].IsPadInputHigh(pin);

        private readonly YuntuChipIntegration integration;
        private readonly YuntuEnhancedTimer[] timers;
        private readonly YuntuGPIO[] ports;
        private readonly YuntuPinControl[] multiplexers;
        private readonly Action<bool>[,] inputUpdates = new Action<bool>[5, PinsPerPort];
        private readonly uint[] padLevels = new uint[6];
        private readonly uint[] padFaults = new uint[6];
        private readonly uint[] tmuFaults = new uint[4];
        private uint clockLevels;
        private bool comparator;

        private const int A = 0, B = 1, C = 2, D = 3, E = 4;
        private const int PinsPerPort = 32;
        private const int CarrierChannel = 1;

        // YTM32B1ME05 LQFP64 pin multiplexing table.
        private static readonly (int Port, int Pin, uint Alt, int Input)[] ClockPins =
        {
            (B, 1, 4, 0),
            (A, 5, 3, 1),
            (E, 0, 3, 1),
            (E, 5, 2, 2),
        };

        private static readonly (int Port, int Pin, uint Alt, int Timer, int Phase)[] QuadraturePins =
        {
            (B,  3, 4, 1, 0),
            (A,  1, 5, 1, 0),
            (C,  7, 6, 1, 0),
            (B,  2, 4, 1, 1),
            (C,  6, 6, 1, 1),
            (C,  4, 6, 1, 1),
            (E,  5, 3, 2, 0),
            (A,  0, 5, 2, 0),
            (A, 13, 6, 2, 0),
            (E,  4, 3, 2, 1),
            (A, 12, 6, 2, 1),
            (C,  5, 6, 2, 1),
        };

        private static readonly (int Port, int Pin, uint Alt, int Timer, int Input)[] FaultPins =
        {
            (E,  3, 2, 0, 0),
            (A,  6, 2, 0, 1),
            (A,  7, 2, 0, 2),
            (D,  4, 2, 0, 3),
            (C,  8, 3, 1, 0),
            (C,  9, 3, 1, 1),
            (E,  1, 6, 1, 1),
            (C, 16, 2, 1, 2),
            (E,  0, 6, 1, 2),
            (C, 17, 2, 1, 3),
            (E,  3, 4, 2, 0),
            (D,  5, 4, 2, 1),
            (D,  6, 4, 2, 2),
            (D,  7, 4, 2, 3),
            (E,  7, 3, 3, 0),
            (B, 13, 3, 3, 1),
            (B, 12, 3, 3, 2),
            (D,  4, 3, 3, 3),
            (B,  6, 5, 4, 2),
            (B,  7, 5, 4, 3),
        };

        private static readonly (int Port, int Pin, uint Alt, int Timer, int Channel)[] Routes =
        {
            (E, 11, 4, 2, 5),
            (E, 10, 4, 2, 4),
            (E,  5, 4, 2, 3),
            (E,  4, 4, 2, 2),
            (D, 16, 2, 0, 1),
            (D, 15, 2, 0, 0),
            (E,  9, 2, 0, 7),
            (E,  8, 2, 0, 6),
            (B,  5, 2, 0, 5),
            (B,  4, 2, 0, 4),
            (C,  3, 2, 0, 3),
            (C,  2, 2, 0, 2),
            (D,  7, 3, 0, 3),
            (D,  6, 3, 0, 2),
            (D,  5, 2, 2, 3),
            (C,  1, 2, 0, 1),
            (C,  1, 6, 1, 7),
            (C,  0, 2, 0, 0),
            (C,  0, 6, 1, 6),
            (C, 17, 5, 2, 1),
            (C, 16, 5, 2, 0),
            (C, 15, 2, 1, 3),
            (C, 14, 2, 1, 2),
            (B,  3, 2, 1, 1),
            (B,  2, 2, 1, 0),
            (B,  1, 6, 4, 5),
            (B,  0, 6, 4, 6),
            (C,  9, 4, 5, 0),
            (C,  8, 4, 5, 1),
            (A,  7, 3, 5, 3),
            (A,  6, 4, 5, 5),
            (E,  7, 2, 0, 7),
            (B, 13, 2, 0, 1),
            (B, 12, 2, 0, 0),
            (D,  3, 2, 3, 5),
            (D,  2, 2, 3, 4),
            (A,  3, 2, 3, 1),
            (A,  2, 2, 3, 0),
            (A,  1, 2, 1, 1),
            (A,  0, 2, 2, 1),
            (C,  7, 4, 3, 3),
            (C,  6, 4, 3, 2),
            (E,  6, 4, 3, 7),
            (E,  2, 4, 3, 6),
            (A, 13, 2, 1, 7),
            (A, 12, 2, 1, 6),
            (A, 11, 2, 1, 5),
            (A, 10, 2, 1, 4),
            (C,  5, 2, 2, 0),
            (C,  4, 2, 1, 0),
        };

        // Enumerating an array avoids allocating an iterator on each PWM edge.
        private static readonly Dictionary<(int Timer, int Channel), (int Port, int Pin, uint Alt)[]> OutputRoutes =
            Routes.GroupBy(route => (route.Timer, route.Channel)).ToDictionary(group => group.Key,
                group => group.Select(route => (route.Port, route.Pin, route.Alt)).ToArray());
    }
}
