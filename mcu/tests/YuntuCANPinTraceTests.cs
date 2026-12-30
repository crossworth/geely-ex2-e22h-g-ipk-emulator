using System;
using System.Linq;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;

namespace Antmicro.Renode
{
    public static class YuntuCANPinTraceTests
    {
        public static void CheckYuntuCANPinTrace(this IMachine machine)
        {
            Environment.ExitCode = 1;
            Check(0, Array.Empty<byte>());
            Check(0x7ff, new byte[] { 0, 0xff, 0x55, 0xaa, 0x81, 0x42, 0x24, 0x18 });
            // CRC 0x1460 ends in five zeros and 0x261f in five ones.
            Check(0x123, new byte[] { 0x08 });
            var stuff = Check(0x123, new byte[] { 0x25 });
            stuff[^11] = true;
            Reject(stuff, "incorrect terminal stuff bit");
            var payload = new byte[] { 0xa5 };
            // 123#A5, CRC-15 0x040c, including both stuff bits and the CRC delimiter.
            const string vector = "000100100011000001011010010100001000001011001";
            var known = Check(0x123, payload);
            if(!known.Take(known.Length - 9).SequenceEqual(vector.Select(bit => bit == '1')))
                throw new RecoverableException("123#A5 disagrees with the expected wire bits");
            Reject(YuntuCANWire.Classic(0x123, payload, corruptCRC: true), "corrupt CRC");
            var form = YuntuCANWire.Classic(0x123, payload);
            form[^10] = false;
            Reject(form, "dominant CRC delimiter");
            Console.WriteLine("CAN pin trace validates standard data frames, terminal stuffing, CRC and delimiter");
            Environment.ExitCode = 0;
        }

        private static bool[] Check(uint id, byte[] data)
        {
            var bits = YuntuCANWire.Classic(id, data);
            var trace = new YuntuCANPinTrace();
            var delimiter = bits.Length - 10;
            for(var i = 0; i <= delimiter; i++)
            {
                if(trace.Push(bits[i]) != (i == delimiter) || trace.Error != null)
                    throw new RecoverableException($"CAN {id:X3} unexpected decoder state at bit {i}: {trace.Error}");
            }
            if(trace.Id != id || !data.SequenceEqual(trace.Data))
                throw new RecoverableException($"CAN {id:X3} decoded identifier or data mismatch");
            return bits;
        }

        private static void Reject(bool[] bits, string cause)
        {
            var trace = new YuntuCANPinTrace();
            for(var i = 0; i <= bits.Length - 10; i++)
            {
                if(trace.Push(bits[i])) throw new RecoverableException($"CAN pin trace accepted {cause}");
                if(trace.Error != null) return;
            }
            throw new RecoverableException($"CAN pin trace did not report {cause}");
        }
    }
}
