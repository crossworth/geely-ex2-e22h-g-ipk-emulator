using System;
using System.Collections.Generic;
using System.Linq;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    public static class YuntuUCOMWireTests
    {
        public static void CheckYuntuUCOMWire(this IMachine machine)
        {
            Environment.ExitCode = 1;
            const uint alt5 = 5;
            ((CortexM)machine["sysbus.cpu"]).IsHalted = true;
            var port = (YuntuGPIO)machine["sysbus.gpioc"];
            const ulong muxPC15 = 0x4001403c;
            machine.SystemBus.WriteDoubleWord(muxPC15, alt5 << 8);
            port.SetPeripheralDrive(1u << 15, alt5, true);
            var bytes = new List<byte>();
            var start = machine.ClockSource.CurrentValue.Ticks;
            ulong bits = 0;
            using(var wire = new YuntuUCOMWire(machine, bytes.Add))
            {
                Send(0x00);
                Send(0xa5);
                Send(0xff);
                Check("back-to-back 8N1 frames", 0, 0xa5, 0xff);

                Drive(false, 10); // Start, eight zero data bits and an invalid low stop bit.
                Drive(true, 2);
                Check("invalid stop bit", 0, 0xa5, 0xff);

                // Release a driven low without a rising edge, then restore high before the stop bit.
                Drive(false, 5);
                Drive(null, 1);
                Drive(true, 5);
                Check("released TX midway through a byte", 0, 0xa5, 0xff);

                Drive(false, 1);
                Drive(true, 3);
                machine.SystemBus.WriteDoubleWord(muxPC15, 0);
                Drive(true, 1);
                machine.SystemBus.WriteDoubleWord(muxPC15, alt5 << 8);
                Drive(true, 5);
                Check("PC15 remux between high data bits", 0, 0xa5, 0xff);

                // The short pulse ends before the start sample. Its pending stop callback
                // will run during the next valid byte.
                port.SetPeripheralDrive(1u << 15, alt5, false);
                EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(1_000));
                Drive(true, 1);
                Send(0x36);
                Check("recovery after a false start", 0, 0xa5, 0xff, 0x36);
                Drive(false, 5);
            }
            Drive(true, 6);
            Send(0x69);
            Check("pending and new frames after disposal", 0, 0xa5, 0xff, 0x36);
            Console.WriteLine("PC15 UCOM decodes continuous 8N1 and discards invalid, released and disposed frames");
            Environment.ExitCode = 0;

            void Send(byte value)
            {
                Drive(false, 1);
                for(var bit = 0; bit < 8; bit++) Drive((value & (1 << bit)) != 0, 1);
                Drive(true, 1);
            }

            void Drive(bool? high, ulong count)
            {
                const ulong clock = 120_000_000, cyclesPerBit = 1042;
                port.SetPeripheralDrive(1u << 15, alt5, high);
                bits += count;
                // Round the absolute boundary so timing error cannot accumulate across frames.
                var end = start + (bits * cyclesPerBit * TimeInterval.TicksPerSecond + clock - 1) / clock;
                EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(end - machine.ClockSource.CurrentValue.Ticks));
            }

            void Check(string phase, params byte[] expected)
            {
                if(!bytes.SequenceEqual(expected))
                {
                    throw new RecoverableException($"PC15 {phase}: expected {Convert.ToHexString(expected)}, got {Convert.ToHexString(bytes.ToArray())}");
                }
            }
        }
    }
}
