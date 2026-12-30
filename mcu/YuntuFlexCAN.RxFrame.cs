using System;
using Antmicro.Renode.Core.CAN;

namespace Antmicro.Renode.Peripherals.CAN
{
    public sealed partial class YuntuFlexCAN
    {
        private sealed class WireReceiver
        {
            public WireReceiver(bool fdEnabled, bool iso)
            {
                this.fdEnabled = fdEnabled;
                this.iso = iso;
            }

            public ReceiveError? Error { get; private set; }
            public CANMessageFrame Frame { get; private set; }
            public bool FD { get; private set; }
            public bool BitRateSwitch { get; private set; }
            public bool ProtocolException { get; private set; }
            public bool ArbitrationBit => position > 0 && position < FormatIndex && run != 5;
            public bool ArbitrationComplete => position >= FormatIndex;
            public bool ReservedNext => FD && position == FormatIndex + 1 && run != 5;
            public bool CRCNext => data != null && position == crcStart && (FD ? crcWireBits == 0 : run != 5);

            public bool Push(bool high)
            {
                var bit = high ? 1u : 0u;
                if(FD && data != null && position >= crcStart)
                {
                    return ReadFDCRC(bit);
                }

                // FD includes dynamic stuff bits in the CRC. Its width is unknown until DLC.
                if(fdEnabled && data == null)
                {
                    header = (header << 1) | bit;
                    headerBits++;
                }
                else if(FD)
                {
                    remainder = fdCRC.Append(remainder, bit);
                }

                var stuff = run == 5;
                if(stuff && high == previous) return Fail(ReceiveError.Stuff);
                run = high == previous ? run + 1 : 1;
                previous = high;
                if(stuff)
                {
                    stuffCount++;
                }
                else
                {
                    if(!FD)
                    {
                        var feedback = bit ^ (remainder >> (ClassicCRCWidth - 1));
                        remainder = (remainder << 1) & 0x7fff;
                        if(feedback != 0) remainder ^= 0x4599;
                    }
                    ReadBit(bit);
                    if(ProtocolException) return Fail(ReceiveError.Form);
                }

                // A run ending on the last CRC bit still requires its stuff bit.
                if(FD || data == null || position != crcStart + ClassicCRCWidth || run == 5) return false;
                if(remainder != 0) return Fail(ReceiveError.CRC);
                Frame = dlc > 8 ? new ClassicFrameWithRawDLC(id, data, extended, remote, dlc)
                    : new CANMessageFrame(id, data, extendedFormat: extended, remoteFrame: remote);
                return true;
            }

            private void ReadBit(uint bit)
            {
                // Zero-based positions in the de-stuffed frame, starting at SOF.
                var index = position++;
                if(index is >= 1 and <= 11 || (extended && index is >= 14 and <= 31))
                {
                    id = (id << 1) | bit;
                }
                else if(index == 12 || (extended && index == 32))
                {
                    // For an extended identifier the first candidate was SRR.
                    remote = bit != 0;
                }
                else if(index == 13)
                {
                    extended = bit != 0;
                }
                else if(index == FormatIndex && fdEnabled && bit != 0)
                {
                    FD = true;
                    remote = false; // RRS replaces RTR in FD frames.
                }
                else if(FD && index == FormatIndex + 1) ProtocolException = bit != 0;
                else if(FD && index == FormatIndex + 2) BitRateSwitch = bit != 0;
                else if(FD && index == FormatIndex + 3) errorPassive = bit != 0;

                var payloadStart = FD ? FormatIndex + 8 : extended ? 39 : 19;
                if(index >= payloadStart - 4 && index < payloadStart)
                {
                    dlc = (byte)((dlc << 1) | (int)bit);
                    if(position != payloadStart) return;

                    // Remote frames retain the requested length but carry no data bits.
                    data = new byte[FD ? (int)DataLengthCodeToPacketLength(dlc) : Math.Min((int)dlc, 8)];
                    crcStart = payloadStart + (remote ? 0 : data.Length * 8);
                    if(FD)
                    {
                        // Even the stuffed extended header fits in 64 bits (41 data bits).
                        fdCRC = new FDReceiveCRC(data.Length, iso);
                        remainder = fdCRC.Initial;
                        for(var shift = headerBits - 1; shift >= 0; shift--)
                        {
                            remainder = fdCRC.Append(remainder, (uint)((header >> shift) & 1));
                        }
                    }
                }
                else if(index >= payloadStart && index < crcStart)
                {
                    var octet = (index - payloadStart) / 8;
                    data[octet] = (byte)((data[octet] << 1) | (int)bit);
                }
            }

            private bool ReadFDCRC(uint bit)
            {
                // Each group begins with a complementary bit, including the first group.
                var fixedStuff = crcWireBits++ % (FDCRCStuffInterval + 1) == 0;
                var same = previous == (bit != 0);
                previous = bit != 0;
                if(fixedStuff) return same && Fail(ReceiveError.Form);

                var countWidth = iso ? FDStuffCountWidth : 0;
                if(position < crcStart + countWidth) countField = (countField << 1) | bit;
                remainder = fdCRC.Append(remainder, bit);
                position++;
                if(position != crcStart + countWidth + fdCRC.Width) return false;
                if(iso)
                {
                    var count = stuffCount & 7;
                    var gray = count ^ (count >> 1);
                    var parity = (gray ^ (gray >> 1) ^ (gray >> 2)) & 1;
                    if(countField != ((gray << 1) | parity)) return Fail(ReceiveError.CRC);
                }
                if(remainder != 0) return Fail(ReceiveError.CRC);
                var frame = new CANMessageFrame(id, data, extendedFormat: extended, fdFormat: true, bitRateSwitch: BitRateSwitch);
                Frame = errorPassive ? new ErrorPassiveFDFrame(frame, BitRateSwitch) : frame;
                return true;
            }

            private bool Fail(ReceiveError error)
            {
                Error = error;
                return true;
            }

            private int FormatIndex => extended ? 33 : 14;
            private const int ClassicCRCWidth = 15;
            private readonly bool fdEnabled, iso;
            private FDReceiveCRC fdCRC;
            private ulong header;
            private int position, crcStart, run, headerBits, crcWireBits;
            private bool previous, extended, remote, errorPassive;
            private uint id, remainder, stuffCount, countField;
            private byte dlc;
            private byte[] data;
        }
    }
}
