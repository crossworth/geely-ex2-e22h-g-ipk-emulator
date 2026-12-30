using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Security.Cryptography;
using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.DMA;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;
using Antmicro.Renode.Utilities;
using Algorithm = Antmicro.Renode.Peripherals.Miscellaneous.YuntuHCUMessage.Algorithm;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    public sealed class YuntuHCU : IDoubleWordPeripheral, IKnownSize, IDisposable
    {
        public YuntuHCU(IMachine machine, YuntuIPC clocks, int clockIndex, YuntuDMA dma,
            int inputRequest, int outputRequest)
        {
            this.machine = machine;
            this.clocks = clocks;
            this.clockIndex = clockIndex;
            this.dma = dma;
            this.inputRequest = inputRequest;
            this.outputRequest = outputRequest;
            timer = new YuntuCycleTimer(machine.ClockSource, this, "HCU input block", limit: BlockCycles,
                workMode: WorkMode.OneShot);
            timer.LimitReached += ProcessBlock;
            clocks.Connect(clockIndex, UpdateClock, Reset);
            Reset();
        }

        public long Size => 0xb8;
        public GPIO IRQ { get; } = new GPIO();

        public void Dispose() => message?.Dispose();

        public void LoadHardwareKey(ReadOnlySpan<byte> data) => FromBytes(data, key);

        public void Reset()
        {
            timer.Reset();
            Dispose();
            message = null;
            control = activeControl = messageInfo = lengths = interrupts = flags = 0;
            watermark = 0x00040004;
            busy = blockPending = false;
            clockDivider = 1;
            remaining = additionalRemaining = 0;
            input.Clear();
            output.Clear();
            Array.Clear(key, 0, key.Length);
            Array.Clear(counter, 0, counter.Length);
            Array.Clear(iv, 0, iv.Length);
            Array.Clear(mac, 0, mac.Length);
            UpdateClock();
        }

        public uint ReadDoubleWord(long offset)
        {
            clocks.CheckGuestBusClockAccess(this, clockIndex);
            switch(offset)
            {
                case Go:
                    SyncTime();
                    return busy ? 1u : 0u;
                case Control: return control;
                case MessageInfo: return messageInfo;
                case Lengths: return lengths;
                case Watermark: return watermark;
                case Interrupts: return interrupts;
                case Status:
                    SyncTime();
                    return StatusValue;
                case OutputData:
                    var timedCpu = SyncTime();
                    if(clocks.IsResetAsserted(clockIndex))
                    {
                        return 0;
                    }
                    if(output.Count == 0)
                    {
                        flags |= OutputUnderflow;
                        Refresh(timedCpu);
                        return 0;
                    }
                    var value = output.Dequeue();
                    Refresh(timedCpu);
                    return value;
            }
            if(offset >= Counter && offset < Mac + 16)
            {
                var registers = offset < Iv ? counter : offset < Mac ? iv : mac;
                return registers[(offset & 15) / 4];
            }
            return 0;
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            clocks.CheckGuestBusClockAccess(this, clockIndex);
            var timedCpu = SyncTime();
            if(!clockRunning)
            {
                return;
            }
            switch(offset)
            {
                case Go:
                    if(!busy && (value & 1) != 0)
                    {
                        Start();
                    }
                    break;
                case Control:
                    control = value & 0x3f07f3fe;
                    if((value & (1u << 30)) != 0)
                    {
                        input.Clear();
                    }
                    if((value & (1u << 31)) != 0)
                    {
                        output.Clear();
                    }
                    break;
                case MessageInfo: messageInfo = value & 0x0fffffff; break;
                case Lengths: lengths = value; break;
                case Watermark: watermark = value & 0x001f001f; break;
                case Interrupts:
                    // The ME0 SDK works around INTE being locked while GO is set.
                    if(!busy)
                    {
                        interrupts = value & 0xf601;
                    }
                    break;
                case Status: flags &= ~(value & (Done | InputOverflow | OutputUnderflow)); break;
                case InputData:
                    if(input.Count < FifoWords)
                    {
                        input.Enqueue(value);
                    }
                    else
                    {
                        flags |= InputOverflow;
                    }
                    break;
                default:
                    if(offset >= Key && offset < Key + 32)
                    {
                        key[(offset - Key) / 4] = value;
                    }
                    else if(offset >= Counter && offset < Mac + 16)
                    {
                        var registers = offset < Iv ? counter : offset < Mac ? iv : mac;
                        registers[(offset & 15) / 4] = value;
                    }
                    break;
            }
            Refresh(timedCpu);
        }

        private void Start()
        {
            var engine = (control >> 4) & 15;
            var algorithm = (control >> 12) & 15;
            var keySize = (int)((control >> 8) & 3);
            Algorithm mode;
            if(engine == 1 && keySize < 3 && algorithm <= 4)
            {
                mode = (Algorithm)algorithm;
            }
            else if(engine == 2 && algorithm == 0 && keySize == 0)
            {
                mode = Algorithm.Sm4;
            }
            else if(engine == 3 && (algorithm == 1 || algorithm == 2))
            {
                mode = algorithm == 1 ? Algorithm.Sha256 : Algorithm.Sha384;
            }
            else
            {
                this.Log(LogLevel.Warning, "Unsupported HCU engine {0}, algorithm {1}, key size code {2}", engine, algorithm, keySize);
                return;
            }
            var length = (int)(lengths & (engine == 1 ? 0x7fffu : 0xffffu));
            if((mode == Algorithm.Ecb || mode == Algorithm.Cbc || mode == Algorithm.Sm4) && length % BlockBytes != 0)
            {
                this.Log(LogLevel.Warning, "HCU block cipher length is not a multiple of 16 bytes");
                return;
            }
            // The SDK includes B0 and the padded AAD in both length fields for the CCM setup command.
            var additionalLength = mode == Algorithm.Ccm ? (int)((lengths >> 16) & 0x7fff) : 0;
            if(additionalLength > length || additionalLength % BlockBytes != 0)
            {
                this.Log(LogLevel.Warning, "Invalid HCU CCM authentication length {0} for command length {1}", additionalLength, length);
                return;
            }
            if(mode == Algorithm.Ccm && (control & Last) == 0 && (length - additionalLength) % BlockBytes != 0)
            {
                this.Log(LogLevel.Warning, "HCU intermediate CCM payload is not a multiple of 16 bytes");
                return;
            }
            var stream = YuntuHCUMessage.UsesMessageContext(mode);
            if(stream && (control & First) == 0)
            {
                if(message == null || message.Mode != mode)
                {
                    this.Log(LogLevel.Warning, "HCU continuation has no matching context");
                    return;
                }
            }
            else
            {
                message?.Dispose();
                var state = mode == Algorithm.Cbc ? ToBytes(iv, 16)
                    : mode == Algorithm.Ctr || mode == Algorithm.Ccm ? ToBytes(counter, 16) : new byte[16];
                message = new YuntuHCUMessage(mode, engine == 3 ? null : ToBytes(key, 16 + 8 * keySize), state);
            }
            activeControl = control;
            remaining = length;
            additionalRemaining = additionalLength;
            flags &= ~MacValid;
            busy = true;
        }

        private void ProcessBlock()
        {
            if(!blockPending || !clockRunning || timer.Enabled)
            {
                return;
            }
            blockPending = false;
            if(remaining != 0)
            {
                for(var i = 0; i < 4; i++)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(4 * i), Swap(input.Dequeue()));
                }
                var bytes = Math.Min(BlockBytes, remaining);
                var authenticateOnly = additionalRemaining != 0;
                var data = message.Process(block, bytes, Encrypting, authenticateOnly);
                if(data != null)
                {
                    EnqueueOutput(data);
                }
                remaining -= bytes;
                if(authenticateOnly)
                {
                    additionalRemaining -= bytes;
                }
            }
            if(remaining == 0)
            {
                Finish();
            }
            Refresh();
        }

        private void Finish()
        {
            if(message.RetainsMessageContext && (activeControl & Last) != 0)
            {
                var digest = message.Finish();
                if(message.IsDigest)
                {
                    EnqueueOutput(digest);
                }
                else if(Encrypting)
                {
                    FromBytes(digest, mac);
                }
                else
                {
                    var length = (int)((activeControl >> 24) & 15);
                    length = length == 0 ? BlockBytes : length;
                    if(CryptographicOperations.FixedTimeEquals(digest.AsSpan(0, length), ToBytes(mac, 16).AsSpan(0, length)))
                    {
                        flags |= MacValid;
                    }
                }
            }
            if((activeControl & SaveContext) != 0)
            {
                if(message.Mode == Algorithm.Cbc)
                {
                    FromBytes(message.State, iv);
                }
                else if(message.Mode == Algorithm.Ctr || message.Mode == Algorithm.Ccm)
                {
                    FromBytes(message.State, counter);
                }
            }
            if(!message.RetainsMessageContext || (activeControl & (Last | SaveContext)) != SaveContext)
            {
                message.Dispose();
                message = null;
            }
            flags |= Done;
            busy = false;
        }

        private void Refresh(YuntuCortexM timedCpu = null)
        {
            var wasPending = blockPending;
            var ready = busy && (remaining == 0 || (input.Count >= 4 &&
                (!message.WritesBlockOutput || additionalRemaining != 0 || output.Count <= FifoWords - 4)));
            if(ready && !blockPending)
            {
                blockPending = true;
                var cycles = BlockCycles * clockDivider;
                if(clockRunning)
                {
                    timer.StartOneShot(cycles);
                }
                else
                {
                    timer.RestartPhase();
                    timer.SetNextInterval(cycles);
                }
            }
            else if(!ready && blockPending)
            {
                blockPending = false;
                timer.Enabled = false;
            }
            var status = StatusValue;
            IRQ.Set(clockRunning && (status & interrupts) != 0);
            var inputLevel = clockRunning && (control & InputDma) != 0 && (status & InputWatermark) != 0;
            var outputLevel = clockRunning && (control & OutputDma) != 0 && (status & OutputWatermark) != 0;
            dma.SetRequests(inputRequest, inputLevel, outputRequest, outputLevel);
            if(timedCpu != null && !wasPending && blockPending && timer.Enabled)
            {
                // The write or FIFO access can arm a deadline in the middle of the current grant.
                timedCpu.RequestTranslationBlockRestart(quiet: true);
            }
        }

        private void UpdateClock()
        {
            var wasRunning = clockRunning;
            var (frequency, divider) = clocks.FastBusClock(clockIndex);
            clockRunning = frequency != 0;
            if(!clockRunning)
            {
                timer.Enabled = false;
            }
            else
            {
                if(blockPending && (timer.Enabled || !wasRunning))
                {
                    timer.RetimeCountdown(frequency, clockDivider, divider);
                }
                else if(frequency != timer.Frequency)
                {
                    timer.SetFrequency(frequency);
                }
                clockDivider = divider;
                if(!wasRunning && blockPending)
                {
                    timer.Enabled = true;
                }
            }
            Refresh();
        }

        private YuntuCortexM SyncTime()
        {
            var bus = machine.GetSystemBus(this);
            var guest = bus.TryGetTransactionInitiator(out var initiator) ? initiator as YuntuCortexM : null;
            if(guest != null && guest.TrySyncTimeBeforeTimedMMIO())
            {
                return guest;
            }
            if(bus.TryGetCurrentCPU(out var cpu) && cpu.OnPossessedThread)
            {
                cpu.SyncTime();
                return ReferenceEquals(cpu, guest) ? guest : null;
            }
            return null;
        }

        private uint StatusValue => flags | ResetStatusBit |
            (input.Count == 0 ? 1u << 10 : 0) | (input.Count == FifoWords ? 1u << 11 : 0) |
            (output.Count == 0 ? 1u << 8 : 0) | (output.Count >= FifoWords ? 1u << 9 : 0) |
            (input.Count <= (watermark & 31) ? InputWatermark : 0) |
            (Math.Min(output.Count, FifoWords) >= ((watermark >> 16) & 31) ? OutputWatermark : 0);

        private bool Encrypting => (activeControl & 2) != 0;

        private uint Swap(uint value)
        {
            switch((activeControl >> 2) & 3)
            {
                case 1: return (value >> 16) | (value << 16);
                case 2: return BinaryPrimitives.ReverseEndianness(value);
                case 3: return BitHelper.ReverseBits(value);
                default: return value;
            }
        }

        private void EnqueueOutput(byte[] data)
        {
            for(var i = 0; i < data.Length; i += 4)
            {
                output.Enqueue(Swap(BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(i))));
            }
        }

        private static byte[] ToBytes(uint[] words, int length)
        {
            var data = new byte[length];
            for(var i = 0; i < length; i += 4)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(i), words[i / 4]);
            }
            return data;
        }

        private static void FromBytes(ReadOnlySpan<byte> data, uint[] words)
        {
            for(var i = 0; i < words.Length; i++)
            {
                words[i] = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i * 4));
            }
        }

        private const int Go = 0, Control = 4, MessageInfo = 8, Lengths = 0xc, Watermark = 0x14, Interrupts = 0x18, Status = 0x1c;
        private const int Key = 0x20, Counter = 0x50, Iv = 0x60, Mac = 0x70, InputData = 0xb0, OutputData = 0xb4;
        private const int FifoWords = 8, BlockBytes = 16;
        private const ulong BlockCycles = 96;
        private const uint Done = 1, MacValid = 2, ResetStatusBit = 4, OutputUnderflow = 1 << 12, InputOverflow = 1 << 13;
        private const uint OutputWatermark = 1 << 14, InputWatermark = 1 << 15;
        private const uint Last = 1 << 16, First = 1 << 17, SaveContext = 1 << 18;
        private const uint InputDma = 1 << 28, OutputDma = 1 << 29;
        private readonly IMachine machine;
        private readonly YuntuIPC clocks;
        private readonly int clockIndex, inputRequest, outputRequest;
        private readonly YuntuDMA dma;
        private readonly YuntuCycleTimer timer;
        private readonly Queue<uint> input = new Queue<uint>(), output = new Queue<uint>();
        private readonly uint[] key = new uint[8], counter = new uint[4], iv = new uint[4], mac = new uint[4];
        private readonly byte[] block = new byte[BlockBytes];
        private YuntuHCUMessage message;
        private uint control, activeControl, messageInfo, lengths, interrupts, flags, watermark;
        private bool busy, clockRunning, blockPending;
        private uint clockDivider;
        private int remaining, additionalRemaining;
    }
}
