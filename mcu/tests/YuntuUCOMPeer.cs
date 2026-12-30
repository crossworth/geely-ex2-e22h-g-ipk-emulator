using System;
using System.Collections.Generic;
using System.Linq;
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.UART;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    internal sealed class YuntuUCOMPeer
    {
        // The original receiver divides the 120 MHz clock by 1042 for UCOM 8N1.
        internal const ulong BitNanoseconds = 8_684;

        internal static void DriveByte(IMachine machine, YuntuGPIO gpioC, byte value)
        {
            // The nominal sender starts the next word 28 ns before the MCU's stop bit ends.
            const ulong baud = 115_200;
            static TimeInterval Edge(ulong bits)
                => TimeInterval.FromNanoseconds((bits * TimeInterval.TicksPerSecond + baud - 1) / baud);

            gpioC.OnGPIO(14, false);
            var previous = false;
            for(var bit = 0; bit <= 8; bit++)
            {
                var high = bit == 8 || ((value >> bit) & 1) != 0;
                if(high == previous) continue;
                machine.ScheduleAction(Edge((ulong)bit + 1), _ => gpioC.OnGPIO(14, high));
                previous = high;
            }
            EmulationManager.Instance.CurrentEmulation.RunFor(Edge(10));
        }

        internal static void CheckTransmitPin(IReadOnlyList<(ulong Time, bool High)> edges,
            IReadOnlyList<(ulong End, byte Value)> bytes)
        {
            const ulong cyclesPerBit = 1042;
            const ulong clockRate = 120_000_000;
            Expect(bytes.Count > 0, "the original firmware transmitted UCOM bytes");
            var edge = 0;
            for(var index = 0; index < bytes.Count; index++)
            {
                var (end, value) = bytes[index];
                Expect(!Sample(end, 0), $"PC15 has a low start bit for UCOM byte {index}");
                var decoded = 0;
                for(var bit = 0; bit < 8; bit++)
                {
                    if(Sample(end, bit + 1))
                    {
                        decoded |= 1 << bit;
                    }
                }
                Expect(Sample(end, 9), $"PC15 has a high stop bit for UCOM byte {index}");
                Expect(decoded == value, $"PC15 byte {index} was 0x{decoded:x2}, expected 0x{value:x2}");
            }

            bool Sample(ulong end, int position)
            {
                // The bridge signals completion at the end of the last bit of the 8N1 frame.
                var center = end - (ulong)(19 - 2 * position) * cyclesPerBit * TimeInterval.TicksPerSecond / (2 * clockRate);
                while(edge + 1 < edges.Count && edges[edge + 1].Time <= center)
                {
                    edge++;
                }
                return edges[edge].High;
            }
        }

        internal static void Expect(bool condition, string description)
        {
            if(!condition)
            {
                throw new RecoverableException($"Original UCOM check failed: {description}");
            }
        }

        internal static void CheckReset(IMachine machine)
        {
            var mux = (YuntuPinControl)machine["sysbus.pctrlc"];
            var gpio = (YuntuGPIO)machine["sysbus.gpioc"];
            var uart = (YuntuLINFlexD)machine["sysbus.socUart"];
            Expect(mux.SelectedFunction(14) == 0 && mux.SelectedFunction(15) == 0
                && !gpio.IsDrivingHigh(14) && !gpio.IsDrivingLow(14) && !gpio.IsDrivingHigh(15) && !gpio.IsDrivingLow(15)
                && !uart.IRQ.IsSet && uart.ReadDoubleWord(4) == 0 && uart.ReadDoubleWord(0x10) == 0,
                "Reset must release both UCOM pins, disable LINFlexD4 and clear its IRQ before startup");
        }

        internal static (uint EchoDispatch, uint StateSlot) ReceiverAddresses(bool bankB)
            => bankB ? (0x39160u, 0x1fff9c74u) : (0x39e84u, 0x1fff9c9cu);

        internal static void CheckBankSession(IMachine machine, bool bankB, bool afterReset, bool viaStream = false)
        {
            const int batchSize = 32, prefixBytes = 11;
            const uint startupEcho = 0x3194c827, splitEcho = 0x78563412;
            var splitFrame = new List<byte>();
            new YuntuUCOMPeer(splitFrame.Add).SendEcho(splitEcho);
            var token = bankB ? 0xb0765432u : 0xa0123456u;
            var (echoDispatch, stateSlot) = ReceiverAddresses(bankB);
            var cpu = (CortexM)machine["sysbus.cpu"];
            var bus = machine.SystemBus;
            var gpio = (YuntuGPIO)machine["sysbus.gpioc"];
            var mux = (YuntuPinControl)machine["sysbus.pctrlc"];
            var uart = (YuntuLINFlexD)machine["sysbus.socUart"];
            var sent = new List<byte>();
            var received = new List<byte>();
            var dispatched = new List<uint>();
            var peer = new YuntuUCOMPeer(Send);
            using var decoder = viaStream ? null : new YuntuUCOMWire(machine, peer.Receive);
            var resets = 0;
            void OnReset(IMachine _) => resets++;
            if(viaStream) uart.CharReceived += peer.Receive;
            machine.MachineReset += OnReset;
            cpu.AddHook(echoDispatch, OnEcho);
            bus.SetHookAfterPeripheralRead<byte>(uart, OnReceive);
            try
            {
                for(var poll = 0; poll < 12 && !Ready(); poll++) peer.RunFor(100_000);
                Expect(Ready(), "The booted bank must configure PC14/PC15 and arm the original UCOM receiver");
                if(afterReset)
                {
                    // Feed the old CRC and trailer first. A valid request in the same batch
                    // proves that the new driver and parser accepted input before the handshake.
                    foreach(var value in splitFrame.Skip(prefixBytes)) Send(value);
                    peer.SendEcho(startupEcho);
                    FinishBatch();
                    Expect(dispatched.SequenceEqual(new[] { startupEcho }),
                        $"Only the new echo may reach the parser after reset, observed {string.Join(",", dispatched)}");
                    dispatched.Clear();
                }

                peer.Handshake(decoder);
                FinishBatch();
                if(afterReset)
                {
                    Expect(peer.echoReplies == 0 || (peer.echoReplies == 1 && peer.EchoReply == startupEcho),
                        "The previous session's incomplete echo must not produce a reply after reset");
                }
                var requestStart = peer.NextByte(decoder);
                peer.SendEcho(token);
                VerifyEcho(token, requestStart);
                if(!afterReset)
                {
                    // A positive control proves this exact split crosses two RX batches
                    // successfully in a single boot. Repeat only the prefix before reset.
                    requestStart = peer.NextByte(decoder);
                    SendPrefix();
                    foreach(var value in splitFrame.Skip(prefixBytes)) Send(value);
                    VerifyEcho(splitEcho, requestStart);
                    SendPrefix();
                }
                Expect(resets == 0, "UCOM exchange must complete without another MCU reset");
                Expect(received.SequenceEqual(sent), $"UCOM driver read {received.Count} of {sent.Count} bytes in order");
            }
            finally
            {
                if(viaStream) uart.CharReceived -= peer.Receive;
                machine.MachineReset -= OnReset;
                bus.SetHookAfterPeripheralRead<byte>(uart, null);
                cpu.RemoveHook(echoDispatch, OnEcho);
            }

            void SendPrefix()
            {
                for(var i = prefixBytes; i < batchSize; i++) Send(0);
                foreach(var value in splitFrame.Take(prefixBytes)) Send(value);
                DrainStream();
                peer.RunFor(10_000);
                Expect(Remaining() == batchSize && dispatched.Count == 0, "A frame without its CRC must remain incomplete");
            }

            void VerifyEcho(uint expected, int requestStart)
            {
                var previousReplies = peer.echoReplies;
                FinishBatch();
                peer.RunFor(20_000);
                Expect(dispatched.SequenceEqual(new[] { expected }) && peer.echoReplies == previousReplies + 1
                    && peer.EchoReply == expected && peer.EchoFrameStart >= requestStart,
                    $"Expected a single UCOM echo {expected:x8} for bank {(bankB ? 'B' : 'A')}, received {peer.EchoReply:x8}");
                dispatched.Clear();
            }

            bool Ready() => mux.IsSelected(14, 5) && mux.IsSelected(15, 5) && (uart.ReadDoubleWord(0x10) & 0x21) == 0x21
                && (uart.ReadDoubleWord(4) & 4) != 0 && bus.ReadDoubleWord(stateSlot) != 0;

            uint Remaining() => bus.ReadDoubleWord(bus.ReadDoubleWord(stateSlot) + 0xc);

            void FinishBatch()
            {
                DrainStream();
                peer.RunFor(1_000);
                var remaining = Remaining();
                Expect(remaining is > 0 and <= batchSize, $"Unexpected UCOM batch count {remaining}");
                if(remaining < batchSize)
                {
                    for(var i = 0; i < remaining; i++) Send(0);
                    DrainStream();
                }
                peer.RunFor(10_000);
            }

            void DrainStream()
            {
                // WriteChar queues a burst. Let its 8N1 words reach the driver before reading the batch counter.
                if(viaStream && sent.Count > received.Count)
                {
                    peer.RunFor(TimeInterval.FromNanoseconds((ulong)(sent.Count - received.Count) * 10 * BitNanoseconds));
                }
            }

            void Send(byte value)
            {
                sent.Add(value);
                if(viaStream) uart.WriteChar(value);
                else DriveByte(machine, gpio, value);
            }

            byte OnReceive(byte value, long offset)
            {
                if(offset == 0x3c) received.Add(value);
                return value;
            }

            void OnEcho(ICpuSupportingGdb _, ulong __)
                => dispatched.Add(bus.ReadDoubleWord(cpu.GetRegister(0).RawValue + 3));
        }

        public YuntuUCOMPeer(Action<byte> sendByte)
        {
            this.sendByte = sendByte;
        }

        public byte? LightingIndicators { get; private set; }
        public int LightingReports { get; private set; }
        public byte? TurnIndicators => (byte?)(LightingIndicators & 3);
        public uint? EchoReply { get; private set; }
        public int EchoFrameStart { get; private set; }
        public bool PowerOffRequested { get; private set; }
        public bool BacklightAcknowledged { get; private set; }
        public int HeartbeatAcknowledgements { get; private set; }
        public uint? HeartbeatCounter { get; private set; }

        public void Receive(byte value) => wire.Add(value);

        // A byte already shifting on PC15 cannot start the reply to the next request.
        internal int NextByte(YuntuUCOMWire decoder) => wire.Count + (decoder?.Receiving == true ? 1 : 0);

        public void SendResetRequest() => Send(0x80, 0xa0, 0xc0, 0x01);
        public void SendBacklightRequest() => Send(0xb1, 0x01, 0xc0, 0x01);
        public void SendHeartbeat() => Send(0x80, 0x9e, 0xc0, 0x2c, 0x01, 0, 0); // SoC timeout value 300, little-endian.

        public void SendEcho(uint value) => Send(0xf3, 0x01, 0x80,
            (byte)value, (byte)(value >> 8), (byte)(value >> 16), (byte)(value >> 24));

        public void Connect(YuntuUCOMWire decoder = null)
        {
            RunFor(1_200_000);
            Handshake(decoder);
        }

        public void Handshake(YuntuUCOMWire decoder = null)
        {
            // A reply to an earlier attempt can arrive while the request is being retried.
            var requestStart = NextByte(decoder);
            for(var attempt = 0; attempt < 8 && handshakeFrameStart < requestStart; attempt++)
            {
                Send(0x80, 0x01, 0x80, 0x01);
                RunFor(150_000);
            }
            Expect(handshakeFrameStart >= requestStart, "original firmware replied to 0x8001 with 0x0101/55");

            requestStart = NextByte(decoder);
            for(var attempt = 0; attempt < 6 && lightingFrameStart < requestStart; attempt++)
            {
                Send(0xf1, 0x01, 0, 0x01, 0x01, 0x00);
                RunFor(100_000);
            }
            Expect(lightingFrameStart >= requestStart, "original firmware published a CRC-valid 0x4200 after 0xf101");
        }

        public void RunFor(ulong microseconds)
            => RunFor(TimeInterval.FromMicroseconds(microseconds));

        public void RunFor(TimeInterval duration)
        {
            EmulationManager.Instance.CurrentEmulation.RunFor(duration);
            while(wire.Count - cursor >= 4)
            {
                if(wire[cursor] != 0x9f || wire[cursor + 1] != 0x02 || wire[cursor + 2] < 4)
                {
                    cursor++;
                    continue;
                }
                var messageLength = wire[cursor + 2] - 1;
                var start = cursor + 4;
                var end = start + messageLength;
                if(wire.Count - end < 4)
                {
                    return;
                }
                var storedCRC = (wire[end] << 8) | wire[end + 1];
                if(wire[end + 2] != 0x9f || wire[end + 3] != 0x03 || ComputeCRC(wire, start, messageLength) != storedCRC)
                {
                    cursor++;
                    continue;
                }
                if(messageLength > 3)
                {
                    var opcode = (wire[start] << 8) | wire[start + 1];
                    var payload = wire[start + 3];
                    if(opcode == 0x7101 && messageLength == 6 && wire[start + 5] == 0)
                    {
                        if(payload == 0xb1 && wire[start + 4] == 1) BacklightAcknowledged = true;
                        if(payload == 0x80 && wire[start + 4] == 0x9e) HeartbeatAcknowledgements++;
                    }
                    if(opcode == 0x0101 && messageLength == 4 && payload == 0x55)
                    {
                        handshakeFrameStart = cursor;
                    }
                    if(opcode == 0x4200)
                    {
                        lightingFrameStart = cursor;
                        LightingReports++;
                        LightingIndicators = (byte)(payload & 0x0f);
                    }
                    if(opcode == 0x1003 && payload == 0x55)
                    {
                        PowerOffRequested = true;
                    }
                    if(opcode is 0x7201 or 0x7301 && messageLength == 7)
                    {
                        var word = payload | ((uint)wire[start + 4] << 8) | ((uint)wire[start + 5] << 16)
                            | ((uint)wire[start + 6] << 24);
                        if(opcode == 0x7201) HeartbeatCounter = word;
                        else
                        {
                            echoReplies++;
                            EchoFrameStart = cursor;
                            EchoReply = word;
                        }
                    }
                }
                cursor = end + 4;
            }
        }

        private void Send(params byte[] message)
        {
            message[2] |= sequence;
            sequence = (byte)((sequence + 1) & 15);
            var crc = ComputeCRC(message, 0, message.Length);
            sendByte(0x9f);
            sendByte(0x02);
            sendByte((byte)(message.Length + 1));
            sendByte(0x7d);
            foreach(var value in message)
            {
                sendByte(value);
            }
            sendByte((byte)(crc >> 8));
            sendByte((byte)crc);
            sendByte(0x9f);
            sendByte(0x03);
        }

        private static ushort ComputeCRC(IReadOnlyList<byte> data, int offset, int count)
        {
            ushort crc = 0;
            for(var i = offset; i < offset + count; i++)
            {
                crc ^= (ushort)(data[i] << 8);
                for(var bit = 0; bit < 8; bit++)
                {
                    crc = (ushort)((crc << 1) ^ ((crc & 0x8000) != 0 ? 0x1021 : 0));
                }
            }
            return crc;
        }

        private readonly Action<byte> sendByte;
        private readonly List<byte> wire = new List<byte>();
        private int cursor;
        private byte sequence;
        private int handshakeFrameStart = -1;
        private int lightingFrameStart = -1;
        private int echoReplies;
    }
}
