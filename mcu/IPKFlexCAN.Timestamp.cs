using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.CAN
{
    public partial class IPKFlexCAN
    {
        public void ConfigureHighResolutionTimer(uint frequency, uint count = 0)
        {
            machine.ClockSource.ExecuteInLock(() =>
            {
                highResolutionFrequency = frequency;
                highResolutionBase = count;
                highResolutionEpoch = machine.ClockSource.CurrentValue.Ticks;
            });
        }

        protected TimestampCapturePoint HighResolutionCapture => highResolutionFrequency != 0
            ? timestampCapturePoint.Value : TimestampCapturePoint.Disabled;

        protected uint? ReadHighResolutionTimer()
        {
            if(HighResolutionCapture == TimestampCapturePoint.Disabled)
            {
                return null;
            }
            var elapsed = machine.ClockSource.CurrentValue.Ticks - highResolutionEpoch;
            const ulong tickRate = TimeInterval.TicksPerSecond;
            return unchecked(highResolutionBase + (uint)((elapsed / tickRate) * highResolutionFrequency)
                + (uint)(((elapsed % tickRate) * highResolutionFrequency) / tickRate));
        }

        protected uint? CaptureStartTimestamp(bool flexible) => HighResolutionCapture == TimestampCapturePoint.StartOfFrame
            || (HighResolutionCapture == TimestampCapturePoint.ReservedBit && !flexible) ? ReadHighResolutionTimer() : null;

        private ushort SelectMailboxTimestamp(ushort legacy, uint? highResolution)
        {
            return (highResolution, mailboxTimestampBase.Value) switch
            {
                ({ } capture, 1) => (ushort)capture,
                ({ } capture, 2) => (ushort)(capture >> 16),
                _ => legacy,
            };
        }

        private void DefineHighResolutionTimestamps()
        {
            DefineTimestampRAM(Registers.ReceiveSerialTimestampRAM, serialReceiveTimestamps);
            DefineTimestampRAM(Registers.HighResolutionTimestamp, mailboxTimestamps);
        }

        private void DefineTimestampRAM(Registers start, uint[] timestamps)
        {
            start.Define32Many(this, (uint)timestamps.Length, (register, slot) => register.WithValueField(0, 32,
                valueProviderCallback: _ => timestamps[slot], writeCallback: (_, value) =>
                {
                    if(MemoryInitializationAllowed)
                    {
                        timestamps[slot] = (uint)value;
                    }
                }, name: "TS"));
        }

        private uint? TimestampInjectionAddress(long offset)
        {
            var serialOffset = offset - (long)Registers.ReceiveSerialTimestampRAM;
            if((ulong)serialOffset < (ulong)serialReceiveTimestamps.Length * sizeof(uint))
            {
                return SerialTimestampInjectionBase + (uint)serialOffset;
            }
            var mailboxOffset = offset - (long)Registers.HighResolutionTimestamp;
            if((ulong)mailboxOffset < (ulong)mailboxTimestamps.Length * sizeof(uint))
            {
                return MailboxTimestampInjectionBase + (uint)mailboxOffset;
            }
            return null;
        }

        private bool TryReadSerialReceiveTimestamp(SerialReception reception, out uint? timestamp)
        {
            timestamp = null;
            if(!reception.HasHighResolutionTimestamp)
            {
                return true;
            }
            var slot = reception.Slot - 1;
            var physical = SerialTimestampInjectionBase + (uint)slot * sizeof(uint);
            if(!TryReadReceiveRAMWord(physical, serialReceiveTimestamps[slot], MemoryAccessSource.ReceiveMoveIn, out var capture))
            {
                return false;
            }
            timestamp = capture;
            return true;
        }

        private uint SerialTimestampInjectionBase => SerialBufferInjectionBase + SerialBufferCount * FlexibleSerialBufferBytes;
        private uint MailboxTimestampInjectionBase => SerialTimestampInjectionBase + (uint)serialReceiveTimestamps.Length * sizeof(uint);

        protected enum TimestampCapturePoint
        {
            Disabled = 0,
            EndOfFrame = 1,
            StartOfFrame = 2,
            ReservedBit = 3,
        }

        protected readonly record struct FrameTimestamps(ushort Legacy, uint? HighResolution, uint? SelfReceive = null);

        private IEnumRegisterField<TimestampCapturePoint> timestampCapturePoint;
        private IValueRegisterField mailboxTimestampBase;
        private uint highResolutionFrequency;
        private uint highResolutionBase;
        private ulong highResolutionEpoch;
        private readonly uint[] serialReceiveTimestamps = new uint[2];
        private readonly uint[] mailboxTimestamps;
    }
}
