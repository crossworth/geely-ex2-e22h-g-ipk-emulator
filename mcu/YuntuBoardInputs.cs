using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Net.Sockets;
using System.Threading.Tasks;
using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Analog;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Peripherals.Timers;

namespace Antmicro.Renode.Peripherals.GPIOPort
{
    public sealed class YuntuBoardInputs : IPeripheral, IDisposable
    {
        public YuntuBoardInputs(IMachine machine, YuntuGPIO portA, YuntuGPIO portB, YuntuGPIO portC,
                               YuntuGPIO portD, YuntuGPIO portE, YuntuResetController resetController,
                               YuntuPowerController power, YuntuADC adc0, YuntuADC adc1, YuntuEnhancedTimer etmr1,
                               YuntuWakeupUnit wakeup, YuntuPinControl pinControlA)
        {
            this.machine = machine;
            this.resetController = resetController;
            this.power = power;
            this.etmr1 = etmr1;
            this.wakeup = wakeup;
            this.pinControlA = pinControlA;
            ports = new[] { portA, portB, portC, portD, portE };
            adcs = new[] { adc0, adc1 };
            portA.OutputsChanged += ObservePortA;
            pinControlA.OutputFunctionChanged += ObservePinFunction;
            etmr1.DutyChanged += ObserveBacklight;
        }

        public void OpenHostInput(string path)
        {
            if(socket != null)
            {
                throw new InvalidOperationException("The virtual GPIO socket is already open");
            }
            var endpoint = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
            try
            {
                endpoint.Bind(new UnixDomainSocketEndPoint(path));
            }
            catch
            {
                endpoint.Dispose();
                throw;
            }
            socket = endpoint;
            _ = ReceiveInputs(endpoint);
        }

        public void Reset() { }

        public void ConnectBacklight(string path)
        {
            if(backlight != null)
            {
                throw new InvalidOperationException("The virtual backlight is already connected");
            }
            using(var file = MemoryMappedFile.CreateFromFile(path, FileMode.Open, null, 1,
                MemoryMappedFileAccess.ReadWrite))
            {
                backlight = file.CreateViewAccessor(0, 1, MemoryMappedFileAccess.ReadWrite);
            }
            UpdateBacklight();
        }

        public void ConnectSocPower(string path)
        {
            if(powerSocket != null)
            {
                throw new InvalidOperationException("The virtual SoC power socket is already connected");
            }
            var endpoint = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
            try
            {
                endpoint.Connect(new UnixDomainSocketEndPoint(path));
            }
            catch
            {
                endpoint.Dispose();
                throw;
            }
            powerSocket = endpoint;
            resetController.ResetPinReleased += SendResetRelease;
            machine.MachineReset += OnMachineReset;
            UpdateSoCPower();
        }

        public void Dispose()
        {
            ports[0].OutputsChanged -= ObservePortA;
            pinControlA.OutputFunctionChanged -= ObservePinFunction;
            resetController.ResetPinReleased -= SendResetRelease;
            machine.MachineReset -= OnMachineReset;
            etmr1.DutyChanged -= ObserveBacklight;
            backlight?.Dispose();
            powerSocket?.Dispose();
            var endpoint = socket;
            socket = null;
            endpoint?.Dispose();
        }

        private void ObservePortA(uint _)
        {
            if(powerSocket != null)
            {
                UpdateSoCPower();
            }
            // In ALT2 the display follows the PWM duty, which has its own callback.
            if(backlight != null && !pinControlA.IsSelected(BacklightPin, BacklightFunction))
            {
                UpdateBacklight();
            }
        }

        private void ObservePinFunction(int pin)
        {
            if(pin == SoCPowerPin)
            {
                UpdateSoCPower();
            }
            else if(pin == BacklightPin)
            {
                UpdateBacklight();
            }
        }

        private void UpdateSoCPower()
        {
            // The original Ivi power sequence drives PA11 in both firmware banks.
            var high = GPIOHigh(SoCPowerPin);
            if(powerSocket != null && high != socPowerHigh)
            {
                socPowerHigh = high;
                SendPowerEvent(high ? (byte)1 : (byte)0);
            }
        }

        private void SendResetRelease() => SendPowerEvent(2);

        private void OnMachineReset(IMachine _)
        {
            // GPIO reset can drop PA11 even on POR. RESET_b has its own release event,
            // including when both reset causes coincide.
            if(!resetController.WasPinReset)
            {
                SendPowerEvent(3);
            }
        }

        private bool GPIOHigh(int pin) => pinControlA.IsSelected(pin, GPIOFunction) && ports[0].IsDrivingHigh(pin);

        private void ObserveBacklight(int channel, byte duty)
        {
            if(backlight != null && channel == BacklightChannel && pinControlA.IsSelected(BacklightPin, BacklightFunction))
            {
                backlight.Write(0, duty);
            }
        }

        private void UpdateBacklight()
        {
            if(backlight == null)
            {
                return;
            }
            // PA12 carries eTMR1 channel 6 when ALT2 is selected.
            var level = pinControlA.IsSelected(BacklightPin, BacklightFunction)
                ? etmr1.GetDuty(BacklightChannel) : GPIOHigh(BacklightPin) ? byte.MaxValue : (byte)0;
            backlight.Write(0, level);
        }

