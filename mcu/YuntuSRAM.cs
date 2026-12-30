using System;
using System.Collections.Generic;
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.Miscellaneous;

namespace Antmicro.Renode.Peripherals.Memory
{
    public sealed class YuntuSRAM : IMapped, IMemory, IHasDelayedInvalidationContext, IDisposable
    {
        public YuntuSRAM(IMachine machine, YuntuEMU emu)
        {
            this.machine = machine;
            this.emu = emu;
        }

        public long Size => YuntuEMU.SramSize;
        public IEnumerable<IMappedSegment> MappedSegments => memory.MappedSegments;

        public void Reset() => memory.Reset();
        public void Dispose() => memory.Dispose();
        public DelayedInvalidationContext EnterDelayedInvalidationContext() => new DelayedInvalidationContext(this);
        public void SetDelayedInvalidation(bool value) => delayedInvalidation = value;

        public byte ReadByte(long offset) => (byte)(memory.ReadByte(offset) ^ ErrorMask(offset, 1));
        public ushort ReadWord(long offset) => (ushort)(memory.ReadWord(offset) ^ ErrorMask(offset, 2));
        public uint ReadDoubleWord(long offset) => (uint)(memory.ReadDoubleWord(offset) ^ ErrorMask(offset, 4));
        public ulong ReadQuadWord(long offset) => memory.ReadQuadWord(offset) ^ ErrorMask(offset, 8);

        public byte[] ReadBytes(long offset, int count, IPeripheral context = null)
        {
            var result = memory.ReadBytes(offset, count, context);
            if(!emu.InjectionActive || offset < 0 || count > Size - offset)
            {
                return result;
            }
            for(var index = 0; index < count;)
            {
                var length = Math.Min(count - index, 4 - (int)((offset + index) & 3));
                var mask = ErrorMask(offset + index, length);
                for(var lane = 0; lane < length; lane++)
                {
                    result[index + lane] ^= (byte)(mask >> (lane * 8));
                }
                index += length;
            }
            return result;
        }

        public void WriteByte(long offset, byte value)
        {
            memory.WriteByte(offset, value);
            InvalidateCode(offset, 1);
        }

        public void WriteWord(long offset, ushort value)
        {
            memory.WriteWord(offset, value);
            InvalidateCode(offset, 2);
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            memory.WriteDoubleWord(offset, value);
            InvalidateCode(offset, 4);
        }

        public void WriteQuadWord(long offset, ulong value)
        {
            memory.WriteQuadWord(offset, value);
            InvalidateCode(offset, 8);
        }

        public void WriteBytes(long offset, byte[] array, int index, int count, IPeripheral context = null)
        {
            memory.WriteBytes(offset, array, index, count, context);
            InvalidateCode(offset, count);
        }

        private ulong ErrorMask(long offset, int count)
        {
            if(!emu.InjectionActive || offset < 0 || count > Size - offset)
            {
                return 0;
            }
            ulong mask = 0;
            for(var covered = 0; covered < count;)
            {
                var lane = (int)((offset + covered) & 3);
                var wordOffset = offset + covered - lane;
                var wordMask = emu.ReadErrorMask(wordOffset);
                mask |= (ulong)(wordMask >> (lane * 8)) << (covered * 8);
                covered += 4 - lane;
            }
            return mask;
        }

        private void InvalidateCode(long offset, int count)
        {
            if(offset < 0 || count <= 0 || count > Size - offset)
            {
                return;
            }
            // Native writes invalidate in TLib. Bus writes also need to invalidate the wrapper's mapping.
            var start = YuntuEMU.SramBase + offset;
            foreach(var cpu in machine.SystemBus.GetCPUs())
            {
                if(cpu is TranslationCPU translatingCPU)
                {
                    translatingCPU.OrderTranslationBlocksInvalidation(new IntPtr(start), new IntPtr(start + count),
                        delayedInvalidation);
                }
            }
        }

        private readonly MappedMemory memory = new MappedMemory(null, YuntuEMU.SramSize);
        private readonly IMachine machine;
        private readonly YuntuEMU emu;
        private bool delayedInvalidation;
    }
}
