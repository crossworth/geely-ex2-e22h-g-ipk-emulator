using System;

namespace Antmicro.Renode.Peripherals.GPIOPort
{
    public sealed class YuntuLINFlexDPads : IPeripheral, IDisposable
    {
        public YuntuLINFlexDPads(YuntuPinControl muxA, YuntuPinControl muxB, YuntuPinControl muxC,
            YuntuPinControl muxD, YuntuPinControl muxE, YuntuGPIO gpioA, YuntuGPIO gpioB, YuntuGPIO gpioC,
            YuntuGPIO gpioD, YuntuGPIO gpioE)
        {
            multiplexers = new[] { muxA, muxB, muxC, muxD, muxE };
            ports = new[] { gpioA, gpioB, gpioC, gpioD, gpioE };
            inputObserved = new Action<int, bool, bool>[ports.Length];
            for(var index = 0; index < ports.Length; index++)
            {
                var port = (Port)index;
                inputObserved[index] = (pin, high, edge) => OnReceivePinObserved(port, pin, high, edge);
                ports[index].ExternalInputObserved += inputObserved[index];
                multiplexers[index].FunctionChanged += NotifyMuxChanged;
            }
        }

        public void Reset()
        {
        }

        public void Dispose()
        {
            for(var index = 0; index < ports.Length; index++)
            {
                ports[index].ExternalInputObserved -= inputObserved[index];
                multiplexers[index].FunctionChanged -= NotifyMuxChanged;
            }
        }

        internal void ConnectReceiveInput(int instance, Action<bool, bool> callback) => receiveInputs[instance] = callback;

        internal event Action RoutingChanged;
        internal uint ReceiveRoutes(int instance) => SelectedRoutes(ReceivePads[instance]);
        internal uint TransmitRoutes(int instance) => SelectedRoutes(TransmitPads[instance]);
        public bool IsReceiveSelected(int instance) => ReceiveRoutes(instance) != 0;
        public bool IsTransmitSelected(int instance) => TransmitRoutes(instance) != 0;

        public void DriveTransmit(int instance, bool? high)
        {
            foreach(var (port, pin, function) in TransmitPads[instance])
            {
                ports[(int)port].SetPeripheralDrive(1u << pin, function, high);
            }
        }

        public bool IsReceiveHigh(int instance) => !TryReadDrivenReceive(instance, out var high) || high;

        internal bool TryReadDrivenReceive(int instance, out bool high)
        {
            foreach(var (port, pin, function) in ReceivePads[instance])
            {
                if(multiplexers[(int)port].IsSelected(pin, function))
                {
                    var input = ports[(int)port];
                    high = input.IsExternalHigh(pin);
                    return input.HasExternalLevel(pin);
                }
            }
            high = false;
            return false;
        }

        private void OnReceivePinObserved(Port port, int pin, bool high, bool edge)
        {
            var function = multiplexers[(int)port].SelectedFunction(pin);
            for(var instance = 0; instance < ReceivePads.Length; instance++)
            {
                foreach(var pad in ReceivePads[instance])
                {
                    if(pad == (port, pin, function))
                    {
                        receiveInputs[instance]?.Invoke(high, edge);
                        return;
                    }
                }
            }
        }

        private void NotifyMuxChanged(int _) => RoutingChanged?.Invoke();

        private uint SelectedRoutes((Port Port, int Pin, uint Function)[] pads)
        {
            uint routes = 0;
            for(var i = 0; i < pads.Length; i++)
            {
                var (port, pin, function) = pads[i];
                if(multiplexers[(int)port].IsSelected(pin, function)) routes |= 1u << i;
            }
            return routes;
        }

        private readonly YuntuPinControl[] multiplexers;
        private readonly YuntuGPIO[] ports;
        private readonly Action<int, bool, bool>[] inputObserved;
        private readonly Action<bool, bool>[] receiveInputs = new Action<bool, bool>[ReceivePads.Length];

        private enum Port { A, B, C, D, E }

        // YTM32B1ME0x datasheet, LQFP64 pin mux. LINFlexD1 and LINFlexD4 use the pads wired on the IPK.
        private static readonly (Port, int, uint)[][] ReceivePads =
        {
            new[] { (Port.A, 2, 6u), (Port.B, 0, 2u), (Port.C, 2, 4u) },
            new[] { (Port.C, 8, 2u) },
            Array.Empty<(Port, int, uint)>(), // LINFlexD2_RX is not bonded in LQFP64.
            new[] { (Port.E, 10, 5u) },
            new[] { (Port.C, 14, 5u) },
            new[] { (Port.A, 0, 3u) },
        };

        private static readonly (Port, int, uint)[][] TransmitPads =
        {
            new[] { (Port.A, 3, 6u), (Port.B, 1, 2u), (Port.C, 3, 4u) },
            new[] { (Port.C, 9, 2u) },
            new[] { (Port.D, 7, 2u) },
            new[] { (Port.E, 11, 5u) },
            new[] { (Port.C, 15, 5u) },
            new[] { (Port.A, 1, 3u) },
        };
    }
}