        private void SendPowerEvent(byte value)
        {
            try
            {
                powerSocket.Send(new[] { value });
            }
            catch(SocketException error)
            {
                this.Log(LogLevel.Error, "Could not report virtual SoC power transition: {0}", error.Message);
            }
        }

        private async Task ReceiveInputs(Socket endpoint)
        {
            var input = new byte[9];
            try
            {
                while(true)
                {
                    var count = await endpoint.ReceiveAsync(new ArraySegment<byte>(input), SocketFlags.None)
                        .ConfigureAwait(false);
                    if(count == 5 && (input[0] == AdcInput || input[0] == AdcPadInput))
                    {
                        QueueAnalogInput(input);
                        continue;
                    }
                    if(count is 4 or 8 && input[0] == VDDInput)
                    {
                        QueueVDDInput(input.AsSpan(0, count));
                        continue;
                    }
                    if(count != 3 || input[2] > GPIORelease)
                    {
                        continue;
                    }
                    var source = input[0];
                    var pin = input[1];
                    var level = input[2];
                    var high = level == 1;
                    if(source < ports.Length && pin < 32)
                    {
                        machine.LocalTimeSource.ExecuteInNearestSyncedState(_ =>
                        {
                            if(level == GPIORelease)
                            {
                                ports[source].ReleaseExternalInput(pin);
                            }
                            else
                            {
                                ports[source].OnGPIO(pin, high);
                            }
                        });
                    }
                    else if(level == GPIORelease)
                    {
                        continue;
                    }
                    else if(source == ResetInput && pin == 0)
                    {
                        machine.LocalTimeSource.ExecuteInNearestSyncedState(_ => resetController.SetResetPin(high));
                    }
                    else if(source == WakeupInput && pin < YuntuWakeupUnit.PinCount)
                    {
                        machine.LocalTimeSource.ExecuteInNearestSyncedState(_ => wakeup.OnGPIO(pin, high));
                    }
                    else if(source == PowerInput && high && pin == 0)
                    {
                        machine.LocalTimeSource.ExecuteInNearestSyncedState(_ => resetController.RequestPowerOnReset());
                    }
                    else if(source == PowerInput && high && pin == 1)
                    {
                        machine.LocalTimeSource.ExecuteInNearestSyncedState(_ => resetController.RequestLowVoltageReset());
                    }
                }
            }
            catch(ObjectDisposedException)
            {
            }
            catch(SocketException error)
            {
                if(socket == endpoint)
                {
                    this.Log(LogLevel.Error, "Virtual GPIO input stopped: {0}", error.Message);
                }
            }
        }

        private void QueueVDDInput(ReadOnlySpan<byte> input)
        {
            var millivolts = BinaryPrimitives.ReadUInt16LittleEndian(input[2..]);
            if(millivolts > YuntuPowerController.MaximumVDDMillivolts) return;
            if(input.Length == 4 && input[1] == 0)
            {
                machine.LocalTimeSource.ExecuteInNearestSyncedState(_ => power.SetVDDMillivolts(millivolts));
            }
            else if(input.Length == 8 && input[1] == 1)
            {
                var duration = BinaryPrimitives.ReadUInt32LittleEndian(input[4..]);
                if(duration == 0) return;
                machine.LocalTimeSource.ExecuteInNearestSyncedState(_ => power.RampVDDMillivolts(millivolts, duration));
            }
        }

        private void QueueAnalogInput(byte[] input)
        {
            var converter = input[1];
            var channel = input[2];
            var sample = (uint)(input[3] | (input[4] << 8));
            if(converter >= adcs.Length || channel >= YuntuADC.InputChannels || sample > YuntuADC.MaxSample)
            {
                return;
            }
            var adc = adcs[converter];
            if(input[0] == AdcPadInput)
            {
                if(!adc.HasPadInput(channel))
                {
                    this.Log(LogLevel.Warning, "ADC{0} channel {1} has no connected LQFP64 pad", converter, channel);
                    return;
                }
                machine.LocalTimeSource.ExecuteInNearestSyncedState(_ => adc.SetPadSample(channel, sample));
            }
            else
            {
                machine.LocalTimeSource.ExecuteInNearestSyncedState(_ => adc.SetSample(channel, sample));
            }
        }

        private readonly IMachine machine;
        private readonly YuntuResetController resetController;
        private readonly YuntuPowerController power;
        private readonly YuntuEnhancedTimer etmr1;
        private readonly YuntuWakeupUnit wakeup;
        private readonly YuntuPinControl pinControlA;
        private readonly YuntuGPIO[] ports;
        private readonly YuntuADC[] adcs;
        private Socket socket, powerSocket;
        private MemoryMappedViewAccessor backlight;
        private bool socPowerHigh;
        private const int SoCPowerPin = 11, BacklightPin = 12, BacklightChannel = 6;
        private const uint GPIOFunction = 1, BacklightFunction = 2;
        private const byte GPIORelease = 2;
        private const byte ResetInput = 5;
        private const byte AdcInput = 6;
        private const byte WakeupInput = 7;
        private const byte AdcPadInput = 8;
        private const byte PowerInput = 9;
        private const byte VDDInput = 10;
    }
}
