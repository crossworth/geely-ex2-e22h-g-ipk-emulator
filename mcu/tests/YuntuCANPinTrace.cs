using System;

namespace Antmicro.Renode
{
    internal sealed class YuntuCANPinTrace
    {
        internal uint Id { get; private set; }
        internal byte[] Data { get; private set; } = Array.Empty<byte>();
        internal string Error { get; private set; }
        internal bool IdentifierBit => index is >= 1 and <= 11 && run != 5;

        // Accept one sampled TXD bit. Only the recessive delimiter of a valid frame permits ACK.
        internal bool Push(bool high)
        {
            if(Error != null || complete) return false;

            // Even the last CRC bit can require a complementary bit before the delimiter.
            if(run == 5)
            {
                if(high == previous) return Fail("missing complementary stuff bit");
                previous = high;
                run = 1;
                return false;
            }

            var payloadEnd = HeaderBits + Data.Length * 8;
            if(index == payloadEnd + 15)
            {
                if(!high) return Fail("dominant CRC delimiter");
                if(crc != 0) return Fail("CRC-15 mismatch");
                complete = true;
                return true;
            }

            run = high == previous ? run + 1 : 1;
            previous = high;
            // Include the received CRC sequence. A valid de-stuffed codeword leaves a zero remainder.
            var feedback = high != ((crc & 0x4000) != 0);
            crc = ((crc << 1) & 0x7fff) ^ (feedback ? 0x4599 : 0);
            var bit = high ? 1 : 0;
            switch(index)
            {
                case 0:
                    if(high) return Fail("recessive SOF");
                    break;
                case <= 11:
                    Id = (Id << 1) | (uint)bit;
                    break;
                case 12:
                    if(high) return Fail("expected a data frame, RTR or SRR is recessive");
                    break;
                case 13:
                    if(high) return Fail("expected an 11-bit identifier, IDE is recessive");
                    break;
                case 14:
                    if(high) return Fail("expected a classic frame, r0 is recessive");
                    break;
                case < HeaderBits:
                    dlc = (dlc << 1) | bit;
                    if(index == HeaderBits - 1)
                    {
                        if(dlc > 8) return Fail($"unsupported classic DLC {dlc}");
                        Data = new byte[dlc];
                    }
                    break;
                default:
                    if(index < payloadEnd)
                    {
                        var offset = (index - HeaderBits) / 8;
                        Data[offset] = (byte)((Data[offset] << 1) | bit);
                    }
                    break;
            }
            index++;
            return false;
        }

        private bool Fail(string reason)
        {
            Error = $"CAN0 TXD at de-stuffed bit {index}: {reason}";
            return false;
        }

        private const int HeaderBits = 19;
        private int index, run, crc, dlc;
        private bool previous, complete;
    }
}
