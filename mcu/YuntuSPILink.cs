using System;
using System.Buffers.Binary;
using System.IO;
using System.Net.Sockets;
using System.Threading.Tasks;
using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.SPI
{
    public sealed class YuntuSPILink : IPeripheral, IDisposable
    {
        public YuntuSPILink(IMachine machine, YuntuSPI spi, YuntuGPIO portE,
                            YuntuPinControl pinControlC, YuntuPinControl pinControlD, YuntuPinControl pinControlE)
        {
            this.machine = machine;
            this.spi = spi;
            this.portE = portE;
            this.pinControlC = pinControlC;
            this.pinControlD = pinControlD;
            this.pinControlE = pinControlE;
            portE.OutputsChanged += ObserveReady;
            pinControlC.FunctionChanged += ObserveHostRouting;
            pinControlD.FunctionChanged += ObserveDataRouting;
            pinControlE.OutputFunctionChanged += ObserveReadyMux;
            spi.TimedSlaveClockChanged += ObserveSlaveClock;
            spi.TimedSlaveChanging += ObserveSlaveClock;
        }

        public void OpenHostLink(string path)
        {
            if(listener != null) throw new InvalidOperationException("The SPI link is already open");
            var endpoint = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                endpoint.Bind(new UnixDomainSocketEndPoint(path));
                endpoint.Listen(1);
            }
            catch
            {
                endpoint.Dispose();
                throw;
            }
            listener = endpoint;
            Task.Run(() => Listen(endpoint));
        }

        public void Reset() => EndHostSelection();

        public void Dispose()
        {
            portE.OutputsChanged -= ObserveReady;
            pinControlC.FunctionChanged -= ObserveHostRouting;
            pinControlD.FunctionChanged -= ObserveDataRouting;
            pinControlE.OutputFunctionChanged -= ObserveReadyMux;
            spi.TimedSlaveClockChanged -= ObserveSlaveClock;
            spi.TimedSlaveChanging -= ObserveSlaveClock;
            lock(sync)
            {
                listener?.Dispose();
                connection?.Dispose();
                listener = connection = null;
            }
        }

        private void Listen(Socket endpoint)
        {
            try
            {
                while(true)
                {
                    using(var peer = endpoint.Accept())
                    using(var stream = new NetworkStream(peer))
                    {
                        peer.SendTimeout = 1000;
                        lock(sync)
                        {
                            if(listener == null) return;
                            connection = peer;
                            Send(peer, new byte[] { 0, 0, ready });
                        }
                        try
                        {
                            Receive(stream, peer);
                        }
                        catch(IOException error)
                        {
                            this.Log(LogLevel.Debug, "SPI host link closed: {0}", error.Message);
                        }
                        finally
                        {
                            lock(sync)
                            {
                                connection = null;
                            }
                            machine.LocalTimeSource.ExecuteInNearestSyncedState(_ => EndHostSelection());
                        }
                    }
                }
            }
            catch(ObjectDisposedException) { }
            catch(SocketException error)
            {
                this.Log(LogLevel.Error, "SPI host link stopped: {0}", error.Message);
            }
        }

        private void Receive(NetworkStream stream, Socket peer)
        {
            var header = new byte[2];
            while(ReadFully(stream, header, 0))
            {
                if(header[0] == 0 && header[1] == 0)
                {
                    machine.LocalTimeSource.ExecuteInNearestSyncedState(_ => EndHostSelection());
                    continue;
                }
                var length = header[0] | ((header[1] & ~(ChipSelectHigh | TimedBurst | ExplicitWidths)) << 8);
                if(length == 0 || length > MaxBurst) throw new IOException("Invalid SPI burst length");
                ulong interval = 0;
                if((header[1] & TimedBurst) != 0)
                {
                    var timing = new byte[sizeof(ulong)];
                    if(!ReadFully(stream, timing, 0)) return;
                    interval = BinaryPrimitives.ReadUInt64LittleEndian(timing);
                    if(interval == 0 || interval > long.MaxValue / MaxBurst)
                    {
                        throw new IOException("Invalid SPI octet interval");
                    }
                }
                byte[] widths = null;
                if((header[1] & ExplicitWidths) != 0)
                {
                    if(interval == 0) throw new IOException("SPI bit widths require a timed burst");
                    widths = new byte[length];
                    if(!ReadFully(stream, widths, 0)) return;
                    foreach(var width in widths)
                    {
                        if(width is < 1 or > 8) throw new IOException("Invalid SPI octet bit width");
                    }
                }
                var frame = new byte[length + 2];
                frame[0] = header[0];
                frame[1] = (byte)(header[1] & ~(TimedBurst | ExplicitWidths));
                if(!ReadFully(stream, frame, 2)) return;
                var octetInterval = TimeInterval.FromNanoseconds(interval);
                machine.LocalTimeSource.ExecuteInNearestSyncedState(_ =>
                {
                    lock(sync)
                    {
                        if(connection != peer) return;
                        if(interval == 0)
                        {
                            Exchange(frame);
                            Send(peer, frame);
                            return;
                        }
                        if(widths == null)
                        {
                            ExchangeTimed(frame, octetInterval, Reply);
                        }
                        else
                        {
                            ExchangeTimedBits(frame, octetInterval, widths, Reply);
                        }
                        void Reply(byte[] response)
                        {
                            lock(sync)
                            {
                                if(connection == peer) Send(peer, response);
                            }
                        }
                    }
                });
            }
        }

        private static bool ReadFully(NetworkStream stream, byte[] buffer, int offset)
        {
            while(offset < buffer.Length)
            {
                var count = stream.Read(buffer, offset, buffer.Length - offset);
                if(count == 0) return false;
                offset += count;
            }
            return true;
        }

        private void Exchange(byte[] frame)
        {
            var selectHigh = DecodeChipSelect(frame);
            for(var i = 2; i < frame.Length; i++)
            {
                frame[i] = ExchangeOctet(frame[i], selectHigh);
            }
        }

        private void ExchangeTimed(byte[] frame, TimeInterval interval, Action<byte[]> reply)
            => ExchangeTimedBits(frame, interval, null, reply);

        private void ExchangeTimedBits(byte[] frame, TimeInterval interval, byte[] widths, Action<byte[]> reply)
        {
            // The master awaits a reply before sending another burst.
            releasePendingBurst?.Invoke(false);
            var selectHigh = DecodeChipSelect(frame);
            var started = machine.ClockSource.CurrentValue.Ticks;
            var halfClockTicks = interval.Ticks / 16;
            var halfClockRemainder = interval.Ticks % 16;
            var index = 2;
            var bitsBeforeOctet = 0;
            var offset = 0;
            var wordBits = 0;
            var batchVersion = 0u;
            var nextEdgeSamples = false;
            var shiftInProgress = false;
            var replyAfterShift = false;
            var phase = BurstPhase.AwaitingLatch;
            var outgoing = IdleLevel;
            var dataPads = ConnectedDataPads;
            Action<bool> release = null;
            Action<TimeInterval> sample = null;
            Action<TimeInterval> latch = null;
            Action<TimeInterval> edge = null;
            release = Release;
            edge = StepEdge;
            releasePendingBurst = release;
            pendingTimingChange = TimingChanged;
            RefreshBatchCallbacks();
            ScheduleLatch();
            timedSelectHigh = selectHigh;
            ApplyTimedSelection();

            ulong Edge(int halfCycles) => halfClockTicks * (uint)halfCycles + (halfClockRemainder * (uint)halfCycles + 15) / 16;
            ulong Elapsed() => machine.ClockSource.CurrentValue.Ticks - started;
            int Width() => widths?[index - 2] ?? 8;
            int PendingBits() => wordBits == 0 ? Width() - offset : wordBits;
            int WireBit() => bitsBeforeOctet + offset;
            bool IsActive() => releasePendingBurst == release;

            void ScheduleAt(ulong at, Action<TimeInterval> callback)
            {
                var elapsed = Elapsed();
                machine.ScheduleAction(TimeInterval.FromTicks(at > elapsed ? at - elapsed : 0), callback);
            }

            void RefreshBatchCallbacks()
            {
                var version = ++batchVersion;
                latch = _ =>
                {
                    if(version == batchVersion) Latch();
                };
                sample = _ =>
                {
                    if(version == batchVersion) Sample();
                };
            }

            void ScheduleLatch()
            {
                phase = BurstPhase.AwaitingLatch;
                wordBits = 0;
                ScheduleAt(Edge(2 * WireBit() + 1), latch);
            }

            void Latch()
            {
                if(!IsActive()) return;
                phase = BurstPhase.Latching;
                var remaining = Width() - offset;
                wordBits = PrepareBits(remaining);
                if(!IsActive()) return;
                if(phase == BurstPhase.InterruptedLatch)
                {
                    BeginEdges(leadingRan: true);
                    return;
                }
                phase = BurstPhase.AwaitingSample;
                ScheduleAt(Edge(2 * (WireBit() + PendingBits())), sample);
            }

            void Sample()
            {
                if(!IsActive()) return;
                phase = BurstPhase.Sampling;
                var count = PendingBits();
                if(wordBits != 0)
                {
                    if(!ShiftBits(wordBits)) return;
                    preparedSelection = null;
                }
                else SampleHeldOutput(count);
                if(Advance(count)) ScheduleLatch();
            }

            int PrepareBits(int availableBits)
            {
                if(!spi.HostSlaveClockRunning || !ClockAndSelectPinsConnected) return 0;
                var selection = spi.SlaveSelectionGeneration;
                var count = spi.LatchOnChipSelect(BoardChipSelect, selectHigh, availableBits);
                if(!IsActive()) return 0;
                preparedSelection = count != 0 && selection == spi.SlaveSelectionGeneration ? selection : null;
                return preparedSelection.HasValue ? count : 0;
            }

            void SampleHeldOutput(int count)
            {
                if(dataPads.Output && spi.HostOutputLow(BoardChipSelect, selectHigh, preparedSelection))
                {
                    outgoing &= (byte)~(((1 << count) - 1) << (8 - offset - count));
                }
            }

            bool ShiftBits(int count, bool alreadyClocked = false)
            {
                if(preparedSelection != spi.SlaveSelectionGeneration) return true;
                // Partial host octets carry their wire bits in the low bits of the byte.
                var input = (byte)(frame[index] << (offset + 8 - Width()));
                var sampleEdge = 2 * (WireBit() + count);
                var clockPeriod = TimeInterval.FromTicks(Math.Max(1UL, Edge(sampleEdge + 2) - Edge(sampleEdge)));
                byte shifted;
                shiftInProgress = true;
                try
                {
                    shifted = ExchangeBits(input, count, selectHigh, clockPeriod, dataPads, alreadyClocked);
                }
                finally
                {
                    shiftInProgress = false;
                }
                var mask = (byte)(byte.MaxValue << (8 - count));
                outgoing = (byte)((outgoing & ~(mask >> offset)) | ((shifted & mask) >> offset));
                if(replyAfterShift)
                {
                    offset += count;
                    ReplyWithIdleTail();
                    return false;
                }
                return IsActive();
            }

            bool Advance(int count)
            {
                offset += count;
                var width = Width();
                if(offset < width) return true;
                frame[index++] = (byte)(outgoing >> (8 - width));
                bitsBeforeOctet += width;
                offset = 0;
                outgoing = IdleLevel;
                if(index < frame.Length) return true;
                Reply();
                return false;
            }

            void TimingChanged()
            {
                if(IsActive() && phase is not (BurstPhase.Edges or BurstPhase.Sampling))
                {
                    if(phase is BurstPhase.Latching or BurstPhase.InterruptedLatch)
                    {
                        phase = BurstPhase.InterruptedLatch;
                    }
                    else
                    {
                        BeginEdges(leadingRan: false);
                    }
                }
                // BeginEdges retires samples that used the previous pad routing.
                dataPads = ConnectedDataPads;
            }

            void BeginEdges(bool leadingRan)
            {
                // Retire earlier samples from the latched word. Only this host octet needs individual edge callbacks.
                phase = BurstPhase.Edges;
                batchVersion++;
                var elapsed = Elapsed();
                if(!RetireSamplesBefore(elapsed, out var count)) return;
                if(count != 0 && !Advance(count)) return;
                nextEdgeSamples = leadingRan || Edge(2 * WireBit() + 1) < elapsed;
                if(wordBits != 0 && count != 0 && !nextEdgeSamples) preparedSelection = null;
                ScheduleEdge();
            }

            bool RetireSamplesBefore(ulong elapsed, out int count)
            {
                var limit = PendingBits();
                var start = WireBit();
                count = 0;
                while(count < limit && Edge(2 * (start + count + 1)) < elapsed) count++;
                if(count == 0) return true;
                if(wordBits != 0) return ShiftBits(count, alreadyClocked: true);
                // The master samples the held MISO level even with the slave clock gated.
                SampleHeldOutput(count);
                return true;
            }

            void ScheduleEdge() => ScheduleAt(Edge(2 * WireBit() + (nextEdgeSamples ? 2 : 1)), edge);

            void StepEdge(TimeInterval _)
            {
                if(!IsActive()) return;
                if(!nextEdgeSamples)
                {
                    PrepareBits(1);
                    if(!IsActive()) return;
                    nextEdgeSamples = true;
                    ScheduleEdge();
                    return;
                }
                if(preparedSelection.HasValue && spi.HostSlaveClockRunning && ClockAndSelectPinsConnected)
                {
                    if(!ShiftBits(1)) return;
                    preparedSelection = null;
                }
                else SampleHeldOutput(1);
                var lastBit = offset + 1 == Width();
                if(!Advance(1)) return;
                if(lastBit)
                {
                    RefreshBatchCallbacks();
                    ScheduleLatch();
                    return;
                }
                nextEdgeSamples = false;
                ScheduleEdge();
            }

            void Release(bool finishSelection)
            {
                if(shiftInProgress)
                {
                    // RX_DATA or FRAME can release PCS before the already-clocked bits return from SPI.
                    replyAfterShift = true;
                    Detach();
                    if(finishSelection) spi.FinishTransmission();
                    return;
                }
                if(finishSelection)
                {
                    // Publish samples that preceded PCS release even if the batch callback is still pending.
                    var awaitingSample = phase == BurstPhase.AwaitingSample;
                    phase = BurstPhase.Sampling;
                    if(awaitingSample)
                    {
                        if(!RetireSamplesBefore(Elapsed(), out var clockedBits)) return;
                        offset += clockedBits;
                    }
                    preparedSelection = null;
                    spi.FinishTransmission();
                    if(!IsActive()) return;
                }
                ReplyWithIdleTail();
            }

            void ReplyWithIdleTail()
            {
                if(offset != 0)
                {
                    // Word boundaries may already have committed some bits of the current host octet.
                    frame[index] = (byte)(outgoing >> (8 - Width()));
                    index++;
                }
                for(; index < frame.Length; index++)
                {
                    frame[index] = (byte)(IdleLevel >> (8 - Width()));
                }
                Reply();
            }

            void Reply()
            {
                Detach();
                reply(frame);
            }

            void Detach()
            {
                if(!IsActive()) return;
                releasePendingBurst = null;
                pendingTimingChange = null;
            }
        }

        private void EndHostSelection()
        {
            timedSelectHigh = null;
            if(releasePendingBurst is { } release)
            {
                release(true);
            }
            else
            {
                preparedSelection = null;
                spi.FinishTransmission();
            }
        }

        private void ObserveSlaveClock()
        {
            pendingTimingChange?.Invoke();
            ApplyTimedSelection();
        }

        private void ApplyTimedSelection()
        {
            if(timedSelectHigh is { } high && ClockAndSelectPinsConnected)
            {
                spi.SelectTimedSlave(BoardChipSelect, high);
            }
        }

        private enum BurstPhase { AwaitingLatch, Latching, InterruptedLatch, AwaitingSample, Sampling, Edges }

        private static bool DecodeChipSelect(byte[] frame)
        {
            var selectHigh = (frame[1] & ChipSelectHigh) != 0;
            frame[1] = (byte)(frame[1] & ~ChipSelectHigh);
            return selectHigh;
        }

        private byte ExchangeOctet(byte value, bool selectHigh) => ExchangeBits(value, 8, selectHigh, null, ConnectedDataPads);

        private bool ClockAndSelectPinsConnected => pinControlC.IsSelected(ChipSelectPin, SPIFunction)
            && pinControlC.IsSelected(ClockPin, SPIFunction);

        private (bool Input, bool Output) ConnectedDataPads => (pinControlD.IsSelected(InputPin, SPIFunction),
            pinControlD.IsSelected(OutputPin, SPIFunction));

        private byte ExchangeBits(byte value, int count, bool selectHigh, TimeInterval? clockPeriod,
            (bool Input, bool Output) dataPads, bool alreadyClocked = false)
        {
            if(!alreadyClocked && !ClockAndSelectPinsConnected)
            {
                return IdleLevel;
            }
            var input = !spi.InputUsesSOUT && dataPads.Input ? value : IdleLevel;
            var drivesSoC = !spi.OutputUsesSIN && dataPads.Output;
            var output = alreadyClocked && clockPeriod is { } period
                ? spi.CommitClockedSlaveBits(input, count, BoardChipSelect, selectHigh, period)
                : spi.TransmitOnChipSelect(input, count, BoardChipSelect, selectHigh, clockPeriod);
            return drivesSoC ? output : IdleLevel;
        }

        private void ObserveHostRouting(int pin)
        {
            if(pin is not (ClockPin or ChipSelectPin)) return;
            // Retire earlier samples before a PCS remux discards the partial slave word.
            ObserveSlaveClock();
            if(pin == ChipSelectPin && !pinControlC.IsSelected(pin, SPIFunction))
            {
                preparedSelection = null;
                spi.FinishTransmission();
            }
        }

        private void ObserveReadyMux(int pin)
        {
            if(pin == ReadyPin)
            {
                UpdateReady();
            }
        }

        private void ObserveDataRouting(int pin)
        {
            if(pin is InputPin or OutputPin)
            {
                pendingTimingChange?.Invoke();
            }
        }

        private void ObserveReady(uint _) => UpdateReady();

        private void UpdateReady()
        {
            var next = (byte)(pinControlE.IsSelected(ReadyPin, GPIOFunction) && portE.IsDrivingHigh(ReadyPin) ? 1 : 0);
            lock(sync)
            {
                if(next == ready) return;
                ready = next;
                if(connection != null) Send(connection, new byte[] { 0, 0, ready });
            }
        }

        private static void Send(Socket peer, byte[] data)
        {
            try
            {
                for(var sent = 0; sent < data.Length;)
                {
                    var count = peer.Send(data, sent, data.Length - sent, SocketFlags.None);
                    if(count == 0) throw new SocketException((int)SocketError.ConnectionReset);
                    sent += count;
                }
            }
            catch(SocketException)
            {
                peer.Dispose();
            }
            catch(ObjectDisposedException) { }
        }

        // The ARK master sends one 64-word FIFO batch at a time.
        private const int MaxBurst = 256;
        private const byte ChipSelectHigh = 1 << 7; // Bit 15 of the host-to-MCU length word.
        private const byte TimedBurst = 1 << 6;
        private const byte ExplicitWidths = 1 << 5;
        private const int BoardChipSelect = 0; // PC3 is wired to the SoC's chip-select output.
        private const int ClockPin = 2, ChipSelectPin = 3, OutputPin = 6, InputPin = 7, ReadyPin = 3;
        private const uint GPIOFunction = 1, SPIFunction = 5;
        private const byte IdleLevel = 0xff;
        private readonly object sync = new object();
        private readonly IMachine machine;
        private readonly YuntuSPI spi;
        private readonly YuntuGPIO portE;
        private readonly YuntuPinControl pinControlC, pinControlD, pinControlE;
        private Socket listener, connection;
        private Action<bool> releasePendingBurst;
        // The master holds PCS between FIFO bursts, including across a slave reset.
        private bool? timedSelectHigh;
        // A gated sampling edge can leave the bit latched across host FIFO batches under one PCS.
        private uint? preparedSelection;
        private Action pendingTimingChange;
        private byte ready;
    }
}
