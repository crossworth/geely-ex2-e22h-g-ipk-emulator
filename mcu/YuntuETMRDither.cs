using System;

namespace Antmicro.Renode.Peripherals.Timers
{
    public sealed class YuntuETMRDither
    {
        public YuntuETMRDither(Func<int, uint> readEdgeConfig)
        {
            this.readEdgeConfig = readEdgeConfig;
        }

        public uint PeriodOffset => period.Offset;
        public uint EdgeOffset(int channel) => edges[channel].Offset;

        public void Reset()
        {
            period = default;
            Array.Clear(edges, 0, edges.Length);
        }

        public bool BeginCycle(uint mode, uint periodConfig)
        {
            var changed = (mode & PeriodMode) != 0 && period.Next(periodConfig);
            if((mode & EdgeMode) != 0)
            {
                for(var channel = 0; channel < edges.Length; channel++)
                {
                    changed |= edges[channel].Next(readEdgeConfig(channel));
                }
            }
            return changed;
        }

        private struct Lane
        {
            public uint Offset { get; private set; }

            public bool Next(uint config)
            {
                // The device pack defines the fields. The carry sequence is a model assumption.
                var sum = remainder + (config & FractionMask);
                remainder = sum & FractionMask;
                var next = ((config >> 8) & IntegerMask) + (sum >> FractionBits);
                var changed = Offset != next;
                Offset = next;
                return changed;
            }

            private uint remainder;
        }

        private const uint PeriodMode = 1;
        private const uint EdgeMode = 2;
        private const int FractionBits = 5;
        private const uint FractionMask = (1u << FractionBits) - 1;
        private const uint IntegerMask = 0x7f;
        private readonly Func<int, uint> readEdgeConfig;
        private readonly Lane[] edges = new Lane[8];
        private Lane period;
    }
}
