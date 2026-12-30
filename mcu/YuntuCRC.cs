using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Utilities;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    public sealed class YuntuCRC : IDoubleWordPeripheral, IWordPeripheral, IBytePeripheral, IKnownSize
    {
        public YuntuCRC(YuntuIPC clocks, int clockIndex)
        {
            this.clocks = clocks;
            this.clockIndex = clockIndex;
            clocks.Connect(clockIndex, null, Reset);
        }

        public long Size => 0x10;

        public void Reset() => control = seed = remainder = 0;

        public uint ReadDoubleWord(long offset)
        {
            clocks.CheckGuestBusClockAccess(this, clockIndex);
            switch(offset)
            {
                case Control: return control;
                case Init: return seed;
                case Result: return ReadResult();
                default: return 0;
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            clocks.CheckGuestBusClockAccess(this, clockIndex);
            if(clocks.FastBusFrequency(clockIndex) == 0)
            {
                return;
            }
            switch(offset)
            {
                case Control: control = value & ControlMask; break;
                case Init: seed = remainder = value; break;
                case Data: Append(value, doubleWordInput); break;
            }
        }

        public ushort ReadWord(long offset) => (ushort)(ReadDoubleWord(offset & ~3L) >> LaneShift(offset));
        public byte ReadByte(long offset) => (byte)(ReadDoubleWord(offset & ~3L) >> LaneShift(offset));

        public void WriteWord(long offset, ushort value) => WriteSubword(offset, value, ushort.MaxValue, wordInput);
        public void WriteByte(long offset, byte value) => WriteSubword(offset, value, byte.MaxValue, byteInput);

        private void WriteSubword(long offset, uint value, uint mask, byte[] input)
        {
            var aligned = offset & ~3L;
            if(aligned == Data)
            {
                clocks.CheckGuestBusClockAccess(this, clockIndex);
                if(offset == Data && clocks.FastBusFrequency(clockIndex) != 0)
                {
                    Append(value, input);
                }
                return;
            }
            var shift = LaneShift(offset);
            WriteDoubleWord(aligned, (ReadDoubleWord(aligned) & ~(mask << shift)) | (value << shift));
        }

        private void Append(uint value, byte[] input)
        {
            var engine = Engine;
            if(engine == null)
            {
                return;
            }
            // The bus transfer size selects the data width. The CRC shifts in its high byte first.
            for(var i = 0; i < input.Length; i++)
            {
                var next = (byte)(value >> (8 * (input.Length - 1 - i)));
                input[i] = (control & SwapInput) != 0 ? BitHelper.ReverseBits(next) : next;
            }
            engine.RawValue = remainder;
            engine.Update(input);
            remainder = engine.RawValue;
        }

        private uint ReadResult()
        {
            var engine = Engine;
            if(engine == null)
            {
                return 0;
            }
            var width = engine.Config.Width;
            var shift = 32 - width;
            var mask = uint.MaxValue >> shift;
            var value = remainder & mask;
            if(width >= 16 && (control & SwapOutput) != 0)
            {
                value = BitHelper.ReverseBits(value) >> shift;
            }
            return (control & InvertOutput) != 0 ? value ^ mask : value;
        }

        private CRCEngine Engine => engines[control & ModeMask];

        private static int LaneShift(long offset) => 8 * (int)(offset & 3);

        private const int Control = 0, Init = 4, Data = 8, Result = 0xc;
        private const uint ModeMask = 3, SwapInput = 0x10, SwapOutput = 0x20, InvertOutput = 0x40;
        private const uint ControlMask = ModeMask | SwapInput | SwapOutput | InvertOutput;
        private readonly YuntuIPC clocks;
        private readonly int clockIndex;
        private readonly CRCEngine[] engines =
        {
            new CRCEngine(0x3, 4, reflectInput: false, reflectOutput: false),
            new CRCEngine(CRCPolynomial.CRC16_CCITT, reflectInput: false, reflectOutput: false),
            new CRCEngine(CRCPolynomial.CRC32, reflectInput: false, reflectOutput: false),
            null,
        };
        private readonly byte[] byteInput = new byte[1], wordInput = new byte[2], doubleWordInput = new byte[4];
        private uint control, seed, remainder;
    }
}
