using System;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.CAN
{
    public sealed partial class YuntuFlexCAN
    {
        private void ObserveDominantEdge()
        {
            // After two recessive intermission samples a peer's SOF can arrive before
            // our third bit ends. Synchronize to that edge, including on clock drift.
            if(intermissionSOF is { } release)
            {
                intermissionSOF = null;
                release();
            }
            if(padReception != null)
            {
                // GPIO may have registered the next SOF before the receiver scheduled
                // the end of intermission at exactly the same virtual instant.
                if(padReception.ReleaseAt != machine.ClockSource.CurrentValue)
                {
                    padReception.Synchronize();
                    return;
                }
                padReception.Release();
            }
            if(power.LowPowerRequested || !CanReceiveOnWire || !ExternalReceptionEnabled) return;
            var now = machine.ClockSource.CurrentValue;
            if(wireScheduled && (arbitrationAt == null || now >= arbitrationAt))
            {
                if(externalBusState == ExternalBusState.Finishing) pendingPadStart = now;
                return;
            }

            arbitrationAt = null;
            wireScheduled = true;
            transmitSuspendedUntil = null;
            externalBusState = ExternalBusState.Receiving;
            padReception = new PadReception(this);
            padReception.Start();
        }

        private void CancelPadReception()
        {
            if(padReception == null) return;
            intermissionSOF = null;
            padReception = null;
            EndFrameCounter();
            wireScheduled = false;
            externalBusState = ExternalBusState.Idle;
            // A partial frame can still be on RXD after the pin or clock returns.
            busIntegrationPending = NeedsBusIntegration;
            ClearBusIntegrationWindow();
        }

        private enum PadFrameEnd { Intermission, Overload, ActiveError, PassiveError }

        // RX and TX use the same nominal-rate flag, delimiter and intermission.
        // All deadlines refer to the original frame clock, even after an overload.
        private void MonitorPadFrameEnd(BitTiming timing, ulong tail, Func<ulong, TimeInterval> atCycle,
            PadFrameEnd state, Action<int, bool> release, bool missingAck = false)
        {
            var owner = padReception;
            var generation = wireTransmitGeneration;
            var receiving = owner != null;
            var elapsed = state == PadFrameEnd.ActiveError ? ActiveErrorFlagBits : 0;
            var equalBits = state == PadFrameEnd.PassiveError ? 0 : ActiveErrorFlagBits;
            var recessive = state == PadFrameEnd.Intermission ? ErrorDelimiterBits : 0;
            var dominant = 0;
            var previousDominant = false;
            if(state == PadFrameEnd.Overload) SignalFlag(overload: true);
            SampleNext();

            bool Attached() => owner == padReception && generation == wireTransmitGeneration;
            TimeInterval Boundary(int bits) => atCycle(timing.BitCycles(bits));

            void SignalFlag(bool overload)
            {
                var active = overload || !TransmissionErrorPassive;
                if(!overload)
                {
                    if(receiving) ReportReceiveError(ReceiveError.Form);
                    else ReportTransmitFormError();
                    if(!Attached() || TransmissionBusOff) return;
                }
                state = overload ? PadFrameEnd.Overload : active ? PadFrameEnd.ActiveError : PadFrameEnd.PassiveError;
                missingAck = false;
                recessive = 0;
                if(!active)
                {
                    equalBits = 0;
                    return;
                }
                var start = Boundary(elapsed);
                elapsed += ActiveErrorFlagBits;
                if(CanTransmitOnWire)
                {
                    DriveErrorFlag(start - machine.ClockSource.CurrentValue, Boundary(elapsed) - start);
                }
            }

            void SampleNext()
            {
                var sample = atCycle(timing.BitCycles(++elapsed) - tail);
                machine.ScheduleAction(sample - machine.ClockSource.CurrentValue, _ =>
                {
                    if(!Attached()) return;
                    var low = RxPadDominant;
                    if(equalBits < ActiveErrorFlagBits)
                    {
                        // A passive flag ends after six consecutive bits of either polarity.
                        equalBits = low == previousDominant ? equalBits + 1 : 1;
                        previousDominant = low;
                        if(low && missingAck && !TransmissionBusOff)
                        {
                            // An error-passive transmitter is exempt only for an isolated missing ACK.
                            missingAck = false;
                            ReportDominantErrorExtension();
                        }
                    }
                    else if(!low)
                    {
                        dominant = 0;
                        recessive++;
                    }
                    else if(recessive == 0)
                    {
                        // A later peer flag can extend our run. CAN 2.0 B fault confinement
                        // rules 2 and 6 count a late error delimiter and each group of eight.
                        dominant++;
                        var lateErrorDelimiter = receiving && dominant == 1 && state is PadFrameEnd.ActiveError or PadFrameEnd.PassiveError;
                        if(!TransmissionBusOff && (dominant % 8 == 0 || lateErrorDelimiter))
                        {
                            ReportDominantErrorExtension(receiving);
                        }
                    }
                    else
                    {
                        // Only the last delimiter bit and the first two intermission bits request overload.
                        SignalFlag(overload: recessive >= ErrorDelimiterBits - 1);
                    }
                    if(!Attached()) return;
                    if(TransmissionBusOff)
                    {
                        ScheduleWireTransmitAction(Boundary(elapsed) - machine.ClockSource.CurrentValue, () => release(elapsed, false), generation);
                    }
                    else if(recessive == RecessiveSequenceBits - 1)
                    {
                        // The third intermission bit may already be the SOF of the next frame.
                        var end = elapsed + 1;
                        intermissionSOF = Finish;
                        machine.ScheduleAction(Boundary(end) - machine.ClockSource.CurrentValue, __ =>
                        {
                            if(intermissionSOF != Finish) return;
                            intermissionSOF = null;
                            Finish();
                        });
                        void Finish()
                        {
                            if(!Attached()) return;
                            var thirdSample = atCycle(timing.BitCycles(end) - tail);
                            release(end, machine.ClockSource.CurrentValue <= thirdSample);
                        }
                    }
                    else SampleNext();
                });
            }
        }

        private Action intermissionSOF;
        private PadReception padReception;
        private TimeInterval? pendingPadStart;
        private bool waitForRxMux;

        private sealed class PadReception
        {
            public PadReception(YuntuFlexCAN controller, Transmission contender = null)
            {
                can = controller;
                this.contender = contender;
                generation = can.wireTransmitGeneration;
                receiver = new WireReceiver(can.FlexibleDataRateEnabled, can.UseISOCanFD);
                (bit, tail, quantum) = can.NominalBitTiming;
                timing = new BitTiming(can.ProtocolEngineClock, bit);
                if(contender != null)
                {
                    var offset = can.TransceiverDelayCompensationOffset;
                    var dataTiming = can.DataBitTiming;
                    transmitTiming = new FDWireTiming(contender.Layout.Nominal, contender.Layout.Data, (bit, tail),
                        dataTiming, can.TransceiverDelayCompensationEnabled && offset > 0 && offset < dataTiming.Bit ? offset : null);
                }
                jump = timing.DurationCycles(can.NominalJumpWidth() * quantum);
                if(can.FlexibleDataRateEnabled) data = can.DataResynchronizationPhase(1);
                triple = can.TripleSamplingEnabled && bit - tail > 2 * quantum;
                origin = Now;
                highResolution = can.CaptureStartTimestamp(false);
            }

            public bool Valid { get; private set; }
            public TimeInterval? ReleaseAt { get; private set; }

            public void Release(bool joinAtIdentifier = false)
            {
                can.padReception = null;
                can.EndIntermission(timing.Duration(RecessiveSequenceBits), joinAtIdentifier);
            }

            public void Start()
            {
                if(contender == null)
                {
                    can.StartFrameCounter();
                    ArmTimestamp();
                }
                ArmSample();
            }

            public void Synchronize()
            {
                if(Valid || can.externalBusState == ExternalBusState.Finishing || ReleaseAt.HasValue || !previousHigh || synchronized) return;
                // A recessive-to-dominant transition can correct the bit boundary once.
                // Keep the phase relative to SOF so fractional clock periods do not drift.
                var now = Now;
                var start = Boundary(index);
                var limit = fast ? timing.DurationCycles((ulong)data.JumpWidth) : jump;
                if(now < start)
                {
                    var advance = start - now;
                    var correction = advance < limit ? advance : limit;
                    origin -= correction;
                    can.ResynchronizeFrameCounter(correction, earlier: true);
                }
                else
                {
                    if(now < start + timing.DurationCycles(fast ? (ulong)data.Quantum : quantum) || now >= SampleTime(0)) return;
                    var delay = now - start;
                    var correction = delay < limit ? delay : limit;
                    origin += correction;
                    can.ResynchronizeFrameCounter(correction, earlier: false);
                }
                synchronized = true;
                if(timestampAt.HasValue) ArmTimestamp();
                ArmSample();
            }

            private void ArmTimestamp()
            {
                var deadline = Boundary(TimestampCaptureBit);
                timestampAt = deadline;
                At(deadline, () =>
                {
                    if(timestampAt != deadline) return;
                    timestampAt = null;
                    timestamp = can.CaptureFrameTimestamp();
                });
            }

            private TimeInterval Now => can.machine.ClockSource.CurrentValue;
            private ulong BeforeSample => fast ? (ulong)data.Sample : bit - tail;
            // Project nominal bits after this boundary. The data phase advances only
            // when the corresponding bits have actually arrived at the pin.
            private TimeInterval Boundary(int offset) => origin + timing.DurationCycles(cycles + timing.BitCycles(offset - index));
            private TimeInterval SampleTime(int earlierQuanta)
            {
                var sample = contender == null ? cycles + BeforeSample : transmitTiming.TransmitSampleCycle(index);
                return origin + timing.DurationCycles(sample - (ulong)earlierQuanta * quantum);
            }

            private void At(TimeInterval deadline, Action action)
            {
                var now = Now;
                can.machine.ScheduleAction(deadline > now ? deadline - now : TimeInterval.Empty, _ =>
                {
                    // Reset, clock gating and remux detach this receiver, including pending move-in.
                    if(Attached) action();
                });
            }

            private bool Attached => contender == null ? can.padReception == this
                : generation == can.wireTransmitGeneration && contender == can.pendingTransmission && contender.State == TransmissionState.OnWire
                    && !contender.OutputInterrupted && can.ReceptionPinSelected;

            private void ArmSample()
            {
                if(contender != null)
                {
                    // On the wired bus only recessive bits can be overridden by another driver.
                    var ack = transmitTiming.BitsThroughCRC;
                    while(index < ack && can.transmitBits[index] == 0) index++;
                    // With TDC the last switched bit (CRC delimiter) has no bit comparison.
                    if(index == ack - 1 && contender.Frame.BitRateSwitch && can.TransceiverDelayCompensationEnabled) index++;
                    // EndAckSlot handles ACK. The transmitter still monitors the delimiter and all seven EOF bits.
                    if(index == ack) index++;
                    if(index > ack + AfterAckBits) return;
                }
                var expected = ++sampleGeneration;
                if(triple && !receiver.FD && (contender == null || !contender.Frame.FDFormat || index <= contender.Layout.FormatBit))
                {
                    var highCount = 0;
                    At(SampleTime(2), () => { if(!can.RxPadDominant) highCount++; });
                    At(SampleTime(1), () => { if(!can.RxPadDominant) highCount++; });
                    At(SampleTime(0), () =>
                    {
                        if(expected == sampleGeneration) Sample(highCount + (can.RxPadDominant ? 0 : 1) >= 2);
                    });
                }
                else
                {
                    At(SampleTime(0), () =>
                    {
                        if(expected == sampleGeneration) Sample(!can.RxPadDominant);
                    });
                }
            }

            private void Sample(bool high)
            {
                if(contender != null)
                {
                    if(high)
                    {
                        index++;
                        ArmSample();
                        return;
                    }
                    if(index > transmitTiming.BitsThroughCRC)
                    {
                        can.TransmitPadError(contender, transmitTiming, index, origin, arbitrationStuff: false);
                        return;
                    }
                    // Reconstruct the shared prefix only on a mismatch. Stuff bits and
                    // everything after the arbitration field are subject to bit monitoring.
                    for(var i = 0; i < index && !receiver.ArbitrationComplete; i++)
                    {
                        receiver.Push(can.transmitBits[i] != 0);
                    }
                    if(!receiver.ArbitrationBit)
                    {
                        can.TransmitPadError(contender, transmitTiming, index, origin, arbitrationStuff: !receiver.ArbitrationComplete);
                        return;
                    }
                    LoseArbitration();
                    if(can.padReception != this) return;
                }
                previousHigh = high;
                synchronized = false;
                // Both an error and the CRC delimiter return to nominal timing after the sample.
                cycles += BeforeSample + tail;
                index++;
                if(index == 1 && high)
                {
                    // The dominant pulse ended before the SOF sample.
                    Finish(index);
                    return;
                }

                if(trailer == 0)
                {
                    if(receiver.Push(high))
                    {
                        if(receiver.ProtocolException && can.ProtocolExceptionEnabled)
                        {
                            can.CancelPadReception();
                            can.UpdateBusIntegration();
                            return;
                        }
                        if(receiver.Error is { } error && !(receiver.FD && error == ReceiveError.CRC))
                        {
                            // A CRC error is signalled after the delimiter, ACK slot and ACK delimiter.
                            Reject(error, index + (error == ReceiveError.CRC ? 3 : 0));
                            return;
                        }
                        trailer = 1;
                    }
                    if(receiver.BitRateSwitch)
                    {
                        if(!fast)
                        {
                            var mixed = bit - tail + (ulong)data.Tail;
                            can.StartFrameCounter(new[] { (1, mixed), (MaximumFDWireBits, (ulong)(data.Sample + data.Tail)) },
                                synchronize: false);
                            fast = true;
                        }
                        cycles = cycles - tail + (ulong)data.Tail;
                    }
                    if(receiver.ReservedNext && can.HighResolutionCapture == TimestampCapturePoint.ReservedBit)
                    {
                        At(Boundary(index), () => highResolution = can.ReadHighResolutionTimer());
                    }
                    if(receiver.CRCNext) scanAt = index + can.TransmitArbitrationDelay;
                }
                else
                {
                    // CRC delimiter, ACK slot, ACK delimiter, then seven EOF bits.
                    if(!high && trailer != 2 && trailer != 10)
                    {
                        Reject(ReceiveError.Form, index);
                        return;
                    }
                    if(trailer == 1 && receiver.Error == ReceiveError.CRC)
                    {
                        Reject(ReceiveError.CRC, index + 3);
                        return;
                    }
                    if(fast) ReturnToNominalRate();
                    fast = false;
                    if(trailer == 1 && can.CanTransmitOnWire)
                    {
                        var ack = Boundary(index);
                        var duration = Boundary(index + 1) - ack;
                        At(ack, () => can.DriveDominant(duration));
                    }
                    if(trailer == 2 && high && can.ListenOnly)
                    {
                        At(Boundary(index), can.ReportMissingPeerAcknowledgement);
                        Finish(index + ErrorFrameBits + IntermissionBits);
                        return;
                    }
                    if(trailer == 9)
                    {
                        At(Boundary(index), () =>
                        {
                            Valid = true;
                            if(can.HighResolutionCapture == TimestampCapturePoint.EndOfFrame)
                            {
                                highResolution = can.ReadHighResolutionTimer();
                            }
                        });
                    }
                    if(trailer == 10)
                    {
                        At(Boundary(index), () =>
                        {
                            Deliver();
                            if(Attached)
                            {
                                can.MonitorPadFrameEnd(timing, tail, offset => origin + timing.DurationCycles(cycles + offset),
                                    high ? PadFrameEnd.Intermission : PadFrameEnd.Overload, (_, joinAtIdentifier) => Release(joinAtIdentifier));
                            }
                        });
                        return;
                    }
                    trailer++;
                }
                if(index == scanAt) At(Boundary(index), () => can.ScanTransmitPriorityStatus());
                ArmSample();
            }

            private void LoseArbitration()
            {
                var selected = contender;
                contender = null;
                cycles = timing.BitCycles(index);
                if(selected.Timestamp.HasValue) timestamp = selected.Timestamp.Value;
                else ArmTimestamp();
                can.wireTransmitGeneration++;
                can.localTransmitOwnsWire = false;
                can.externalBusState = ExternalBusState.Receiving;
                can.pendingTransmission = selected.ForRetry();
                can.padReception = this;
                // Discard the losing frame's planned BRS while retaining the current bit phase.
                if(selected.Layout.Data != 0) can.StartFrameCounter(new[] { (1, bit) }, synchronize: false);
                can.ResetTransmitPad();
                if(selected.AbortRequested && can.padReception == this) can.CompleteMailboxAbort(selected.Offset);
            }

            private void Deliver()
            {
                can.externalBusState = ExternalBusState.Finishing;
                var frame = receiver.Frame;
                if(can.CompleteReceiveProtocol(frame) && can.padReception == this)
                {
                    can.HandleReceivedFrame(frame, new FrameTimestamps(timestamp, highResolution),
                        scheduleMoveIn: moveIn => At(Boundary(index + 1), moveIn), timedMailboxMoveIn: !frame.RemoteFrame);
                }
            }

            private void ReturnToNominalRate()
            {
                can.StartFrameCounter(new[] { (1, (ulong)data.Sample + tail) }, synchronize: false);
            }

            private void Reject(ReceiveError error, int flagBit)
            {
                if(fast) ReturnToNominalRate();
                can.externalBusState = ExternalBusState.Finishing;
                var passive = can.TransmissionErrorPassive;
                if(can.CanTransmitOnWire && !passive)
                {
                    var flag = Boundary(flagBit);
                    can.DriveErrorFlag(flag - Now, Boundary(flagBit + ActiveErrorFlagBits) - flag);
                }
                if(!Attached) return;
                var start = cycles + timing.BitCycles(flagBit - index);
                can.MonitorPadFrameEnd(timing, tail, offset => origin + timing.DurationCycles(start + offset),
                    passive ? PadFrameEnd.PassiveError : PadFrameEnd.ActiveError, (_, joinAtIdentifier) => Release(joinAtIdentifier));
                can.ReportReceiveError(error, fast);
            }

            private void Finish(int endBit)
            {
                ReleaseAt = Boundary(endBit);
                At(ReleaseAt.Value, () => Release());
            }

            private readonly YuntuFlexCAN can;
            private readonly uint generation;
            private readonly FDWireTiming transmitTiming;
            private Transmission contender;
            private readonly WireReceiver receiver;
            private readonly BitTiming timing;
            private readonly ReplaySamplePhase data;
            private readonly ulong bit, tail, quantum;
            private readonly TimeInterval jump;
            private readonly bool triple;
            private TimeInterval origin;
            private TimeInterval? timestampAt;
            private ulong cycles;
            private int index, trailer, sampleGeneration, scanAt;
            private bool previousHigh, synchronized, fast;
            private uint? highResolution;
            private ushort timestamp;
        }
    }
}
