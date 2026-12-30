using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.Miscellaneous;

namespace Antmicro.Renode.Peripherals.GPIOPort
{
    public sealed class YuntuTMUPads : IPeripheral, IGPIOReceiver, IDisposable
    {
        public YuntuTMUPads(IMachine machine, YuntuTriggerMux tmu,
            YuntuGPIO gpioA, YuntuGPIO gpioB, YuntuGPIO gpioC, YuntuGPIO gpioD, YuntuGPIO gpioE,
            YuntuPinControl muxB, YuntuPinControl muxC, YuntuPinControl muxD, YuntuPinControl muxE)
        {
            this.machine = machine;
            this.tmu = tmu;
            ports = new[] { gpioA, gpioB, gpioC, gpioD, gpioE };
            multiplexers = new[] { muxB, muxC, muxD, muxE };
            inputChanged = new Action<uint, bool>[multiplexers.Length];
            for(var port = B; port <= E; port++)
            {
                var portIndex = port;
                var index = port - B;
                inputChanged[index] = (pins, _) => UpdateInputs(portIndex, pins);
                ports[port].PadInputsChanged += inputChanged[index];
            }
            foreach(var (port, pin) in Inputs)
            {
                ports[port].SetPeripheralDrive(1u << pin, InputFunction, null);
            }
            foreach(var (port, pin) in Outputs)
            {
                ports[port].SetPeripheralDrive(1u << pin, OutputFunction, false);
            }
            machine.MachineReset += RefreshInputs;
        }

        public void SynchronizeInputWrites()
        {
            foreach(var (port, pin) in Inputs)
            {
                multiplexers[port - B].SynchronizePadWrite(pin);
            }
        }

        public void Reset()
        {
            // Renode delivers output changes from the TMU when it resets its selectors.
        }

        public void Dispose()
        {
            machine.MachineReset -= RefreshInputs;
            for(var port = B; port <= E; port++)
            {
                var index = port - B;
                ports[port].PadInputsChanged -= inputChanged[index];
            }
        }

        public void OnGPIO(int number, bool value)
        {
            var (port, pin) = Outputs[number];
            ports[port].SetPeripheralDrive(1u << pin, OutputFunction, value);
        }

        private void UpdateInputs(int port, uint pins)
        {
            for(var index = 0; index < Inputs.Length; index++)
            {
                var (inputPort, pin) = Inputs[index];
                if(inputPort == port && (pins & (1u << pin)) != 0)
                {
                    RouteInput(index);
                }
            }
        }

        private void RefreshInputs(IMachine _)
        {
            for(var index = 0; index < Inputs.Length; index++)
            {
                RouteInput(index);
            }
        }

        private void RouteInput(int index)
        {
            var (port, pin) = Inputs[index];
            var high = multiplexers[port - B].IsSelected(pin, InputFunction) && ports[port].IsPadInputHigh(pin);
            tmu.OnGPIO(FirstPadSource + index, high);
        }

        private const int A = 0, B = 1, C = 2, D = 3, E = 4;
        private const int FirstPadSource = 2;
        private const uint InputFunction = 6, OutputFunction = 7;
        private readonly IMachine machine;
        private readonly YuntuTriggerMux tmu;
        private readonly YuntuGPIO[] ports;
        private readonly YuntuPinControl[] multiplexers;
        private readonly Action<uint, bool>[] inputChanged;

        // ME0x datasheet §7.1. IN10–11 and OUT6–7 are unbonded on the LQFP64.
        private static readonly (int Port, int Pin)[] Inputs =
        {
            (B, 5), (B, 4), (B, 3), (B, 2), (D, 3), (D, 2), (E, 3), (D, 5), (C, 15), (C, 14),
        };

        private static readonly (int Port, int Pin)[] Outputs =
        {
            (A, 1), (B, 6), (B, 7), (A, 0), (E, 10), (E, 11),
        };
    }
}
