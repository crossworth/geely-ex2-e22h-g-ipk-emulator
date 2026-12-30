using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    // The SoC sees PC15, including gaps when the MCU stops driving the pad.
    internal sealed class YuntuUCOMWire : IDisposable
    {
        public YuntuUCOMWire(IMachine machine, Action<byte> receive)
        {
            this.machine = machine;
            this.receive = receive;
            port = (YuntuGPIO)machine["sysbus.gpioc"];
            mux = (YuntuPinControl)machine["sysbus.pctrlc"];
            level = ReadPin();
            port.OutputsChanged += Observe;
            port.DrivenLowChanged += Observe;
            mux.OutputFunctionChanged += ObserveMux;
        }

        public bool Receiving => sample >= 0;

        public void Dispose()
        {
            port.OutputsChanged -= Observe;
            port.DrivenLowChanged -= Observe;
            mux.OutputFunctionChanged -= ObserveMux;
            sample = -1;
        }

        private bool? ReadPin()
        {
            if(!mux.IsSelected(TX, 5)) return null;
            if(port.IsDrivingLow(TX)) return false;
            return port.IsDrivingHigh(TX) ? true : null;
        }

        private void ObserveMux(int pin)
        {
            if(pin == TX) Observe(0);
        }

        private void Observe(uint _)
        {
            var next = ReadPin();
            if(next == level) return;
            var now = machine.ClockSource.CurrentValue.Ticks;
            SampleUntil(now);
            if(!next.HasValue)
            {
                sample = -1;
            }
            else if(!Receiving && level == true && next == false)
            {
                start = now;
                value = 0;
                sample = 0;
                machine.ScheduleAction(StopCenter, OnStop);
            }
            level = next;
        }

        private void OnStop(TimeInterval _) => SampleUntil(machine.ClockSource.CurrentValue.Ticks);

        private void SampleUntil(ulong now)
        {
            // Account for the stable run before each edge. Only the last sample needs a
            // callback, and an old callback cannot advance a new word past its own time.
            while(Receiving && now - start >= Center(sample))
            {
                if(sample == 9)
                {
                    sample = -1;
                    if(level == true) receive(value);
                    return;
                }
                if(sample == 0)
                {
                    if(level != false)
                    {
                        sample = -1;
                        return;
                    }
                }
                else if(level == true)
                {
                    value |= (byte)(1 << (sample - 1));
                }
                sample++;
            }
        }

        // Sample 8N1 at the original UART rate, 120 MHz divided by 1042.
        private static ulong Center(int bit)
            => ((ulong)(2 * bit + 1) * 1042 * TimeInterval.TicksPerSecond + 120_000_000) / 240_000_000;

        private const int TX = 15;
        private static readonly TimeInterval StopCenter = TimeInterval.FromNanoseconds(Center(9));
        private readonly IMachine machine;
        private readonly YuntuGPIO port;
        private readonly YuntuPinControl mux;
        private readonly Action<byte> receive;
        private bool? level;
        private ulong start;
        private int sample = -1;
        private byte value;
    }
}
