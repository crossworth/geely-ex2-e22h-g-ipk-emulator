using System;
using Antmicro.Renode.Core.CAN;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Peripherals.Memory;

namespace Antmicro.Renode.Peripherals.CAN
{
    public partial class IPKFlexCAN
    {
        private void DefineSerialMessageBuffers()
        {
            DefineSerialBufferRAM(Registers.ClassicSerialBufferRAM, classicSerialBuffers, ClassicSerialBufferBytes);
            DefineSerialBufferRAM(Registers.FlexibleSerialBufferRAM, flexibleSerialBuffers, FlexibleSerialBufferBytes);
        }

        private void DefineSerialBufferRAM(Registers start, ArrayMemory memory, int slotBytes)
        {
            start.Define32Many(this, (uint)(SerialBufferCount * slotBytes / sizeof(uint)), (register, index) =>
            {
                var offset = index * sizeof(uint);
                register.WithValueField(0, 32, name: "Serial Message Buffer RAM",
                    valueProviderCallback: _ => ReadSerialBufferRAM(memory, offset, byteEnable: 0xf),
                    writeCallback: (_, value) =>
                    {
                        if(MemoryInitializationAllowed)
                        {
                            memory.WriteDoubleWord(offset, (uint)value);
                        }
                    });
            });
        }

        private uint ReadSerialBufferRAM(ArrayMemory memory, long offset, uint byteEnable)
        {
            if(!MemoryInitializationAllowed)
            {
                return 0;
            }
            var raw = memory.ReadDoubleWord(offset);
            var physical = SerialBufferInjectionBase + offset;
            return HostErrorInjectionEnabled(physical) ? ApplyHostMemoryECC(physical, raw, byteEnable) : raw;
        }

        private bool TryReadSerialBufferRAMByte(long offset, out byte value)
        {
            var classicOffset = offset - (long)Registers.ClassicSerialBufferRAM;
            var flexibleOffset = offset - (long)Registers.FlexibleSerialBufferRAM;
            ArrayMemory memory;
            long localOffset;
            if((ulong)classicOffset < SerialBufferCount * ClassicSerialBufferBytes)
            {
                memory = classicSerialBuffers;
                localOffset = classicOffset;
            }
            else if((ulong)flexibleOffset < SerialBufferCount * FlexibleSerialBufferBytes)
            {
                memory = flexibleSerialBuffers;
                localOffset = flexibleOffset;
            }
            else
            {
                value = 0;
                return false;
            }
            var lane = (int)(localOffset & 3);
            value = (byte)(ReadSerialBufferRAM(memory, localOffset & ~3L, 1u << lane) >> (8 * lane));
            return true;
        }

        private CANMessageFrame ReadTransmitSerialFrame(MessageBufferStructure mailbox)
        {
            var (memory, slotBytes) = GetSerialBufferRAM(fdOperationEnabled.Value);
            var headerSize = (int)MessageBufferStructure.MetaSize;
            var capacity = slotBytes - headerSize;
            mailbox.StoreTransmitSerialBuffer(memory, capacity);
            var length = mailbox.RemoteTransmissionRequest ? 0 : Math.Min((int)mailbox.PacketDataLength, capacity);
            if(!TryReadSerialECC(memory, 0, headerSize + length, MemoryAccessSource.TransmitMoveOut, out var burstOffset, out var dataXor))
            {
                return null;
            }
            if(dataXor == 0)
            {
                // The mailbox snapshot supplies the same bytes just written to the serial buffer.
                return mailbox.ToCANMessageFrame();
            }
            if(burstOffset == 0)
            {
                mailbox = MessageBufferStructure.FetchMetadata(memory, 0, dataXor);
                NormalizeTransmitFormat(ref mailbox);
            }
            var data = mailbox.FetchData(memory, 0, capacity);
            if(burstOffset >= headerSize)
            {
                ApplyReadBurstXor(data, burstOffset - headerSize, dataXor);
            }
            return mailbox.ToCANMessageFrame();
        }

