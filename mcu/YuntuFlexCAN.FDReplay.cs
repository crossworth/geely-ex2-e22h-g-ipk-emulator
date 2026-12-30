using System.Numerics;
using Antmicro.Renode.Core.CAN;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.CAN
{
    public sealed partial class YuntuFlexCAN
    {
        private void SendProtocolExceptionOnWire(ReplayReceiveError replay)
        {
            InterruptRecoveryIdle();
            var wakeFrame = ObserveExternalWakeUpActivity();
            var start = machine.ClockSource.CurrentValue;
            var release = SocketBitTime(replay.NominalBits + AfterAckBits + 1 + IntermissionBits);
            var recessive = SocketBitTime(RecessiveSequenceBits);
            replayRecessiveTailAt = start + release - recessive;
            UpdateBusIntegration();

            var (bit, tail, _) = NominalBitTiming;
            var timing = new BitTiming(ProtocolEngineClock, bit);
            if(wakeFrame || !CanReceiveOnWire || !ReceptionPinSelected || !FlexibleDataRateEnabled || !UseISOCanFD
                || !timing.MatchesRate(SocketBitRate))
            {
                machine.ScheduleAction(release, _ => EndIntermission(recessive));
                return;
            }

            externalBusState = ExternalBusState.Receiving;
            StartFrameCounter();
            var generation = wireReceptionGeneration;
            var detection = timing.DurationCycles(timing.BitCycles(replay.DetectionBit) + bit - tail);
            machine.ScheduleAction(detection, _ =>
            {
                if(generation == wireReceptionGeneration && CanReceiveOnWire && ReceptionPinSelected)
                {
                    externalBusState = ExternalBusState.Finishing;
                    if(ProtocolExceptionEnabled)
                    {
                        // ISO 11898-1 requires a silent transition to bus reintegration.
                        busIntegrationPending = true;
                        ClearBusIntegrationWindow();
                        UpdateBusIntegration();
                    }
                    else
                    {
                        if(!ListenOnly && !TransmissionErrorPassive)
                        {
                            release = SocketBitTime(replay.ErrorFlagBit + ErrorFrameBits + IntermissionBits);
                            replayRecessiveTailAt = start + release - recessive;
                        }
                        ReportReceiveError(ReceiveError.Form);
                    }
                }
                machine.ScheduleAction(release - detection, __ => EndIntermission(recessive));
            });
        }

        private static ReplayReceiveError BuildFDReplayError(CANMessageFrame frame, string error)
        {
            if(error == "reserved")
            {
                if(frame.BitRateSwitch)
                {
                    throw new RecoverableException("The reserved-bit replay requires nominal-rate CAN FD");
                }

                // The synthetic peer presents a recessive res after FDF. The remaining nominal-rate
                // activity uses the encoded frame length and ends with a recessive idle sequence.
                var (peerNominal, _, _, _, _, reservedBit) = EncodeFDFrame(frame, iso: true);
                return new ReplayReceiveError(ReceiveError.Form, reservedBit, reservedBit + 1, peerNominal, ProtocolException: true);
            }

            var bits = new byte[MaximumFDWireBits];
            var (nominal, fast, _, _, crcStart, _) = EncodeFDFrame(frame, iso: true, bits);
            var crcDelimiter = nominal + fast - 1;
            var crc = new FDReceiveCRC(frame.Data.Length);
            switch(error)
            {
                case "crc":
                    bits[crcDelimiter - 1] ^= 1;
                    bits[crcDelimiter + 1] = 0; // An independent synthetic peer supplies ACK.
                    break;
                case "count":
                    CorruptFDReplayStuffCount(bits, crcStart, crc);
                    bits[crcDelimiter + 1] = 0;
                    break;
                case "form":
                    bits[crcDelimiter] = 0;
                    break;
                case "fixed-stuff":
                    bits[crcStart] ^= 1;
                    break;
                case "stuff":
                    var first = ReadFDReplayData(bits, crcStart, fast == 0 ? 0 : nominal, crc).FirstStuffBit;
                    if(first < 0)
                    {
                        throw new RecoverableException("The frame has no dynamic stuff bit in the selected replay phase");
                    }
                    bits[first] ^= 1;
                    break;
                default:
                    throw new RecoverableException("Expected a CAN FD replay mutation: crc, count, form, fixed-stuff, stuff or reserved");
            }

            if(DetectFDReplayError(bits, crcStart, crcDelimiter, crc) is not { } detected)
            {
                throw new RecoverableException("The CAN FD replay mutation did not produce a wire error");
            }
            // CRC and stuff-count errors signal after three nominal bits following the CRC delimiter.
            var errorFlagBit = detected.Error == ReceiveError.CRC ? nominal + fast + 3 : detected.DetectionBit + 1;
            return new ReplayReceiveError(detected.Error, detected.DetectionBit, errorFlagBit, nominal, fast);
        }

        private static void CorruptFDReplayStuffCount(byte[] bits, int crcStart, FDReceiveCRC crc)
        {
            var data = ReadFDReplayData(bits, crcStart, 0, crc);
            var wrongCount = (data.StuffCount + 1) & 7;
            var gray = (uint)(wrongCount ^ (wrongCount >> 1));
            var countField = (gray << 1) | ((uint)BitOperations.PopCount(gray) & 1);
            var remainder = data.Remainder;
            for(var bit = FDStuffCountWidth - 1; bit >= 0; bit--)
            {
                remainder = crc.Append(remainder, (countField >> bit) & 1);
            }

            // Keep parity, CRC and fixed stuffing valid so the receiver must check the transmitted count.
            var field = (countField << crc.Width) | remainder;
            var width = FDStuffCountWidth + crc.Width;
            var index = crcStart;
            for(var bit = 0; bit < width; bit++)
            {
                if(bit % FDCRCStuffInterval == 0)
                {
                    bits[index] = (byte)(bits[index - 1] ^ 1);
                    index++;
                }
                bits[index++] = (byte)((field >> (width - bit - 1)) & 1);
            }
        }

        private static (ReceiveError Error, int DetectionBit)? DetectFDReplayError(
            byte[] bits, int crcStart, int crcDelimiter, FDReceiveCRC crc)
        {
            var data = ReadFDReplayData(bits, crcStart, 0, crc);
            if(data.ErrorBit >= 0)
            {
                return (ReceiveError.Stuff, data.ErrorBit);
            }

            var remainder = data.Remainder;
            uint countField = 0;
            var index = crcStart;
            for(var bit = 0; bit < FDStuffCountWidth + crc.Width; bit++)
            {
                if(bit % FDCRCStuffInterval == 0)
                {
                    if(bits[index] == bits[index - 1])
                    {
                        return (ReceiveError.Form, index);
                    }
                    index++;
                }
                var level = bits[index++];
                if(bit < FDStuffCountWidth)
                {
                    countField = (countField << 1) | level;
                }
                remainder = crc.Append(remainder, level);
            }

            if(bits[crcDelimiter] == 0)
            {
                return (ReceiveError.Form, crcDelimiter);
            }
            var gray = countField >> 1;
            var count = gray ^ (gray >> 1) ^ (gray >> 2);
            var parity = BitOperations.PopCount(countField) & 1;
            return remainder != 0 || parity != 0 || count != (data.StuffCount & 7)
                ? (ReceiveError.CRC, crcDelimiter)
                : null;
        }

        private static (int FirstStuffBit, int StuffCount, int ErrorBit, uint Remainder) ReadFDReplayData(
            byte[] bits, int end, int stuffSearchStart, FDReceiveCRC crc)
        {
            var remainder = crc.Initial;
            var firstStuffBit = -1;
            var stuffCount = 0;
            var run = 0;
            byte previous = 1;
            for(var index = 0; index < end; index++)
            {
                var level = bits[index];
                if(run == 5)
                {
                    if(level == previous)
                    {
                        return (firstStuffBit, stuffCount, index, remainder);
                    }
                    stuffCount++;
                    if(firstStuffBit < 0 && index >= stuffSearchStart)
                    {
                        firstStuffBit = index;
                    }
                }
                run = level == previous ? run + 1 : 1;
                previous = level;
                remainder = crc.Append(remainder, level);
            }
            return (firstStuffBit, stuffCount, -1, remainder);
        }

        private const int FDCRCStuffInterval = 4;
        private const int FDStuffCountWidth = 4;

        private readonly struct FDReceiveCRC
        {
            public FDReceiveCRC(int payloadLength, bool iso = true)
            {
                Width = payloadLength <= 16 ? 17 : 21;
                polynomial = Width == 17 ? 0x1685Bu : 0x102899u;
                topBit = 1u << (Width - 1);
                Initial = iso ? topBit : 0;
                mask = (topBit << 1) - 1;
            }

            public uint Append(uint remainder, uint bit)
            {
                var feedback = ((remainder & topBit) != 0) ^ (bit != 0);
                remainder = (remainder << 1) & mask;
                return feedback ? remainder ^ polynomial : remainder;
            }

            public readonly int Width;
            public readonly uint Initial;

            private readonly uint topBit, mask, polynomial;
        }
    }
}
