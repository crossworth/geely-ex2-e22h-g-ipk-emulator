using System;
using System.Collections.Generic;
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    internal static class YuntuCANWire
    {
        internal static bool[] Classic(uint id, byte[] payload, bool extended = false, bool remote = false,
            int dlc = -1, bool corruptCRC = false)
        {
            if(id > (extended ? 0x1fffffffu : 0x7ffu)) throw new ArgumentOutOfRangeException(nameof(id));
            if(dlc == -1) dlc = payload.Length;
            if(dlc < 0 || dlc > 15 || (!remote && payload.Length != Math.Min(8, dlc)))
            {
                throw new ArgumentOutOfRangeException(nameof(dlc));
            }

            var frame = new List<bool> { false }; // SOF
            Append(extended ? id >> 18 : id, 11);
            if(extended)
            {
                Append(3, 2); // SRR and IDE
                Append(id, 18);
            }
            frame.Add(remote);
            Append(0, 2); // IDE and r0 for standard frames, r1 and r0 for extended frames.
            Append((uint)dlc, 4);
            if(!remote)
            {
                foreach(var value in payload) Append(value, 8);
            }

            uint crc = 0;
            foreach(var bit in frame)
            {
                var feedback = bit != ((crc & 0x4000) != 0);
                crc = (crc << 1) & 0x7fff;
                if(feedback) crc ^= 0x4599;
            }
            Append(corruptCRC ? crc ^ 1u : crc, 15);

            var wire = new List<bool>();
            var run = 0;
            foreach(var bit in frame)
            {
                run = run > 0 && wire[wire.Count - 1] == bit ? run + 1 : 1;
                wire.Add(bit);
                if(run == 5)
                {
                    wire.Add(!bit);
                    run = 1;
                }
            }
            // The peer releases TXD for the CRC delimiter, ACK slot, ACK delimiter and EOF.
            for(var i = 0; i < 10; i++) wire.Add(true);
            return wire.ToArray();

            void Append(uint value, int width)
            {
                for(var shift = width - 1; shift >= 0; shift--) frame.Add((value & (1u << shift)) != 0);
            }
        }

        internal static void Send(IMachine machine, YuntuGPIO port, int pin, bool[] bits, ulong bitNanoseconds = 2_000)
        {
            if(bitNanoseconds == 0) throw new ArgumentOutOfRangeException(nameof(bitNanoseconds));
            port.OnGPIO(pin, true);
            var previous = true;
            ulong elapsed = 0;
            foreach(var level in bits)
            {
                if(level != previous)
                {
                    machine.ScheduleAction(TimeInterval.FromNanoseconds(elapsed), _ => port.OnGPIO(pin, level));
                    previous = level;
                }
                elapsed += bitNanoseconds;
            }
            EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromNanoseconds(elapsed));
        }
    }
}
