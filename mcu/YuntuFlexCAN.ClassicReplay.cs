namespace Antmicro.Renode.Peripherals.CAN
{
    public sealed partial class YuntuFlexCAN
    {
        private static (ReceiveError Error, int DetectionBit)? DetectClassicReplayError(byte[] bits, int crcDelimiter)
        {
            const int crcWidth = 15;
            const int crcPolynomial = 0x4599;
            const int crcMask = (1 << crcWidth) - 1;
            const int ackDelimiterOffset = 2;
            const int checkedEndOfFrameBits = 6;

            var remainder = 0;
            var run = 0;
            var lastDataBit = 0;
            byte previous = 1;
            for(var index = 0; index < crcDelimiter; index++)
            {
                var level = bits[index];
                if(run == 5)
                {
                    if(level == previous)
                    {
                        return (ReceiveError.Stuff, index);
                    }
                    run = 1;
                    previous = level;
                    continue;
                }

                run = level == previous ? run + 1 : 1;
                previous = level;
                lastDataBit = index;
                var feedback = level ^ (remainder >> (crcWidth - 1));
                remainder = (remainder << 1) & crcMask;
                if(feedback != 0)
                {
                    remainder ^= crcPolynomial;
                }
            }

            var ackDelimiter = crcDelimiter + ackDelimiterOffset;
            if(bits[crcDelimiter] == 0)
            {
                return (ReceiveError.Form, crcDelimiter);
            }
            if(bits[ackDelimiter] == 0)
            {
                return (ReceiveError.Form, ackDelimiter);
            }
            // The valid de-stuffed message and its received CRC leave a zero remainder.
            if(remainder != 0)
            {
                return (ReceiveError.CRC, lastDataBit);
            }
            for(var index = ackDelimiter + 1; index <= ackDelimiter + checkedEndOfFrameBits; index++)
            {
                if(bits[index] == 0)
                {
                    return (ReceiveError.Form, index);
                }
            }
            return null;
        }
    }
}