        private SerialReception StoreReceiveSerialBuffer(CANMessageFrame frame, FrameTimestamps timestamps)
        {
            var flexible = fdOperationEnabled.Value;
            var (memory, slotBytes) = GetSerialBufferRAM(flexible);
            // Slot zero is TX. Keep the SMB of a frame awaiting move-in available until that mailbox unlocks.
            var slot = pendingReception?.Serial.Slot == 1 ? 2 : 1;
            if(timestamps.HighResolution is { } capture)
            {
                serialReceiveTimestamps[slot - 1] = capture;
            }
            var mailbox = new MessageBufferStructure { Timestamp = SelectMailboxTimestamp(timestamps.Legacy, timestamps.HighResolution) };
            var payloadBytes = mailbox.StoreReceivedFrame(memory, (ulong)(slot * slotBytes), frame,
                slotBytes - (int)MessageBufferStructure.MetaSize);
            return new SerialReception(slot, flexible, payloadBytes, timestamps.HighResolution.HasValue);
        }

        private bool TryReadSerialReception(SerialReception reception, int destinationCapacity,
            out MessageBufferStructure mailbox, out byte[] data, ushort? fifoTimestamp = null)
        {
            var (memory, slotBytes) = GetSerialBufferRAM(reception.Flexible);
            var sourceOffset = (ulong)(reception.Slot * slotBytes);
            var headerSize = (int)MessageBufferStructure.MetaSize;
            var length = Math.Min(reception.PayloadBytes, destinationCapacity);
            if(!TryReadSerialECC(memory, sourceOffset, headerSize + length, MemoryAccessSource.ReceiveMoveIn, out var burstOffset, out var dataXor))
            {
                mailbox = default;
                data = null;
                SetState(State.Freeze);
                return false;
            }

            var headerXor = burstOffset == 0 ? dataXor : 0;
            mailbox = MessageBufferStructure.FetchMetadata(memory, sourceOffset, headerXor);
            if(fifoTimestamp is { } timestamp)
            {
                // FIFO ports expose the legacy timestamp independently of MBTSBASE.
                mailbox.Timestamp = (ushort)(timestamp ^ headerXor);
            }
            data = Array.Empty<byte>();
            if(length != 0 && !mailbox.RemoteTransmissionRequest)
            {
                data = memory.ReadBytes((long)(sourceOffset + MessageBufferStructure.MetaSize), length);
                if(dataXor != 0 && burstOffset >= headerSize)
                {
                    ApplyReadBurstXor(data, burstOffset - headerSize, dataXor);
                }
            }
            return true;
        }

        private bool TryReadSerialECC(ArrayMemory memory, ulong sourceOffset, int sourceBytes, MemoryAccessSource source,
            out int burstOffset, out ulong dataXor)
        {
            burstOffset = -1;
            dataXor = 0;
            var physical = SerialBufferInjectionBase + sourceOffset;
            if(InternalInjectionBurst is not { } burst || burst < physical || burst >= physical + (uint)((sourceBytes + 7) & ~7))
            {
                return true;
            }
            burstOffset = (int)(burst - physical);
            return TryGetInternalReadXor(burst, source, out dataXor, memory, SerialBufferInjectionBase);
        }

        private uint SerialBufferInjectionBase => GlobalMaskInjectionBase + 4 * sizeof(uint);

        private (ArrayMemory Memory, int SlotBytes) GetSerialBufferRAM(bool flexible)
            => flexible ? (flexibleSerialBuffers, FlexibleSerialBufferBytes) : (classicSerialBuffers, ClassicSerialBufferBytes);

        private readonly ArrayMemory classicSerialBuffers = new ArrayMemory(SerialBufferCount * ClassicSerialBufferBytes);
        private readonly ArrayMemory flexibleSerialBuffers = new ArrayMemory(SerialBufferCount * FlexibleSerialBufferBytes);

        private const int SerialBufferCount = 3;
        private const int ClassicSerialBufferBytes = 16;
        private const int FlexibleSerialBufferBytes = 72;

        private readonly record struct SerialReception(int Slot, bool Flexible, int PayloadBytes, bool HasHighResolutionTimestamp);
    }
}
