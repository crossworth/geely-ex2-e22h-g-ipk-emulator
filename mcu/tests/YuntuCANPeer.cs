using System;
using System.Collections.Generic;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.CAN;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Time;

namespace Antmicro.Renode
{
    // A second node on CAN0 at 500 kbit/s. Only PE4 and PE5 carry frames.
    internal sealed class YuntuCANPeer : IDisposable
    {
        internal YuntuCANPeer(IMachine machine, uint responseId)
        {
            this.machine = machine;
            this.responseId = responseId;
            can = (YuntuFlexCAN)machine["sysbus.can0"];
            port = (YuntuGPIO)machine["sysbus.gpioe"];
            mux = (YuntuPinControl)machine["sysbus.pctrle"];
            WaitForIdle();
            hostAck = can.HostAckEnabled;
            can.SetHostAck(false);
            port.OnGPIO(RX, true);
            mux.FunctionChanged += ObserveMux;
            port.DrivenLowChanged += Observe;
        }

        internal List<(byte[] Data, TimeInterval Time, TimeInterval Start)> Responses { get; } = new();
        internal event Action<uint, byte[], TimeInterval> FrameCompleted;
        internal TimeInterval LastRequestStart { get; private set; }
        internal TimeInterval LastRequestEnd { get; private set; }
        internal bool InRequestAck => outgoing != null && trace != null && trailer == 1;

        internal void Send(uint id, byte[] data)
        {
            if(error != null) throw new RecoverableException(error);
            if(!Connected) throw new RecoverableException("CAN0 requires PE4 and PE5 in ALT5");
            requests.Enqueue(YuntuCANWire.Classic(id, data));
            if(trace == null) Start();
        }

        internal void Exchange(uint requestId, IEnumerable<byte[]> frames, uint milliseconds)
        {
            foreach(var data in frames) Send(requestId, data);
            EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMilliseconds(milliseconds));
            CheckPending();
        }

        internal void CheckPending()
        {
            if(error != null) throw new RecoverableException(error);
            if(requests.Count != 0) throw new RecoverableException($"{requests.Count} CAN0 frames still pending at {Now.Ticks} ns");
        }

        internal void Finish()
        {
            // Preserve the last ACK if a periodic frame straddles the end of the replay.
            if(trace != null) WaitForIdle();
            CheckPending();
        }

        public void Dispose()
        {
            mux.FunctionChanged -= ObserveMux;
            port.DrivenLowChanged -= Observe;
            trace = null;
            port.ReleaseExternalInput(RX);
            can.SetHostAck(hostAck);
        }

        private bool Connected => mux.IsSelected(RX, 5) && mux.IsSelected(TX, 5);
        private TimeInterval Now => machine.ClockSource.CurrentValue;

        internal static void CheckReset(IMachine machine)
        {
            var muxC = (YuntuPinControl)machine["sysbus.pctrlc"];
            var muxE = (YuntuPinControl)machine["sysbus.pctrle"];
            if(muxE.SelectedFunction(RX) != 0 || muxE.SelectedFunction(TX) != 0 ||
                muxC.SelectedFunction(6) != 0 || muxC.SelectedFunction(7) != 0)
            {
                throw new RecoverableException("Reset must release the CAN0 and CAN1 pins");
            }
            foreach(var name in new[] { "can0", "can1" })
            {
                var can = (YuntuFlexCAN)machine[$"sysbus.{name}"];
                if(can.Mailbox0To15.IsSet || can.Mailbox16To31.IsSet || can.Mailbox32To47.IsSet ||
                    can.Mailbox48To63.IsSet || can.EnhancedFifoIRQ.IsSet || can.BusError.IsSet ||
                    can.ErrorWarning.IsSet || can.WakeUp.IsSet || can.ReadDoubleWord(0x24) != 0 ||
                    can.ReadDoubleWord(0x28) != 0 || can.ReadDoubleWord(0x2c) != 0 || can.ReadDoubleWord(0x30) != 0)
                {
                    throw new RecoverableException($"Reset must clear {name} IRQs, masks and mailbox flags");
                }
            }
        }

        private void WaitForIdle()
        {
            // Attach between frames even if the firmware is already sending periodic traffic.
            var changed = false;
            void Watch(uint _) => changed |= port.IsDrivingLow(TX);
            port.DrivenLowChanged += Watch;
            try
            {
                for(var attempt = 0; attempt < 50; attempt++)
                {
                    changed = !port.IsDrivingHigh(TX);
                    EmulationManager.Instance.CurrentEmulation.RunFor(TimeInterval.FromMicroseconds(40u));
                    if(trace == null && !changed && Connected && port.IsDrivingHigh(TX)) return;
                }
                throw new RecoverableException("CAN0 did not reach idle on PE5");
            }
            finally
            {
                port.DrivenLowChanged -= Watch;
            }
        }

        private void ObserveMux(int pin)
        {
            // A remux can disconnect a request between the last EOF sample and Complete.
            if((pin == RX || pin == TX) && !Connected && requests.Count != 0 && error == null)
            {
                Fail($"PE{pin} left ALT5 with a request pending");
            }
        }

