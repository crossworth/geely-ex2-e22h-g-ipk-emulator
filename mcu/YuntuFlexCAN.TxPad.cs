using System;
using Antmicro.Renode.Core.CAN;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.CAN
{
    public sealed partial class YuntuFlexCAN
    {
        private void RefreshTransmitPad()
        {
            pinPort?.SetPeripheralDrive(1u << txPin, pinFunction, ProtocolPrescalerRunning ? transmitHigh : null);
        }

        private void ResetTransmitPad()
        {
            transmitPadGeneration++;
            transmitHigh = true;
            RefreshTransmitPad();
        }

        private void StartLosingArbitration(CANMessageFrame contender, CANMessageFrame winner, BitTiming timing)
        {
            // Arbitration always runs at the nominal rate. The first differing bit
            // is recessive for the losing transmitter, which then becomes a receiver.
            EncodeWireFrame(contender, UseISOCanFD, transmitBits);
            EncodeWireFrame(winner, true, peerBits);
            StartTransmitPad(timing, transmitBits.AsSpan().CommonPrefixLength(peerBits) + 1, 0);
        }

        private void StartTransmitPad(BitTiming timing, int nominal, int data, bool joinAtIdentifier = false)
        {
            if(pinPort == null) return;
            var generation = ++transmitPadGeneration;
            var start = machine.ClockSource.CurrentValue;
            var (bit, tail, _) = NominalBitTiming;
            var wire = new FDWireTiming(nominal, data, (bit, tail), DataBitTiming);
            var index = 0;
            Action<TimeInterval> next = null;
            next = Advance;
            Advance(TimeInterval.Empty);

            void Advance(TimeInterval _)
            {
                if(generation != transmitPadGeneration) return;
                // A peer that supplied SOF in the third intermission bit already drives the bus.
                transmitHigh = (joinAtIdentifier && index == 0) || transmitBits[index] != 0;
                RefreshTransmitPad();
                if(generation != transmitPadGeneration) return;

                // The delimiter, ACK slot and EOF are all recessive on the transmitter's pin.
                // Schedule only transitions, rounding each absolute deadline from SOF.
                do
                {
                    index++;
                    if(index >= wire.BitsThroughCRC) return;
                } while((transmitBits[index] != 0) == transmitHigh);
                var deadline = start + timing.DurationCycles(wire.BitStart(index));
                var now = machine.ClockSource.CurrentValue;
                machine.ScheduleAction(deadline > now ? deadline - now : TimeInterval.Empty, next);
            }
        }

        private void TransmitPadError(Transmission selected, FDWireTiming wire, int index, TimeInterval start, bool arbitrationStuff)
        {
            // Discard the original ACK and EOF callbacks before publishing an error IRQ.
            var generation = ++wireTransmitGeneration;
            var timing = selected.Timing;
            var flagCycle = wire.ErrorFlagStart((index, wire.TransmitSampleCycle(index)));
            var flag = start + timing.DurationCycles(flagCycle);
            if(arbitrationStuff) ReportArbitrationStuffError();
            else ReportRecessiveBitError(fastPhase: wire.IsDataPhase(index));
            if(generation != wireTransmitGeneration) return;
            selected.SetFrameCycle(flagCycle);
            MonitorTransmitError(selected, generation, flag - machine.ClockSource.CurrentValue);
        }

        private void MonitorTransmitError(Transmission selected, uint generation, TimeInterval delay, bool missingAck = false)
        {
            var flag = machine.ClockSource.CurrentValue + delay;
            MarkTransmissionFailed(selected, delay);
            if(generation != wireTransmitGeneration) return;

            MonitorPadFrameEnd(selected.Timing, NominalBitTiming.Tail, offset => flag + selected.DurationUntilCycles(offset),
                selected.PassiveAtStart ? PadFrameEnd.PassiveError : PadFrameEnd.ActiveError, (elapsed, joinAtIdentifier) =>
                {
                    selected.AdvanceBits(elapsed);
                    ResumeAfterError(selected, TransmissionErrorPassive, joinAtIdentifier);
                }, missingAck);
        }

        private void DriveAcknowledgement() => DriveDominant(SocketBitTime(1));

        private void DriveErrorFlag(TimeInterval delay, TimeInterval duration)
        {
            if(delay == TimeInterval.Empty)
            {
                DriveDominant(duration);
                return;
            }

            // The error is sampled before the flag starts. Cancel the remaining
            // stuffed data edges and hold TXD recessive through the sample tail.
            var generation = ++transmitPadGeneration;
            transmitHigh = true;
            RefreshTransmitPad();
            machine.ScheduleAction(delay, _ =>
            {
                if(generation == transmitPadGeneration) DriveDominant(duration);
            });
        }

        private void DriveDominant(TimeInterval duration)
        {
            var generation = ++transmitPadGeneration;
            transmitHigh = false;
            RefreshTransmitPad();
            if(generation != transmitPadGeneration) return;
            machine.ScheduleAction(duration, _ =>
            {
                if(generation == transmitPadGeneration) ResetTransmitPad();
            });
        }

        private readonly byte[] transmitBits = new byte[MaximumFDWireBits];
        private readonly byte[] peerBits = new byte[MaximumFDWireBits];
        private uint transmitPadGeneration;
        private bool transmitHigh = true;
    }
}
