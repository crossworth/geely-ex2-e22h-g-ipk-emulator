using System;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    public sealed class YuntuFPB : IDoubleWordPeripheral, IKnownSize
    {
        public YuntuFPB(YuntuCortexM cpu, YuntuResetController resetController)
        {
            this.cpu = cpu;
            this.resetController = resetController;
        }

        public long Size => 0x1000;

        public uint ReadDoubleWord(long offset)
        {
            cpu.CheckPrivilegedPPBAccess(this);
            if(TryGetComparatorIndex(offset, out var index))
            {
                return comparators[index];
            }
            return offset switch
            {
                Control => ControlID | (enabled ? Enable : 0),
                0xFBC => 0x47701A03, // FP_DEVARCH
                0xFD0 => 0x04,       // FP_PIDR4
                0xFE0 => 0x21,       // FP_PIDR0
                0xFE4 => 0xBD,       // FP_PIDR1
                0xFE8 => 0x0B,       // FP_PIDR2
                0xFF0 => 0x0D,       // FP_CIDR0
                0xFF4 => 0x90,       // FP_CIDR1
                0xFF8 => 0x05,       // FP_CIDR2
                0xFFC => 0xB1,       // FP_CIDR3
                _ => 0,
            };
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            cpu.CheckPrivilegedPPBAccess(this);
            if(offset == Control)
            {
                var enable = (value & Enable) != 0;
                if((value & Key) != 0 && enable != enabled)
                {
                    enabled = enable;
                    UpdateBreakpoints();
                }
                return;
            }
            if(TryGetComparatorIndex(offset, out var index) && comparators[index] != value)
            {
                comparators[index] = value;
                if(enabled)
                {
                    UpdateBreakpoints();
                }
            }
        }

        public void Reset()
        {
            if(resetController.IsSoftwareResetInProgress)
            {
                return;
            }
            enabled = false;
            Array.Clear(comparators);
            UpdateBreakpoints();
        }

        private void UpdateBreakpoints()
        {
            Span<uint> active = stackalloc uint[ComparatorCount];
            for(var index = 0; index < active.Length; index++)
            {
                var value = comparators[index];
                active[index] = enabled && (value & Enable) != 0 ? value : 0;
            }
            cpu.ConfigureFPBBreakpoints(active);
        }

        private static bool TryGetComparatorIndex(long offset, out int index)
        {
            var relativeOffset = offset - FirstComparator;
            index = (int)(relativeOffset / sizeof(uint));
            return relativeOffset >= 0 && relativeOffset < ComparatorCount * sizeof(uint) && relativeOffset % sizeof(uint) == 0;
        }

        private readonly YuntuCortexM cpu;
        private readonly YuntuResetController resetController;
        private readonly uint[] comparators = new uint[ComparatorCount];
        private bool enabled;

        private const int ComparatorCount = YuntuCortexM.FPBComparatorCount;
        private const long Control = 0x0, FirstComparator = 0x8;
        private const uint Enable = 1, Key = 1u << 1, ControlID = (1u << 28) | (ComparatorCount << 4);
    }
}