        private void Observe(uint _)
        {
            var low = port.IsDrivingLow(TX);
            if(low == txLow) return;
            txLow = low;
            if(!Connected || (!low && !port.IsDrivingHigh(TX)))
            {
                port.OnGPIO(RX, true);
                return;
            }
            if(trace == null)
            {
                if(low) Start();
                return;
            }
            lastEdge = Now.Ticks;
            if((lastEdge - start) % BitTicks != 0)
            {
                Fail("PE5 changed outside a bit boundary");
                return;
            }
            UpdateBus();
        }

        private void Start()
        {
            if(error != null) return;
            trace = new YuntuCANPinTrace();
            start = Now.Ticks;
            requests.TryPeek(out outgoing);
            index = trailer = 0;
            NextBit(TimeInterval.Empty);
        }

        // Only the CRC-validated receiver drives the ACK slot.
        private bool NextHigh => outgoing != null ? outgoing[index] : trailer != 1;

        private void UpdateBus()
        {
            var high = driverHigh && !txLow;
            if(high != port.IsExternalHigh(RX)) port.OnGPIO(RX, high);
        }

        private bool FrameConnected()
        {
            if(trace == null) return false;
            if(Connected) return true;
            // A reset can release the mux between a sample and the next bit boundary.
            trace = null;
            outgoing = null;
            txLow = false;
            port.OnGPIO(RX, true);
            return false;
        }

        private void Sample(TimeInterval _)
        {
            if(!FrameConnected()) return;
            var high = !port.IsDrivingLow(TX);
            if(trailer == 0)
            {
                if(outgoing != null && driverHigh && !high)
                {
                    if(!trace.IdentifierBit)
                    {
                        Fail("CAN0 drove a dominant bit outside arbitration");
                        return;
                    }
                    // Keep the queued request for the first slot after the winning frame.
                    outgoing = null;
                }
                if(trace.Push(high && driverHigh)) trailer = 1;
                if(trace.Error != null)
                {
                    Fail(trace.Error);
                    return;
                }
            }
            else
            {
                var expectACK = trailer == 1 && outgoing != null;
                if(high == expectACK)
                {
                    Fail(trailer == 1 ? "wrong PE5 level in ACK slot" : "dominant ACK delimiter or EOF");
                    return;
                }
                if(outgoing != null && trailer <= 2 && lastEdge != start + (ulong)index * BitTicks)
                {
                    Fail("PE5 ACK must occupy exactly one bit");
                    return;
                }
                if(++trailer == 10)
                {
                    machine.ScheduleAction(SampleTail, Complete);
                    return;
                }
            }
            index++;
            // Only transitions need a boundary callback. Sample unchanged bits directly.
            if(driverHigh == NextHigh) machine.ScheduleAction(BitTime, Sample);
            else machine.ScheduleAction(SampleTail, NextBit);
        }

        private void NextBit(TimeInterval _)
        {
            if(!FrameConnected()) return;
            driverHigh = NextHigh;
            txLow = port.IsDrivingLow(TX);
            UpdateBus();
            machine.ScheduleAction(SampleDelay, Sample);
        }

        private void Complete(TimeInterval _)
        {
            if(!FrameConnected()) return;
            if(Now.Ticks != start + (ulong)(index + 1) * BitTicks)
            {
                Fail("incorrect EOF timing");
                return;
            }
            var frameStart = TimeInterval.FromTicks(start);
            if(outgoing != null)
            {
                LastRequestStart = frameStart;
                LastRequestEnd = Now;
                requests.Dequeue();
                outgoing = null;
            }
            else if(trace.Id == responseId) Responses.Add((trace.Data, Now, frameStart));
            FrameCompleted?.Invoke(trace.Id, trace.Data, frameStart);
            machine.ScheduleAction(Intermission, Release);
        }

        private void Release(TimeInterval _)
        {
            if(trace == null) return;
            trace = null;
            if(requests.Count != 0 || port.IsDrivingLow(TX)) Start();
        }

        private void Fail(string reason)
        {
            error = $"CAN0 at {Now.Ticks} ns, bit {index}: {reason}";
            trace = null;
            outgoing = null;
            port.OnGPIO(RX, true);
        }

        private const int RX = 4, TX = 5;
        private const ulong BitTicks = TimeInterval.TicksPerSecond / 500_000;
        private static readonly TimeInterval BitTime = TimeInterval.FromNanoseconds(2_000);
        private static readonly TimeInterval SampleDelay = TimeInterval.FromNanoseconds(1_625);
        private static readonly TimeInterval SampleTail = TimeInterval.FromNanoseconds(375);
        private static readonly TimeInterval Intermission = TimeInterval.FromMicroseconds(6u);
        private readonly IMachine machine;
        private readonly uint responseId;
        private readonly YuntuFlexCAN can;
        private readonly YuntuGPIO port;
        private readonly YuntuPinControl mux;
        private readonly bool hostAck;
        private readonly Queue<bool[]> requests = new();
        private YuntuCANPinTrace trace;
        private bool[] outgoing;
        private int index, trailer;
        private ulong start, lastEdge;
        private bool txLow, driverHigh;
        private string error;
    }
}
