using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.I2C;

namespace Antmicro.Renode.Peripherals.GPIOPort
{
    public sealed class YuntuI2CPads : IPeripheral, IDisposable
    {
        public YuntuI2CPads(YuntuI2C i2c0, YuntuI2C i2c1, YuntuI2C i2c2,
            YuntuGPIO gpioA, YuntuGPIO gpioB, YuntuGPIO gpioD, YuntuGPIO gpioE,
            YuntuPinControl muxA, YuntuPinControl muxB, YuntuPinControl muxD, YuntuPinControl muxE)
        {
            controllers = new[] { i2c0, i2c1, i2c2 };
            ports = new[] { gpioA, gpioB, gpioD, gpioE };
            muxes = new[] { muxA, muxB, muxD, muxE };
            for(var index = 0; index < controllers.Length; index++)
            {
                var controller = index;
                driveChanged[index] = () => UpdateDrive(controller);
                controllers[index].TargetPadDriveChanged += driveChanged[index];
                controllers[index].MasterPadDriveChanged += driveChanged[index];
            }
            for(var index = 0; index < ports.Length; index++)
            {
                var port = index;
                inputObserved[port] = (pin, _, _) => UpdatePin(port, pin);
                functionChanged[port] = pin => UpdatePin(port, pin, muxChanged: true);
                ports[port].ExternalInputObserved += inputObserved[port];
                muxes[port].FunctionChanged += functionChanged[port];
            }
            Reset();
        }

        public void Reset()
        {
            for(var index = 0; index < controllers.Length; index++)
            {
                UpdateController(index, muxChanged: true);
            }
        }

        public void Dispose()
        {
            for(var port = 0; port < ports.Length; port++)
            {
                ports[port].ExternalInputObserved -= inputObserved[port];
                muxes[port].FunctionChanged -= functionChanged[port];
            }
            for(var index = 0; index < controllers.Length; index++)
            {
                controllers[index].SetMasterPinRouting(false);
                controllers[index].MasterPadDriveChanged -= driveChanged[index];
                controllers[index].TargetPadDriveChanged -= driveChanged[index];
            }
        }

        private void UpdatePin(int port, int pin, bool muxChanged = false)
        {
            foreach(var route in Routes)
            {
                if(route.Port == port && (route.SCL == pin || route.SDA == pin))
                {
                    UpdateController(route.Controller, muxChanged);
                    return;
                }
            }
        }

        private void UpdateDrive(int controller)
        {
            var i2c = controllers[controller];
            foreach(var route in Routes)
            {
                if(route.Controller == controller)
                {
                    var port = ports[route.Port];
                    var sda = i2c.MasterPadDataDrive ?? (i2c.TargetPadDataLow ? false : (bool?)null);
                    var scl = i2c.MasterPadClockDrive ?? (i2c.TargetPadClockLow ? false : (bool?)null);
                    port.SetPeripheralDrive(1u << route.SDA, route.Function, sda);
                    port.SetPeripheralDrive(1u << route.SCL, route.Function, scl);
                }
            }
        }

        private void UpdateController(int controller, bool muxChanged)
        {
            var clockRouted = false;
            var dataRouted = false;
            var clockLow = false;
            var dataLow = false;
            foreach(var route in Routes)
            {
                if(route.Controller == controller)
                {
                    var clockSelected = muxes[route.Port].IsSelected(route.SCL, route.Function);
                    var dataSelected = muxes[route.Port].IsSelected(route.SDA, route.Function);
                    clockRouted |= clockSelected;
                    dataRouted |= dataSelected;
                    clockLow |= clockSelected && IsHeldLow(route.Port, route.SCL);
                    dataLow |= dataSelected && IsHeldLow(route.Port, route.SDA);
                }
            }
            var i2c = controllers[controller];
            var connected = clockRouted && dataRouted;
            if(muxChanged && !connected)
            {
                i2c.SetMasterPinRouting(false);
            }
            i2c.SetExternalBusLines(clockLow, dataLow);
            if(muxChanged)
            {
                // Publish the newly selected inputs before enabling the master's pad drive.
                if(connected)
                {
                    i2c.SetMasterPinRouting(true);
                }
                UpdateDrive(controller);
            }
        }

        private bool IsHeldLow(int port, int pin) => ports[port].HasExternalLevel(pin) && !ports[port].IsExternalHigh(pin);

        private const int A = 0, B = 1, D = 2, E = 3;
        private readonly YuntuI2C[] controllers;
        private readonly YuntuGPIO[] ports;
        private readonly YuntuPinControl[] muxes;
        private readonly Action[] driveChanged = new Action[3];
        private readonly Action<int, bool, bool>[] inputObserved = new Action<int, bool, bool>[4];
        private readonly Action<int>[] functionChanged = new Action<int>[4];

        // Alternate functions on the ME05 in LQFP64.
        private static readonly (int Controller, int Port, int SCL, int SDA, uint Function)[] Routes =
        {
            (0, A, 3, 2, 3), (0, B, 7, 6, 2),
            (1, D, 3, 2, 4),
            (2, A, 7, 6, 5), (2, E, 8, 9, 4),
        };
    }
}
