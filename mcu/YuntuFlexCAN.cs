using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using Antmicro.Renode.Core;
using Antmicro.Renode.Core.CAN;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.DMA;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.CAN
{
    public sealed partial class YuntuFlexCAN : IPKFlexCAN, ICAN, IBytePeripheral, IDisposable
    {
        public YuntuFlexCAN(IMachine machine, YuntuPinControl pinControl, int rxPin, int txPin, uint pinFunction,
            YuntuDMA dma, int rxRequest, YuntuIPC clocks, int clockIndex, YuntuPowerController power,
            uint numberOfMessageBuffers = 64, uint enhancedRxFifoSize = 20, bool supportsPretendedNetworking = false,
            YuntuGPIO rxPort = null)
            : base(machine, numberOfMessageBuffers, enhancedRxFifoSize, NominalBitRate, supportsPretendedNetworking)
        {
            if(numberOfMessageBuffers != 32 && numberOfMessageBuffers != 64)
            {
                throw new ConstructionException("Yuntu FlexCAN supports 32 or 64 message buffers");
            }
            this.machine = machine;
            this.pinControl = pinControl;
            // The RX and TX pads of each configured ME05 controller share one GPIO port.
            pinPort = rxPort;
            this.rxPin = rxPin;
            this.txPin = txPin;
            this.pinFunction = pinFunction;
            this.dma = dma;
            this.rxRequest = rxRequest;
            this.clocks = clocks;
            this.clockIndex = clockIndex;
            this.power = power;
            loopbackTimer = new YuntuCycleTimer(machine.ClockSource, this, nameof(loopbackTimer), 1, workMode: WorkMode.OneShot);
            loopbackTimer.LimitReached += AdvanceLoopback;
            base.FrameSent += ForwardFrame;
            clocks.Connect(clockIndex, UpdateClock, Reset);
            power.RegisterLowPowerParticipant(CanAcknowledgeLowPower);
            power.LowPowerRequestChanged += UpdateClock;
            if(pinPort != null)
            {
                pinPort.ExternalInputObserved += ObserveRxPad;
                pinControl.FunctionChanged += ObservePinMux;
            }
        }

        public new event Action<CANMessageFrame> FrameSent;

        public GPIO Mailbox0To15 { get; } = new GPIO();
        public GPIO Mailbox16To31 { get; } = new GPIO();
        public GPIO Mailbox32To47 { get; } = new GPIO();
        public GPIO Mailbox48To63 { get; } = new GPIO();

        public bool HostAckEnabled => hostAcknowledges;

        public void SetHostAck(bool enabled)
        {
            machine.ClockSource.ExecuteInLock(() => hostAcknowledges = enabled);
        }

        // Supplies the level after the wake-up input filter, independently of the raw RX pad.
        public void SetFilteredRxLevel(bool high)
        {
            machine.ClockSource.ExecuteInLock(() =>
            {
                var wasHigh = filteredRxHigh;
                filteredRxHigh = high;
                if(wasHigh && !high)
                {
                    ObserveExternalWakeUpActivity(filtered: true);
                }
            });
        }

        public void SetTransmitBitError(bool enabled)
        {
            machine.ClockSource.ExecuteInLock(() => transmitBitFault = enabled ? TransmitBitFault.CRCDelimiter : TransmitBitFault.None);
        }

        public void SetTransmitFastBitError(bool enabled, bool transmittedDominant = false)
        {
            var fault = transmittedDominant ? TransmitBitFault.FastDominant : TransmitBitFault.FastRecessive;
            machine.ClockSource.ExecuteInLock(() => transmitBitFault = enabled ? fault : TransmitBitFault.None);
        }

        public void QueueReplayFrame(string text)
        {
            if(!TryParseReplayFrame(text.AsSpan(), out var frame))
            {
                throw new RecoverableException("Expected a classic CAN or CAN FD frame with a three- or eight-digit ID");
            }
            QueueHostFrame(frame);
        }

        // Monitor-only replay at the 500 kbit/s socket rate. Errors become visible at the receiver's nominal sample.
        // The mutation selects a wire change: final CRC bit, CRC delimiter, or first mandatory stuff bit.
        public void QueueReplayClassicReceiveError(string text, string error)
        {
            if(!TryParseReplayFrame(text.AsSpan(), out var frame) || frame.FDFormat)
            {
                throw new RecoverableException("Expected a classic CAN frame with a three- or eight-digit ID");
            }
            var mutation = error switch
            {
                "crc" => ReceiveError.CRC,
                "form" => ReceiveError.Form,
                "stuff" => ReceiveError.Stuff,
                _ => throw new RecoverableException("Expected a classic CAN replay mutation: crc, form or stuff"),
            };
            var (bits, crcDelimiter) = MutateClassicReplayFrame(frame, mutation);
            if(DetectClassicReplayError(bits, crcDelimiter) is not { } detected)
            {
                throw new RecoverableException("The classic CAN replay mutation did not produce a wire error");
            }

            // ISO 11898 / Bosch CAN 2.0: checksum errors are signaled after the ACK delimiter.
            var errorFlagBit = detected.Error == ReceiveError.CRC ? crcDelimiter + 3 : detected.DetectionBit + 1;
            QueueHostFrame(frame, new ReplayReceiveError(detected.Error, detected.DetectionBit, errorFlagBit));
        }

        // Monitor-only ISO FD replay, with the same 500 kbit/s and 2 Mbit/s peer as valid FD replay.
        public void QueueReplayFDReceiveError(string text, string error)
        {
            if(!TryParseReplayFrame(text.AsSpan(), out var frame) || !frame.FDFormat)
            {
                throw new RecoverableException("Expected a CAN FD frame with a three- or eight-digit ID");
            }
            QueueHostFrame(frame, BuildFDReplayError(frame, error));
        }

        public void OpenHostInput(string path)
        {
            if(hostInput != null)
            {
                throw new InvalidOperationException("The virtual CAN socket is already open");
            }
            var endpoint = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
            try
            {
                endpoint.ReceiveBufferSize = 256 * 1024;
                endpoint.Bind(new UnixDomainSocketEndPoint(path));
            }
            catch
            {
                endpoint.Dispose();
                throw;
            }
            hostInput = endpoint;
            _ = ReceiveFrames(endpoint);
        }

        public void OpenHostTrace(string path, string interfaceName)
        {
            if(hostTrace != null)
            {
                throw new InvalidOperationException("The virtual CAN trace is already open");
            }
            hostTrace = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            {
                AutoFlush = true
            };
            traceInterface = interfaceName;
        }

        public void Dispose()
        {
            if(pinPort != null)
            {
                pinPort.ExternalInputObserved -= ObserveRxPad;
                pinControl.FunctionChanged -= ObservePinMux;
            }
            power.LowPowerRequestChanged -= UpdateClock;
            power.UnregisterLowPowerParticipant(CanAcknowledgeLowPower);
            hostInput?.Dispose();
            hostTrace?.Dispose();
        }

        protected override void ResetController(bool software)
        {
            machine.ClockSource.ExecuteInLock(() =>
            {
                // An identical frame from a replay peer still occupies the bus through intermission.
                if(localTransmitOwnsWire)
                {
                    ReleaseInterruptedTransmission();
                }
                CancelPadReception();
                waitForRxMux = false;
                loopbackTimer.Reset();
                loopbackIntermission = false;
                loopbackClockDivider = 1;
                busIntegrationPending = false;
                ClearBusIntegrationWindow();
                wireReceptionGeneration++;
                replayCounterRunning = false;
                base.ResetController(software);
                pendingTransmission = null;
                transmitSuspendedUntil = null;
                recoveryIdleStart = null;
                recoveryEpoch++;
                ClearRecoveryEdge();
                externalBusState = ExternalBusState.Idle;
                ResetTransmitPad();
                UpdateMailboxInterrupts();
                WakeBus();
                power.RecheckLowPower();
            });
        }

        byte IBytePeripheral.ReadByte(long offset)
        {
            PrepareRead(offset & ~3L);
            return base.ReadByte(offset);
        }

        public override uint ReadDoubleWord(long offset)
        {
            PrepareRead(offset);
            return base.ReadDoubleWord(offset);
        }

        private void PrepareRead(long offset)
        {
            if(IsTimedRead(offset))
            {
                YuntuCortexM.SyncTimedAccess(machine.GetSystemBus(this));
            }
            clocks.CheckGuestBusClockAccess(this, clockIndex);
        }

        void IBytePeripheral.WriteByte(long offset, byte value)
        {
            var timedCpu = SynchronizeMailboxByteWrite(offset);
            clocks.CheckGuestBusClockAccess(this, clockIndex);
            if(!IsResetHeld)
            {
                base.WriteByte(offset, value, timedCpu);
            }
        }

        public override void WriteDoubleWord(long offset, uint value)
        {
            var timedCpu = SynchronizeTimedWrite(offset);
            clocks.CheckGuestBusClockAccess(this, clockIndex);
            if(!IsResetHeld)
            {
                base.WriteDoubleWord(offset, value, timedCpu);
            }
        }

        public new void OnFrameReceived(CANMessageFrame frame) => ReceiveExternalFrame(frame, new FrameTimestamps(CaptureFrameTimestamp(), ReadHighResolutionTimer()));

        private void ReceiveExternalFrame(CANMessageFrame frame, FrameTimestamps timestamps)
        {
            if(NetworkingCanReceive && ReceptionPinSelected)
            {
                ReceiveNetworkingFrame(frame);
            }
            else if(ExternalReceptionEnabled)
            {
                ReceiveFrame(frame, timestamps);
            }
            else
            {
                ObserveExternalWakeUpActivity();
            }
        }

        private bool ExternalReceptionEnabled => !TransmissionBusOff && ProtocolClockFrequency != 0 && ReceptionPinSelected;

        private bool ReceptionPinSelected => pinControl.IsSelected(rxPin, pinFunction);

        private bool RxPadDominant => ReceptionPinSelected && pinPort?.HasExternalLevel(rxPin) == true && !pinPort.IsExternalHigh(rxPin);

        private bool ObserveExternalWakeUpActivity(bool filtered = false)
            => ReceptionPinSelected && clocks.ClockEnabled(clockIndex) && !power.IsPowerDown && ObserveWakeUpActivity(filtered);

        private void ObserveRxPad(int pin, bool high, bool transition)
        {
            if(pin != rxPin)
            {
                return;
            }
            if(TransmissionBusOff)
            {
                machine.ClockSource.ExecuteInLock(UpdateRecoveryEdge);
            }
            else if(busIntegrationPending)
            {
                machine.ClockSource.ExecuteInLock(UpdateBusIntegration);
            }
            if(!high && transition)
            {
                var awake = CanReceiveOnWire && ExternalReceptionEnabled && !NetworkingCanReceive;
                if(!ObserveExternalWakeUpActivity() && awake)
                {
                    machine.ClockSource.ExecuteInLock(ObserveDominantEdge);
                }
            }
        }

        private void ObservePinMux(int pin)
        {
            if(pin == txPin)
            {
                if(!pinControl.IsSelected(txPin, pinFunction))
                {
                    if(externalBusState == ExternalBusState.Transmitting && pendingTransmission != null)
                    {
                        pendingTransmission.OutputInterrupted = true;
                    }
                }
                else WakeBus();
                return;
            }
            if(pin != rxPin)
            {
                return;
            }
            machine.ClockSource.ExecuteInLock(() =>
            {
                if(!ReceptionPinSelected && padReception != null && !padReception.Valid)
                {
                    CancelPadReception();
                    waitForRxMux = true;
                    ResetTransmitPad();
                    WakeBus();
                }
                if(ReceptionPinSelected) waitForRxMux = false;
                if(!ReceptionPinSelected && NetworkingCanReceive)
                {
                    InvalidateNetworkingReception();
                }
                if(busIntegrationPending)
                {
                    ClearBusIntegrationWindow();
                    UpdateBusIntegration();
                }
                if(TransmissionBusOff)
                {
                    UpdateRecoveryEdge();
                }
                else if(!ReceptionPinSelected && padReception == null && externalBusState == ExternalBusState.Receiving
                    && (replayReceptionValidAt is not { } validAt || machine.ClockSource.CurrentValue < validAt))
                {
                    wireReceptionGeneration++;
                    ResetTransmitPad();
                    StopReplayCounter();
                    externalBusState = ExternalBusState.Finishing;
                }
            });
        }

        protected override bool UsesTransmitWireScheduler => LoopBack || pinControl.IsSelected(txPin, pinFunction);

        protected override bool TryScheduleTransmission(ulong offset, Func<CANMessageFrame> moveOut,
            Action<CANMessageFrame, FrameTimestamps, uint> complete, bool refreshing)
        {
            // A pending transmission stays with its scheduler if the TX pad is remuxed before arbitration.
            if(!refreshing && !UsesTransmitWireScheduler)
            {
                return false;
            }
            if(machine.SystemBus.TryGetCurrentCPU(out var cpu))
            {
                cpu.SyncTime();
            }
            machine.ClockSource.ExecuteInLock(() =>
            {
                pendingTransmission = new Transmission(offset, moveOut, complete);
                if(!LoopBack)
                {
                    WakeBus();
                }
                else if(!refreshing)
                {
                    UpdateLoopbackClock();
                }
            });
            return true;
        }

        protected override void SetReceiveFifoDMARequest(bool level)
            => dma.SetRequest(rxRequest, level);

        protected override void UpdateInterrupts()
        {
            base.UpdateInterrupts();
            UpdateMailboxInterrupts();
        }

        protected override bool BusClockEnabled => clocks.FastBusFrequency(clockIndex) != 0;
        protected override bool IsResetHeld => clocks.IsResetAsserted(clockIndex);
        protected override (ulong Frequency, ulong Divider) HostClock => clocks.FastBusClock(clockIndex);
        protected override (ulong Frequency, ulong Divider) ProtocolEngineClock
        {
            get
            {
                var hostClock = HostClock;
                return UsesPeripheralClock ? hostClock : (hostClock.Frequency != 0 ? clocks.SourceFrequency(3) : 0, 1); // FXOSC
            }
        }
        protected override bool SupportsNetworkingInStop => NetworkingStopOnWire || power.RequestedMode == YuntuPowerMode.DeepSleep;
        // The oscillator can still feed the PN protocol engine when DeepSleep stops CHI.
        protected override (ulong Frequency, ulong Divider) NetworkingClock => UsesPeripheralClock ? HostClock
            : (clocks.ClockEnabled(clockIndex) ? clocks.SourceFrequency(3) : 0, 1);

        protected override bool GlobalStopAcknowledged =>
            !power.IsPowerDown && clocks.ClockEnabled(clockIndex)
                && (NetworkingStopOnWire || (power.LowPowerRequested && CanAcknowledgeLowPower()));

        private bool CanAcknowledgeLowPower() => !clocks.ClockEnabled(clockIndex)
            || (NetworkingStopOnWire && power.RequestedMode == YuntuPowerMode.DeepSleep)
            || (externalBusState == ExternalBusState.Idle && !loopbackIntermission && pendingTransmission?.State != TransmissionState.OnWire);

        private bool NetworkingStopOnWire => externalBusState == ExternalBusState.PretendedNetworkingStop;

        protected override bool IsTransmitting => externalBusState switch
        {
            ExternalBusState.Transmitting => true,
            ExternalBusState.Idle when !loopbackIntermission => pendingTransmission == null
                ? base.IsTransmitting : pendingTransmission.State == TransmissionState.OnWire,
            _ => false,
        };

        protected override bool IsReceiving => externalBusState == ExternalBusState.Receiving;

        protected override bool IsBusIdle => externalBusState == ExternalBusState.Idle && !loopbackIntermission
            && !transmitSuspendedUntil.HasValue && !IsTransmitting;

        protected override bool ModeTransitionBusy => externalBusState != ExternalBusState.Idle || loopbackIntermission
            || (pendingTransmission == null ? base.ModeTransitionBusy : pendingTransmission.State == TransmissionState.OnWire);

        protected override bool BusIntegrationPending => busIntegrationPending;

        protected override void OnFreezeExited()
        {
            busIntegrationPending = NeedsBusIntegration;
            ClearBusIntegrationWindow();
        }

        protected override void OnProtocolTimingChanged()
        {
            if(busIntegrationPending)
            {
                machine.ClockSource.ExecuteInLock(UpdateBusIntegration);
            }
        }

        protected override void OnProtocolSuspended()
        {
            ResetTransmitPad();
            if(TransmissionBusOff)
            {
                machine.ClockSource.ExecuteInLock(() => UpdateRecoveryClock(restart: false));
            }
        }

        protected override void OnProtocolResumed()
        {
            machine.ClockSource.ExecuteInLock(() =>
            {
                RefreshTransmitPad();
                UpdateRecoveryClock(restart: true);
                UpdateLoopbackClock();
                // A queued wire callback can outlive Freeze and has its own deadline.
                UpdateBusIntegration();
                WakeBus();
                if(!wireScheduled)
                {
                    ObserveIdleBus();
                }
            });
        }

        protected override ulong ProtocolClockFrequency
        {
            get
            {
                var (frequency, divider) = ProtocolEngineClock;
                return frequency / divider;
            }
        }

        private void UpdateClock()
        {
            // Renode refreshes every watched page for each new hook. Skip controllers the guest never enables.
            if(!mailboxHooksRequested && BusClockEnabled && machine["sysbus.cpu"] is YuntuCortexM cpu)
            {
                cpu.InstallPeripheralHooks(InstallMailboxHooks);
                mailboxHooksRequested = true;
            }
            var clock = ProtocolEngineClock;
            var clockStarted = replayClock.Frequency == 0 && clock.Frequency != 0;
            if((UInt128)replayClock.Frequency * clock.Divider != (UInt128)clock.Frequency * replayClock.Divider)
            {
                replayClock = clock;
                CancelPadReception();
                wireReceptionGeneration++;
                StopReplayCounter();
                if(externalBusState == ExternalBusState.Receiving)
                {
                    externalBusState = ExternalBusState.Finishing;
                }
            }
            RefreshClock();
            machine.ClockSource.ExecuteInLock(() =>
            {
                if(clock.Frequency == 0 || !ProtocolPrescalerRunning) ResetTransmitPad();
                else RefreshTransmitPad();
                if(busIntegrationPending) UpdateBusIntegration();
                // A stopped protocol engine must observe idle again after STOP. A retained
                // Pretended Networking engine still follows the wire while CHI is stopped.
                if(HostClock.Frequency == 0 && GlobalStopAcknowledged && NeedsBusIntegration && !NetworkingCanReceive)
                {
                    busIntegrationPending = true;
                }
                if(clock.Frequency == 0 && (externalBusState == ExternalBusState.Transmitting || localTransmitOwnsWire))
                {
                    ReleaseInterruptedTransmission();
                }
                if(clock.Frequency != 0 && externalBusState == ExternalBusState.Idle)
                {
                    FinishPendingModeChange();
                    if(pendingTransmission is { State: TransmissionState.Ready, AbortRequested: true } abort)
                    {
                        CompleteMailboxAbort(abort.Offset);
                    }
                }
                UpdateLoopbackClock();
                UpdateRecoveryClock(restart: clockStarted);
                WakeBus();
                if(!wireScheduled)
                {
                    ObserveIdleBus();
                }
                power.RecheckLowPower();
            });
        }

        private void ReleaseInterruptedTransmission()
        {
            // A replay transmitter keeps its original deadlines when the local clock stops.
            if(localTransmitOwnsWire)
            {
                wireTransmitGeneration++;
                wireScheduled = false;
                localTransmitOwnsWire = false;
            }
            else if(pendingTransmission != null)
            {
                // The callbacks for the shared frame must no longer complete this mailbox.
                pendingTransmission = pendingTransmission.ForRetry();
            }
            externalBusState = ExternalBusState.Idle;
            EndFrameCounter();
            if(pendingTransmission != null)
            {
                pendingTransmission.State = TransmissionState.Ready;
            }
        }

        private void UpdateLoopbackClock()
        {
            var clock = ProtocolEngineClock;
            if(clock.Frequency == 0)
            {
                loopbackTimer.Enabled = false;
                return;
            }
            if(!loopbackIntermission && (!LoopBack || pendingTransmission == null))
            {
                return;
            }
            var active = loopbackIntermission || pendingTransmission.State == TransmissionState.OnWire;
            if(active)
            {
                loopbackTimer.RetimeCountdown(clock.Frequency, loopbackClockDivider, clock.Divider);
            }
            else if(loopbackTimer.Frequency != clock.Frequency)
            {
                loopbackTimer.SetFrequencyPreservingPhase(clock.Frequency);
            }
            loopbackClockDivider = clock.Divider;
            if(active)
            {
                loopbackTimer.Enabled = true;
                return;
            }

            if(!RefreshPendingTransmitSelection())
            {
                pendingTransmission = null;
                return;
            }

            var selected = pendingTransmission;
            if(!TryStartTransmitAttempt(selected, new BitTiming(clock, NominalBitCycles)))
            {
                return;
            }
            selected.State = TransmissionState.OnWire;
            selected.HighResolutionTimestamp = CaptureStartTimestamp(selected.Frame.FDFormat);
            ScanTransmitPriorityStatus(selected.Offset);
            if(selected != pendingTransmission) return;
            var (nominal, dataCycles, scanCycles, reservedBit) = BeginFrameTiming(selected);
            selected.LoopbackCycles = selected.Timing.BitCycles(nominal + 1 + AfterAckBits) + dataCycles;
            selected.LoopbackPriorityScanCycle = scanCycles;
            selected.LoopbackHighResolutionCycle = HighResolutionCapture switch
            {
                TimestampCapturePoint.EndOfFrame => selected.LoopbackCycles - selected.Timing.BitCycles(1),
                TimestampCapturePoint.ReservedBit when selected.Frame.FDFormat => selected.Timing.BitCycles(reservedBit),
                _ => null,
            };
            selected.LoopbackNextCycle = selected.Timing.BitCycles(TimestampCaptureBit);
            StartLoopbackInterval(selected.LoopbackNextCycle);
        }

        private void StartLoopbackInterval(ulong cycles) => loopbackTimer.StartOneShot(cycles * loopbackClockDivider);

        private void AdvanceLoopback()
        {
            if(loopbackTimer.StartedThisTick) return;
            if(loopbackIntermission)
            {
                loopbackIntermission = false;
                FinishPendingModeChange();
                if(power.LowPowerRequested)
                {
                    RefreshClock();
                    power.RecheckLowPower();
                }
                UpdateLoopbackClock();
                return;
            }

            if(pendingTransmission is not { State: TransmissionState.OnWire } selected)
            {
                return;
            }
            var cycle = selected.LoopbackNextCycle;
            if(!selected.Timestamp.HasValue)
            {
                selected.Timestamp = CaptureFrameTimestamp();
            }
            if(selected.LoopbackHighResolutionCycle == cycle)
            {
                selected.LoopbackHighResolutionCycle = null;
                if(HighResolutionCapture == TimestampCapturePoint.EndOfFrame)
                {
                    selected.SelfReceiveTimestamp = ReadHighResolutionTimer();
                }
                else
                {
                    selected.HighResolutionTimestamp = ReadHighResolutionTimer();
                }
            }
            if(selected.LoopbackPriorityScanCycle == cycle)
            {
                selected.LoopbackPriorityScanCycle = null;
                ScanTransmitPriorityStatus(selected.Offset);
                if(selected != pendingTransmission) return;
            }
            if(cycle < selected.LoopbackCycles)
            {
                selected.LoopbackNextCycle = Math.Min(selected.LoopbackPriorityScanCycle ?? selected.LoopbackCycles,
                    selected.LoopbackHighResolutionCycle ?? selected.LoopbackCycles);
                StartLoopbackInterval(selected.LoopbackNextCycle - cycle);
                return;
            }
            loopbackIntermission = true;
            StartLoopbackInterval(selected.Timing.BitCycles(IntermissionBits));
            ReportAcknowledgedTransmission(selected.Frame.BitRateSwitch);
            CompleteTransmission(selected);
        }

        private void QueueHostFrame(CANMessageFrame frame, ReplayReceiveError? error = null)
        {
            machine.ClockSource.ExecuteInLock(() =>
            {
                hostFrames.Enqueue((frame, error));
                WakeBus();
            });
        }

        // Queue changes and bus callbacks run under the machine clock lock.
        private void WakeBus()
        {
            if(!wireScheduled && (hostFrames.Count != 0 || (GuestCanArbitrate && ProtocolClockFrequency != 0)))
            {
                wireScheduled = true;
                // Collect contenders during one virtual socket-bus bit.
                var delay = SocketBitTime(1);
                var deadline = machine.ClockSource.CurrentValue + delay;
                arbitrationAt = deadline;
                machine.ScheduleAction(delay, _ =>
                {
                    // An earlier SOF on RXD can take this slot while we wait.
                    if(arbitrationAt != deadline) return;
                    arbitrationAt = null;
                    Arbitrate();
                });
            }
        }

        private void Arbitrate(bool joinAtIdentifier = false)
        {
            replayReceptionValidAt = null;
            UpdateBusIntegration();
            var clock = ProtocolEngineClock;
            var guestReady = GuestCanArbitrate && clock.Frequency != 0;
            if(guestReady && !pendingTransmission.HasAttempted)
            {
                if(!RefreshPendingTransmitSelection())
                {
                    pendingTransmission = null;
                    guestReady = false;
                }
            }
            if(guestReady && !pinControl.IsSelected(txPin, pinFunction))
            {
                var selected = pendingTransmission;
                if(TryStartTransmitAttempt(selected, new BitTiming(clock, NominalBitCycles)))
                {
                    ScanTransmitPriorityStatus(selected.Offset);
                    if(selected == pendingTransmission) CompleteTransmission(selected);
                }
                guestReady = pendingTransmission?.State == TransmissionState.Ready;
            }

            var hasHost = hostFrames.TryPeek(out var replay);
            var host = replay.Frame;
            var timing = guestReady ? new BitTiming(clock, NominalBitCycles) : default;
            CANMessageFrame contender = null;
            if(guestReady && hasHost && timing.MatchesRate(SocketBitRate))
            {
                // A losing transmitter also drives arbitration bits from the serial buffer before it yields.
                contender = pendingTransmission.ReadAttemptFrame();
                if(contender == null)
                {
                    pendingTransmission = null;
                    guestReady = false;
                }
            }
            var priority = contender != null ? CompareArbitration(contender, host) : 0;
            // A malformed replay owns a matching arbitration slot. The valid-frame collision path assumes intact peer data.
            var canShareArbitration = contender != null && (priority != 0
                || (replay.Error == null && (!host.FDFormat || !contender.FDFormat || UseISOCanFD)));
            if(guestReady && (!hasHost || (canShareArbitration && priority <= 0))
                && TryStartTransmitAttempt(pendingTransmission, timing, contender))
            {
                var selected = pendingTransmission;
                var sharedTransmission = hasHost && priority == 0;
                localTransmitOwnsWire = !sharedTransmission;
                externalBusState = ExternalBusState.Transmitting;
                selected.HighResolutionTimestamp = CaptureStartTimestamp(selected.Frame.FDFormat);
                ScanTransmitPriorityStatus(selected.Offset);
                // An ECC interrupt during the scan can synchronously reset the controller.
                if(selected != pendingTransmission)
                {
                    if(sharedTransmission) SendOnWire(hostFrames.Dequeue().Frame);
                    return;
                }
                ScheduleWireTransmitAction(timing.Duration(TimestampCaptureBit), () =>
                {
                    if(selected == pendingTransmission)
                    {
                        selected.Timestamp = CaptureFrameTimestamp();
                    }
                });
                if(sharedTransmission)
                {
                    hostFrames.Dequeue();
                    TransmitMatchingArbitration(selected, host);
                }
                else
                {
                    var monitorRx = !hasHost && ReceptionPinSelected && pinPort?.HasExternalLevel(rxPin) == true;
                    TransmitOnWire(selected, monitorRx);
                    if(monitorRx)
                    {
                        new PadReception(this, selected).Start();
                    }
                }
                // Publish SOF last. A GPIO observer may reset this controller immediately.
                if(selected == pendingTransmission) StartTransmitPad(timing, selected.Layout.Nominal, selected.Layout.Data, joinAtIdentifier);
            }
            else if(hasHost)
            {
                var selected = pendingTransmission;
                hostFrames.Dequeue();
                if(replay.Error is { } error) SendReceiveErrorOnWire(host, error);
                else SendOnWire(host);
                if(priority > 0 && selected == pendingTransmission) StartLosingArbitration(contender, host, timing);
            }
            else
            {
                wireScheduled = false;
                ObserveIdleBus();
            }
        }

        private bool TryStartTransmitAttempt(Transmission selected, BitTiming timing, CANMessageFrame contender = null)
        {
            var frame = contender ?? selected.ReadAttemptFrame();
            if(frame == null)
            {
                pendingTransmission = null;
                return false;
            }
            selected.StartAttempt(frame, timing, AllowBitRateSwitch, TransmissionErrorPassive, UseISOCanFD);
            selected.Layout = EncodeWireFrame(selected.Frame, selected.ISO, LoopBack ? null : transmitBits);
            return true;
        }

        private static (int Nominal, int Data, int FormatBit, uint CRC, int CRCStart, int ReservedBit) EncodeWireFrame(
            CANMessageFrame frame, bool iso, byte[] output)
        {
            if(frame.FDFormat) return EncodeFDFrame(frame, iso, output);
            var (bits, crc, start) = EncodeClassicFrame(frame, output);
            return (bits - AfterAckBits - 1, 0, -1, crc, start, -1);
        }

        private bool GuestCanArbitrate => !power.LowPowerRequested && !transmitSuspendedUntil.HasValue
            && CanTransmitOnWire && pendingTransmission?.State == TransmissionState.Ready
            && (!pendingTransmission.HasAttempted || pinControl.IsSelected(txPin, pinFunction));

        private void ScheduleWireTransmitAction(TimeInterval delay, Action action, uint? transmissionGeneration = null)
        {
            var generation = transmissionGeneration ?? wireTransmitGeneration;
            machine.ScheduleAction(delay, _ =>
            {
                if(generation == wireTransmitGeneration)
                {
                    action();
                }
            });
        }

        private void TransmitMatchingArbitration(Transmission selected, CANMessageFrame host)
        {
            if(host.FDFormat)
            {
                if(selected.Frame.FDFormat)
                {
                    TransmitMatchingFD(selected, host);
                    return;
                }
                if(host is ErrorPassiveFDFrame)
                {
                    TransmitOnWire(selected);
                    return;
                }
                // The FD transmitter sees dominant FDF and starts an active error flag on the next bit.
                selected.State = TransmissionState.OnWire;
                var formatBit = EncodeFDFrame(host, iso: true).FormatBit;
                var detection = Array.IndexOf(transmitBits, (byte)1, formatBit + 1);
                ScheduleWireTransmitAction(selected.AdvanceBits(detection + 1), () =>
                    ResolveDataCollision(selected, 0, formatBit, detection, guestDetectsFirst: false));
                return;
            }

            if(!selected.Frame.FDFormat && GetFrameDLC(selected.Frame) == GetFrameDLC(host)
                && (selected.Frame.RemoteFrame || selected.Frame.Data.AsSpan().SequenceEqual(host.Data)))
            {
                // Both transmitters present the same frame and rely on another node for ACK.
                TransmitOnWire(selected);
                return;
            }

            selected.State = TransmissionState.OnWire;
            var hostBits = peerBits;
            var hostLength = EncodeClassicFrame(host, hostBits).Bits;
            if(selected.Frame.FDFormat)
            {
                // Equal arbitration fields, then recessive FDF meets the classic dominant reserved bit.
                var formatBit = selected.Layout.FormatBit;
                var hostDetection = Array.IndexOf(hostBits, (byte)1, formatBit + 1);
                ScheduleWireTransmitAction(selected.AdvanceBits(formatBit + 1), () =>
                    ResolveDataCollision(selected, hostLength, formatBit, hostDetection, guestDetectsFirst: true));
                return;
            }

            var guestBits = transmitBits;
            var firstDifference = guestBits.AsSpan().CommonPrefixLength(hostBits);

            var guestDetectsFirst = guestBits[firstDifference] != 0;
            // An active error flag starts on the next bit. The other transmitter
            // detects it on its first recessive bit. Stuffing bounds this delay.
            var secondDetection = Array.IndexOf(guestDetectsFirst ? hostBits : guestBits,
                (byte)1, firstDifference + 1);
            var guestDetection = guestDetectsFirst ? firstDifference : secondDetection;
            ScheduleWireTransmitAction(selected.AdvanceBits(guestDetection + 1), () =>
                ResolveDataCollision(selected, hostLength, firstDifference, secondDetection, guestDetectsFirst));
        }

        private void TransmitMatchingFD(Transmission selected, CANMessageFrame host)
        {
            // A gateway can force recessive ESI without changing its own error state.
            var guestPassive = TransmissionErrorPassive;
            var hostPassive = host is ErrorPassiveFDFrame;
            var guestESI = selected.Frame is ErrorPassiveFDFrame;
            var data = DataBitTiming;
            var sharedDataRate = selected.Timing.MatchesRate(SocketDataBitRate, data.Bit);
            if(selected.Frame.BitRateSwitch == host.BitRateSwitch && (!host.BitRateSwitch || sharedDataRate) && guestESI == hostPassive
                && selected.Frame.Data.AsSpan().SequenceEqual(host.Data))
            {
                // Both transmitters rely on an independent receiver for ACK.
                TransmitOnWire(selected);
                return;
            }

            var guestBits = transmitBits;
            var hostBits = peerBits;
            var guestLayout = selected.Layout;
            var hostLayout = EncodeFDFrame(host, iso: true, hostBits);

            // The replay node uses the guest's relative sample point. Scale PE cycles to keep both bit periods exact.
            var nominal = NominalBitTiming;
            var scale = host.BitRateSwitch && !sharedDataRate ? (SocketDataBitRate / SocketBitRate) * data.Bit : 1;
            var nominalTiming = (Bit: nominal.Bit * scale, Tail: nominal.Tail * scale);
            var guestDataTiming = (Bit: data.Bit * scale, Tail: data.Tail * scale);
            var hostDataTiming = scale == 1 ? guestDataTiming : (nominal.Bit * data.Bit, nominal.Bit * data.Tail);
            // With zero virtual loop delay, the programmed PE-clock offset is the secondary sample point.
            var delayOffset = TransceiverDelayCompensationOffset;
            ulong? secondarySampleOffset = TransceiverDelayCompensationEnabled && delayOffset > 0 && delayOffset < data.Bit
                ? delayOffset * scale : null;
            var guestTiming = new FDWireTiming(guestLayout.Nominal, guestLayout.Data, nominalTiming, guestDataTiming, secondarySampleOffset);
            var hostTiming = new FDWireTiming(hostLayout.Nominal, hostLayout.Data, nominalTiming, hostDataTiming);
            var guestError = FindFDDominantSample(guestBits, guestTiming, hostBits, hostTiming);
            var hostError = FindFDDominantSample(hostBits, hostTiming, guestBits, guestTiming);
            var guestDetectsFirst = guestError.Cycle < hostError.Cycle;
            if(!guestDetectsFirst && (hostError.Bit < 0 || hostPassive))
            {
                // A passive replay node releases the bus when it detects a dominant bit.
                TransmitOnWire(selected);
                return;
            }

            ulong busAvailable;
            if(guestDetectsFirst && guestPassive)
            {
                var tail = hostAcknowledges ? AfterAckBits : ErrorFrameBits;
                busAvailable = hostTiming.EndOfCRC + (ulong)(1 + tail + IntermissionBits) * nominalTiming.Bit;
            }
            else
            {
                var flagStart = guestDetectsFirst ? guestTiming.ErrorFlagStart(guestError) : hostTiming.ErrorFlagStart(hostError);
                var flagEnd = flagStart + ActiveErrorFlagBits * nominalTiming.Bit;
                var secondBits = guestDetectsFirst ? hostBits : guestBits;
                var secondTiming = guestDetectsFirst ? hostTiming : guestTiming;
                var secondError = guestDetectsFirst ? hostError : guestError;
                // The pre-error bit streams are valid only until the first transmitter switches back to nominal timing.
                if(secondError.Cycle > flagStart - nominalTiming.Tail)
                {
                    secondError = secondTiming.FindErrorFlagSample(secondBits, flagStart, flagEnd);
                }
                if(!guestDetectsFirst)
                {
                    if(secondError.Bit < 0)
                    {
                        TransmitOnWire(selected);
                        return;
                    }
                    guestError = secondError;
                }
                var secondPassive = guestDetectsFirst ? hostPassive : guestPassive;
                var lastFlagStart = secondPassive || secondError.Bit < 0 ? flagStart : secondTiming.ErrorFlagStart(secondError);
                busAvailable = lastFlagStart + (ulong)(ErrorFrameBits + IntermissionBits) * nominalTiming.Bit;
            }

            selected.State = TransmissionState.OnWire;
            BeginFrameTiming(selected);
            var fastError = guestTiming.IsDataPhase(guestError.Bit);
            var errorTime = selected.Timing.DurationScaledCycles(guestError.Cycle, scale);
            var flagTime = selected.Timing.DurationScaledCycles(guestTiming.ErrorFlagStart(guestError), scale);
            var releaseTime = selected.Timing.DurationScaledCycles(busAvailable, scale);
            var generation = wireTransmitGeneration;
            ScheduleWireTransmitAction(errorTime, () =>
            {
                if(selected == pendingTransmission)
                {
                    ReportRecessiveBitError(fastPhase: fastError);
                }
                var suspend = MarkTransmissionFailed(selected, flagTime - errorTime);
                ScheduleWireTransmitAction(releaseTime - errorTime, () => ResumeAfterError(selected, suspend), generation);
            });
        }

        private static (int Bit, ulong Cycle) FindFDDominantSample(byte[] bits, FDWireTiming timing, byte[] peerBits, FDWireTiming peerTiming)
        {
            var peerBit = 0;
            for(var bit = 0; bit < timing.BitsThroughCRC; bit++)
            {
                if(bits[bit] == 0)
                {
                    continue;
                }
                var sample = timing.TransmitSampleCycle(bit);
                while(peerBit + 1 < peerTiming.BitsThroughCRC && peerTiming.BitStart(peerBit + 1) <= sample)
                {
                    peerBit++;
                }
                if(peerBits[peerBit] == 0)
                {
                    return (bit, sample);
                }
            }
            return (-1, ulong.MaxValue);
        }

        private void ResolveDataCollision(Transmission selected, int hostFrameBits,
            int firstDetection, int secondDetection, bool guestDetectsFirst)
        {
            var generation = wireTransmitGeneration;
            var wasPassive = TransmissionErrorPassive;
            if(selected == pendingTransmission)
            {
                ReportRecessiveBitError();
            }
            if(generation != wireTransmitGeneration)
            {
                return;
            }

            if(guestDetectsFirst && wasPassive)
            {
                // The recessive error flag leaves the host's dominant frame intact.
                // The MCU was a transmitter and discards the frame after detecting its error.
                var suspend = MarkTransmissionFailed(selected);
                ScheduleWireTransmitAction(selected.AdvanceBits(hostFrameBits - firstDetection - 1 - AfterAckBits), () =>
                {
                    var tail = hostAcknowledges ? AfterAckBits : ErrorFrameBits;
                    ScheduleWireTransmitAction(selected.AdvanceBits(tail + IntermissionBits), () => ResumeAfterError(selected, suspend), generation);
                }, generation);
                return;
            }

            // The host is an error-active replay source. If both emit a dominant
            // flag, the later detection determines when the combined flag ends.
            var flagOffset = guestDetectsFirst ? secondDetection - firstDetection
                : wasPassive ? firstDetection - secondDetection : 0;
            FailTransmission(selected, ErrorFrameBits + flagOffset);
        }

        private void TransmitOnWire(Transmission selected, bool monitorRx = false)
        {
            selected.State = TransmissionState.OnWire;
            var (nominal, dataCycles, scanCycles, reservedBit) = BeginFrameTiming(selected);
            if(HighResolutionCapture == TimestampCapturePoint.ReservedBit && selected.Frame.FDFormat)
            {
                ScheduleWireTransmitAction(selected.Timing.Duration(reservedBit), () =>
                {
                    if(selected == pendingTransmission && selected.State == TransmissionState.OnWire && ProtocolClockFrequency != 0)
                    {
                        selected.HighResolutionTimestamp = ReadHighResolutionTimer();
                    }
                });
            }
            // With delay compensation the switched transmitter does not compare the delimiter bit.
            var delimiterFault = transmitBitFault == TransmitBitFault.CRCDelimiter
                && (dataCycles == 0 || !TransceiverDelayCompensationEnabled);
            var fastFault = dataCycles != 0 && transmitBitFault is TransmitBitFault.FastRecessive or TransmitBitFault.FastDominant;
            var dominantFault = transmitBitFault == TransmitBitFault.FastDominant;
            var fastFaultCycles = fastFault ? FastBitFaultCycles(nominal, selected.Layout.Data, dominantFault) : 0;
            if(scanCycles is { } scanCycle && (!fastFault || scanCycle < fastFaultCycles))
            {
                ScheduleWireTransmitAction(selected.Timing.DurationCycles(scanCycle), () =>
                {
                    if(selected == pendingTransmission && selected.State == TransmissionState.OnWire && ProtocolClockFrequency != 0)
                    {
                        ScanTransmitPriorityStatus(selected.Offset);
                    }
                });
            }
            if(delimiterFault && dataCycles != 0)
            {
                // Sample the delimiter in the data phase, then complete its nominal-rate tail before the error flag.
                var sampleCycle = selected.Timing.BitCycles(nominal) + dataCycles - NominalBitTiming.Tail;
                ScheduleWireTransmitAction(selected.Timing.DurationCycles(sampleCycle), () =>
                {
                    if(selected == pendingTransmission)
                    {
                        ReportRecessiveBitError(fastPhase: true);
                    }
                });
                ScheduleWireTransmitAction(selected.AdvanceBits(nominal, dataCycles), () => FailTransmission(selected));
            }
            else if(delimiterFault || fastFault)
            {
                var deadline = fastFault ? selected.AdvanceBits(0, fastFaultCycles) : selected.AdvanceBits(nominal, dataCycles);
                var generation = wireTransmitGeneration;
                ScheduleWireTransmitAction(deadline, () =>
                {
                    if(selected == pendingTransmission)
                    {
                        if(dominantFault) ReportFastDominantBitError();
                        else ReportRecessiveBitError(fastPhase: fastFault);
                    }
                    // An error IRQ observer may have reset the controller synchronously.
                    if(generation == wireTransmitGeneration)
                    {
                        FailTransmission(selected);
                    }
                });
            }
            else
            {
                // A wired receiver can supply ACK even with the virtual peer disabled.
                if(!hostAcknowledges || pinPort?.HasExternalLevel(rxPin) == true)
                {
                    var sample = selected.Timing.BitCycles(nominal + 1) + dataCycles - NominalBitTiming.Tail;
                    ScheduleWireTransmitAction(selected.Timing.DurationCycles(sample), () =>
                    {
                        if(selected == pendingTransmission) selected.PadAcknowledged = RxPadDominant;
                    });
                }
                ScheduleWireTransmitAction(selected.AdvanceBits(nominal + 1, dataCycles), () => EndAckSlot(selected, monitorRx));
            }
        }

        private ulong FastBitFaultCycles(int nominal, int data, bool dominant)
        {
            // ESI, DLC and the following stuff bit guarantee both levels, even with no payload.
            var index = Array.IndexOf(transmitBits, dominant ? (byte)0 : (byte)1, nominal, data);
            var (bit, tail, _) = NominalBitTiming;
            var wire = new FDWireTiming(nominal, data, (bit, tail), DataBitTiming);
            return wire.BitStart(index + 1);
        }

        private (int Nominal, ulong DataCycles, ulong? PriorityScanCycles, int ReservedBit) BeginFrameTiming(Transmission selected)
        {
            if(replayCounterRunning)
            {
                wireReceptionGeneration++;
                StopReplayCounter();
            }
            var (nominal, data, formatBit, _, crcStart, reservedBit) = selected.Layout;
            if(data != 0 && TransceiverDelayCompensationEnabled)
            {
                ScheduleWireTransmitAction(selected.Timing.Duration(formatBit + 1), () =>
                {
                    if(selected == pendingTransmission && selected.State == TransmissionState.OnWire && ProtocolClockFrequency != 0)
                    {
                        CaptureTransceiverDelay();
                    }
                });
            }
            var scanCycles = PriorityScanCycles(crcStart, nominal, data);
            if(data == 0)
            {
                StartFrameCounter();
                return (nominal, 0, scanCycles, reservedBit);
            }
            return (nominal, StartDataPhaseCounter(nominal, data), scanCycles, reservedBit);
        }

        private ulong? PriorityScanCycles(int crcStart, int nominal, int data)
        {
            var scanBit = crcStart + TransmitArbitrationDelay;
            if(scanBit >= nominal + data + AfterAckBits + 1)
            {
                return null;
            }
            var (nominalBit, nominalTail, _) = NominalBitTiming;
            if(data == 0)
            {
                return (ulong)scanBit * nominalBit;
            }
            var (dataBit, dataTail) = DataBitTiming;
            // During the data phase BRS has mixed timing and the CRC delimiter has yet to finish.
            if(scanBit < nominal + data)
            {
                return (ulong)nominal * nominalBit - nominalTail + dataTail + (ulong)(scanBit - nominal) * dataBit;
            }
            return (ulong)(scanBit - data) * nominalBit + (ulong)data * dataBit;
        }

        private ulong StartDataPhaseCounter(int nominal, int data)
        {
            var (nominalBit, nominalTail, _) = NominalBitTiming;
            var (dataBit, dataTail) = DataBitTiming;
            // Rate changes occur at the sample point, so each of these mixed bits has two clock domains.
            StartFrameCounter(new[]
            {
                (nominal - 1, nominalBit),
                (1, nominalBit - nominalTail + dataTail), // BRS.
                (data - 1, dataBit),
                (1, dataBit - dataTail + nominalTail), // CRC delimiter.
            });
            return (ulong)data * dataBit;
        }

        private void EndAckSlot(Transmission selected, bool monitorRx)
        {
            var generation = wireTransmitGeneration;
            if(selected == pendingTransmission && (selected.OutputInterrupted || !(hostAcknowledges || selected.PadAcknowledged)))
            {
                ReportMissingAcknowledgement();
                if(generation != wireTransmitGeneration) return;
                if(monitorRx && !selected.OutputInterrupted && ReceptionPinSelected && pinPort.HasExternalLevel(rxPin))
                {
                    MonitorTransmitError(selected, generation, TimeInterval.Empty, missingAck: true);
                }
                else
                {
                    FailTransmission(selected);
                }
                return;
            }
            if(HighResolutionCapture == TimestampCapturePoint.EndOfFrame)
            {
                ScheduleWireTransmitAction(selected.DurationUntilBits(AfterAckBits - 1), () =>
                {
                    if(selected == pendingTransmission)
                    {
                        selected.SelfReceiveTimestamp = ReadHighResolutionTimer();
                    }
                });
            }
            ScheduleWireTransmitAction(selected.AdvanceBits(AfterAckBits), () =>
            {
                var eof = machine.ClockSource.CurrentValue;
                // The three recessive bits after EOF survive a reset in the FrameSent callback.
                localTransmitOwnsWire = false;
                if(selected == pendingTransmission)
                {
                    ReportAcknowledgedTransmission(selected.Frame.BitRateSwitch);
                    CompleteTransmission(selected);
                }
                if(monitorRx && generation == wireTransmitGeneration && ReceptionPinSelected)
                {
                    MonitorPadFrameEnd(selected.Timing, NominalBitTiming.Tail, offset => eof + selected.DurationUntilCycles(offset),
                        PadFrameEnd.Intermission, Release);
                }
                else
                {
                    ScheduleWireTransmitAction(selected.DurationUntilBits(IntermissionBits), () => Release(IntermissionBits, false), generation);
                }

                void Release(int elapsed, bool joinAtIdentifier)
                {
                    if(TransmissionErrorPassive && externalBusState == ExternalBusState.Finishing)
                    {
                        selected.AdvanceBits(elapsed);
                        SuspendTransmission(selected.DurationUntilBits(SuspendTransmissionBits));
                    }
                    EndIntermission(selected.Timing.Duration(RecessiveSequenceBits), joinAtIdentifier);
                }
            });
        }

        private void FailTransmission(Transmission selected, int errorFrameBits = ErrorFrameBits)
        {
            var generation = wireTransmitGeneration;
            var suspend = MarkTransmissionFailed(selected);
            ScheduleWireTransmitAction(selected.AdvanceBits(errorFrameBits + IntermissionBits),
                () => ResumeAfterError(selected, suspend), generation);
        }

        private bool MarkTransmissionFailed(Transmission selected, TimeInterval flagDelay = default)
        {
            if(selected != pendingTransmission)
            {
                return false;
            }

            var suspend = TransmissionErrorPassive;
            externalBusState = ExternalBusState.Finishing;
            EndFrameCounter();
            selected.State = TransmissionState.Waiting;
            // The fault that crosses the passive threshold still emits an active flag.
            if(selected.PassiveAtStart || TransmissionBusOff) ResetTransmitPad();
            else DriveErrorFlag(flagDelay, selected.DurationUntilBits(ActiveErrorFlagBits));
            if(selected == pendingTransmission && selected.AbortRequested)
            {
                CompleteMailboxAbort(selected.Offset);
            }
            return suspend;
        }

        private void ResumeAfterError(Transmission selected, bool suspend, bool joinAtIdentifier = false)
        {
            // Suspension belongs to the controller even if the failed mailbox was aborted.
            // A controller reset clears the frame's finishing state.
            if(suspend && externalBusState == ExternalBusState.Finishing)
            {
                SuspendTransmission(selected.AdvanceBits(SuspendTransmissionBits));
            }
            if(!TransmissionBusOff && selected == pendingTransmission)
            {
                selected.State = TransmissionState.Ready;
            }
            EndIntermission(selected.Timing.Duration(RecessiveSequenceBits), joinAtIdentifier);
        }

        private void SuspendTransmission(TimeInterval duration)
        {
            var deadline = machine.ElapsedVirtualTime.TimeElapsed + duration;
            transmitSuspendedUntil = deadline;
            machine.ScheduleAction(duration, _ =>
            {
                if(transmitSuspendedUntil != deadline)
                {
                    return;
                }
                transmitSuspendedUntil = null;
                if(!wireScheduled)
                {
                    wireScheduled = true;
                    Arbitrate();
                }
            });
        }

        private void CompleteTransmission(Transmission selected)
        {
            if(externalBusState == ExternalBusState.Transmitting)
            {
                externalBusState = ExternalBusState.Finishing;
            }
            EndFrameCounter();
            pendingTransmission = null;
            var highResolution = HighResolutionCapture == TimestampCapturePoint.EndOfFrame
                ? ReadHighResolutionTimer() : selected.HighResolutionTimestamp;
            selected.Complete(selected.Frame, new FrameTimestamps(selected.Timestamp ?? CaptureFrameTimestamp(), highResolution,
                selected.SelfReceiveTimestamp),
                selected.Layout.CRC);
        }

        private void SendReceiveErrorOnWire(CANMessageFrame frame, ReplayReceiveError replay)
        {
            if(replay.ProtocolException)
            {
                SendProtocolExceptionOnWire(replay);
                return;
            }
            InterruptRecoveryIdle();
            var wakeFrame = ObserveExternalWakeUpActivity();
            FDWireTiming? switchedWire = replay.FastBits != 0 && replay.DetectionBit >= replay.NominalBits
                ? new FDWireTiming(replay.NominalBits, replay.FastBits, ReplayFDNominal, ReplayFDData) : null;
            var fastError = switchedWire is { } timingAtError && timingAtError.IsDataPhase(replay.DetectionBit);
            var errorFlag = SocketBitTime(replay.ErrorFlagBit);
            if(switchedWire is { } wire)
            {
                var flagCycle = fastError && replay.Error != ReceiveError.CRC
                    ? wire.ErrorFlagStart((replay.DetectionBit, wire.TransmitSampleCycle(replay.DetectionBit)))
                    : wire.BitStart(replay.ErrorFlagBit);
                errorFlag = SocketFDTime(flagCycle);
            }
            // This replay includes an external active error flag even if the local receiver is silent.
            replayRecessiveTailAt = machine.ClockSource.CurrentValue + errorFlag + SocketBitTime(ActiveErrorFlagBits);
            UpdateBusIntegration();

            var (bit, tail, _) = NominalBitTiming;
            var timing = new BitTiming(ProtocolEngineClock, bit);
            var generation = wireReceptionGeneration;
            if(!wakeFrame && CanReceiveOnWire && ReceptionPinSelected && timing.MatchesRate(SocketBitRate)
                && (!frame.FDFormat || (FlexibleDataRateEnabled && UseISOCanFD))
                && (switchedWire is null || MatchesSocketDataPhase(timing, bit, tail)))
            {
                externalBusState = ExternalBusState.Receiving;
                TimeInterval detection;
                if(switchedWire is { } switched)
                {
                    detection = SocketFDTime(switched.TransmitSampleCycle(replay.DetectionBit));
                    // An early data-phase error uses the offending bit in place of the mixed-rate CRC delimiter.
                    var fastBits = fastError && replay.Error != ReceiveError.CRC
                        ? replay.DetectionBit - replay.NominalBits + 1 : replay.FastBits;
                    StartDataPhaseCounter(replay.NominalBits, fastBits);
                    replayCounterRunning = true;
                }
                else
                {
                    StartFrameCounter();
                    detection = timing.DurationCycles(timing.BitCycles(replay.DetectionBit) + bit - tail);
                }
                machine.ScheduleAction(detection, _ =>
                {
                    if(generation != wireReceptionGeneration || !CanReceiveOnWire || !ReceptionPinSelected)
                    {
                        return;
                    }
                    externalBusState = ExternalBusState.Finishing;
                    if(CanTransmitOnWire && !TransmissionErrorPassive)
                    {
                        DriveErrorFlag(errorFlag - detection, SocketBitTime(ActiveErrorFlagBits));
                    }
                    ReportReceiveError(replay.Error, fastError);
                });
            }

            machine.ScheduleAction(errorFlag + SocketBitTime(ErrorFrameBits + IntermissionBits), _ =>
            {
                if(switchedWire is not null && generation == wireReceptionGeneration)
                {
                    StopReplayCounter();
                }
                EndIntermission(SocketBitTime(RecessiveSequenceBits));
            });
        }

        private void SendOnWire(CANMessageFrame frame)
        {
            InterruptRecoveryIdle();
            var wakeFrame = ObserveExternalWakeUpActivity();
            var networkingSession = NetworkingSession;
            var networkingFrame = NetworkingReplayCanReceive;
            if(networkingFrame && GlobalStopAcknowledged)
            {
                // Preserve the STOP acknowledgement through the wake frame and its intermission.
                externalBusState = ExternalBusState.PretendedNetworkingStop;
            }
            var (nominal, fast, crcStart, reservedBit) = ReplayFrameTiming(frame);
            var nominalBits = nominal + AfterAckBits + 1;
            var endOfFrame = SocketBitTime(nominalBits)
                + TimeInterval.FromNanoseconds((ulong)fast * (TimeInterval.TicksPerSecond / SocketDataBitRate));
            var frameStart = machine.ClockSource.CurrentValue;
            replayRecessiveTailAt = frameStart + endOfFrame - SocketBitTime(AfterAckBits);
            UpdateBusIntegration();
            var generation = wireReceptionGeneration;
            ushort? timestamp = null;
            uint? highResolution = null;
            var rejectedAtAck = false;
            bool? replaySampleMatch = null;
            (int Bits, ulong BitDuration)[] replayBitPeriods = null;
            if(!wakeFrame && !networkingFrame && ReceptionPinSelected && MatchesTiming())
            {
                // The suspended transmitter becomes a receiver at the peer's SOF.
                transmitSuspendedUntil = null;
                externalBusState = ExternalBusState.Receiving;
                // Reception is valid through EOF6. A later pad remux leaves the frame eligible for move-in.
                var receiveValidity = endOfFrame - SocketBitTime(1);
                replayReceptionValidAt = frameStart + receiveValidity;
                highResolution = CaptureStartTimestamp(frame.FDFormat);
                TimeInterval? highResolutionDelay = HighResolutionCapture switch
                {
                    TimestampCapturePoint.EndOfFrame => receiveValidity,
                    TimestampCapturePoint.ReservedBit when frame.FDFormat => SocketBitTime(reservedBit),
                    _ => null,
                };
                if(highResolutionDelay is { } delay)
                {
                    machine.ScheduleAction(delay, _ =>
                    {
                        if(generation == wireReceptionGeneration && MatchesTiming())
                        {
                            highResolution = ReadHighResolutionTimer();
                        }
                    });
                }
                var timestampDelay = SocketBitTime(TimestampCaptureBit);
                if(replayBitPeriods != null)
                {
                    StartFrameCounter(replayBitPeriods, unitsPerCycle: TimeInterval.TicksPerSecond);
                    replayCounterRunning = true;
                    // With a clock offset the receiver can reach the second ID bit after the sender.
                    var timing = new BitTiming(ProtocolEngineClock, NominalBitCycles);
                    ulong cycles = 0;
                    for(var i = 0; i < TimestampCaptureBit; i++) cycles += replayBitPeriods[i].BitDuration;
                    timestampDelay = timing.DurationScaledCycles(cycles, TimeInterval.TicksPerSecond);
                }
                else if(fast != 0)
                {
                    StartDataPhaseCounter(nominal, fast);
                    replayCounterRunning = true;
                }
                else
                {
                    StartFrameCounter();
                }
                if(PriorityScanCycles(crcStart, nominal, fast) is { } scanCycle)
                {
                    var timing = new BitTiming(ProtocolEngineClock, NominalBitCycles);
                    machine.ScheduleAction(timing.DurationCycles(scanCycle), _ =>
                    {
                        if(generation == wireReceptionGeneration && MatchesTiming())
                        {
                            ScanTransmitPriorityStatus();
                        }
                    });
                }
                machine.ScheduleAction(timestampDelay, _ =>
                {
                    if(generation == wireReceptionGeneration && MatchesTiming())
                    {
                        timestamp = CaptureFrameTimestamp();
                    }
                });
                if(ListenOnly)
                {
                    machine.ScheduleAction(endOfFrame - SocketBitTime(AfterAckBits), _ =>
                    {
                        if(hostAcknowledges || generation != wireReceptionGeneration || !MatchesTiming())
                        {
                            return;
                        }
                        rejectedAtAck = true;
                        externalBusState = ExternalBusState.Finishing;
                        StopReplayCounter();
                        ReportMissingPeerAcknowledgement();
                        machine.ScheduleAction(SocketBitTime(ErrorFrameBits + IntermissionBits),
                            __ => EndIntermission(SocketBitTime(RecessiveSequenceBits)));
                    });
                }
                else
                {
                    var ack = endOfFrame - SocketBitTime(AfterAckBits + 1);
                    machine.ScheduleAction(ack, _ =>
                    {
                        if(generation == wireReceptionGeneration && CanTransmitOnWire && MatchesTiming())
                        {
                            DriveAcknowledgement();
                        }
                    });
                }
            }
            machine.ScheduleAction(endOfFrame, _ =>
            {
                if(rejectedAtAck)
                {
                    return;
                }
                if(externalBusState == ExternalBusState.Receiving)
                {
                    externalBusState = ExternalBusState.Finishing;
                }
                if(generation == wireReceptionGeneration)
                {
                    if(replayBitPeriods == null)
                    {
                        StopReplayCounter();
                    }
                    if(timestamp is { } captured && MatchesTiming() && CompleteReceiveProtocol(frame))
                    {
                        var timestamps = new FrameTimestamps(captured, highResolution);
                        // Keep receive matching separate from move-in at the second bit of intermission.
                        HandleReceivedFrame(frame, timestamps, scheduleMoveIn: ScheduleMoveIn, timedMailboxMoveIn: !frame.RemoteFrame);
                    }
                }
                if(networkingFrame && networkingSession == NetworkingSession && NetworkingReplayCanReceive)
                {
                    ReceiveNetworkingFrame(frame);
                }
                machine.ScheduleAction(SocketBitTime(IntermissionBits), _ =>
                {
                    // The receiver's final bit boundary can follow the transmitter's EOF.
                    if(replayBitPeriods != null && generation == wireReceptionGeneration)
                    {
                        StopReplayCounter();
                    }
                    EndIntermission(SocketBitTime(RecessiveSequenceBits));
                });
            });

            bool MatchesTiming() => MatchesReplayTiming(frame, nominalBits, fast, reservedBit, ref replaySampleMatch, ref replayBitPeriods);

            void ScheduleMoveIn(Action moveIn)
            {
                // The RX SMB can start move-in at the second intermission bit, independent of pad routing after EOF.
                machine.ScheduleAction(SocketBitTime(1), _ =>
                {
                    if(generation == wireReceptionGeneration && CanReceiveOnWire)
                    {
                        moveIn();
                    }
                });
            }
        }

        private bool NetworkingReplayCanReceive => NetworkingCanReceive && ReceptionPinSelected
            && new BitTiming(NetworkingClock, NominalBitCycles).MatchesRate(SocketBitRate);

        private static (int Nominal, int Data, int CRCStart, int ReservedBit) ReplayFrameTiming(CANMessageFrame frame)
        {
            if(frame.FDFormat)
            {
                var (nominal, data, _, _, crcStart, reservedBit) = EncodeFDFrame(frame, iso: true);
                return (nominal, data, crcStart, reservedBit);
            }
            var classic = EncodeClassicFrame(frame);
            return (classic.Bits - AfterAckBits - 1, 0, classic.CRCStart, -1);
        }

        private static (byte[] Bits, int CRCDelimiter) MutateClassicReplayFrame(CANMessageFrame frame, ReceiveError mutation)
        {
            const int crcTrailer = AfterAckBits + 2; // CRC delimiter, ACK slot, ACK delimiter and EOF.
            var (length, _, _) = EncodeClassicFrame(frame);
            var bits = new byte[length + 1]; // Flipping the last CRC bit can add one terminal stuff bit.
            EncodeClassicFrame(frame, bits);
            var crcDelimiter = length - crcTrailer;
            if(mutation == ReceiveError.Form)
            {
                bits[crcDelimiter] = 0;
                return (bits, crcDelimiter);
            }

            byte previous = 1;
            var run = 0;
            var lastDataBit = 0;
            var flippedBitNeedsStuffing = false;
            for(var index = 0; index < crcDelimiter; index++)
            {
                var level = bits[index];
                if(run == 5)
                {
                    if(mutation == ReceiveError.Stuff)
                    {
                        bits[index] = previous;
                        return (bits, crcDelimiter);
                    }
                    run = 1;
                }
                else
                {
                    lastDataBit = index;
                    flippedBitNeedsStuffing = level != previous && run == 4;
                    run = level == previous ? run + 1 : 1;
                }
                previous = level;
            }
            if(mutation == ReceiveError.Stuff)
            {
                throw new RecoverableException("The selected classic CAN frame contains no dynamic stuff bit");
            }

            // Toggle the last logical checksum bit, then encode any required terminal stuff bit and the fixed trailer.
            var oldCRCBit = bits[lastDataBit];
            bits[lastDataBit] ^= 1;
            crcDelimiter = lastDataBit + 1;
            if(flippedBitNeedsStuffing) bits[crcDelimiter++] = oldCRCBit;
            Array.Fill(bits, (byte)1, crcDelimiter, crcTrailer);
            bits[crcDelimiter + 1] = 0; // An external peer ACKs, keeping the checksum error isolated from missing ACK.
            return (bits, crcDelimiter);
        }

        private bool MatchesReplayTiming(CANMessageFrame frame, int nominalBits, int fastBits, int reservedBit,
            ref bool? replaySampleMatch, ref (int Bits, ulong BitDuration)[] replayBitPeriods)
        {
            if(!CanReceiveOnWire || (frame.FDFormat && (!FlexibleDataRateEnabled || !UseISOCanFD)))
            {
                return false;
            }

            var (bit, tail, quantum) = NominalBitTiming;
            var timing = new BitTiming(ProtocolEngineClock, bit);
            if(timing.MatchesRate(SocketBitRate) && (fastBits == 0 || MatchesSocketDataPhase(timing, bit, tail)))
            {
                return true;
            }

            var tripleSampling = !frame.FDFormat && TripleSamplingEnabled;
            replaySampleMatch ??= FitsResynchronizedReplayFrame(frame, nominalBits, fastBits, timing,
                (bit - tail, tail, quantum), tripleSampling, reservedBit, out replayBitPeriods);
            return replaySampleMatch.Value;
        }

        private bool MatchesSocketDataPhase(BitTiming nominalTiming, ulong nominalBit, ulong nominalTail)
        {
            var (dataBit, dataTail) = DataBitTiming;
            return nominalTiming.MatchesRate(SocketDataBitRate, dataBit)
                && nominalTail * ReplayFDNominal.Bit == nominalBit * ReplayFDNominal.Tail
                && dataTail * ReplayFDData.Bit == dataBit * ReplayFDData.Tail;
        }

        private bool FitsResynchronizedReplayFrame(CANMessageFrame frame, int nominalBits, int fastBits, BitTiming timing,
            (ulong Sample, ulong Tail, ulong Quantum) nominal, bool tripleSampling, int reservedBit,
            out (int Bits, ulong BitDuration)[] replayBitPeriods)
        {
            replayBitPeriods = null;
            if(timing.Frequency == 0 || timing.Divider == 0 || (tripleSampling && nominal.Sample < 2 * nominal.Quantum))
            {
                return false;
            }

            var peerBits = new byte[nominalBits + fastBits];
            if(frame.FDFormat)
            {
                EncodeFDFrame(frame, iso: true, peerBits);
            }
            else
            {
                EncodeClassicFrame(frame, peerBits);
            }

            // A replay carries no timing profile. Model a fixed transmitter at the socket rates with 81.25%/75% sample points.
            FDWireTiming? peer = fastBits != 0 ? new FDWireTiming(nominalBits - AfterAckBits - 1, fastBits, ReplayFDNominal, ReplayFDData) : null;
            var scale = (UInt128)SocketBitRate * timing.Divider * (peer.HasValue ? ReplayFDNominal.Bit : 1);
            var nominalPhase = new ReplaySamplePhase(nominal.Sample, nominal.Tail, nominal.Quantum, NominalJumpWidth(), scale);
            var fastPhase = peer.HasValue ? DataResynchronizationPhase(scale) : default;
            var bitPeriods = new (int Bits, ulong BitDuration)[peerBits.Length];
            if(!timing.ResynchronizePeerBits(peerBits, nominalPhase, tripleSampling, reservedBit, peer, fastPhase, scale, bitPeriods))
            {
                return false;
            }
            replayBitPeriods = bitPeriods;
            return true;
        }

        private ReplaySamplePhase DataResynchronizationPhase(UInt128 scale)
        {
            const uint expandedTiming = 1u << 13;
            var (bit, tail) = DataBitTiming;
            if((base.ReadDoubleWord((long)Registers.Control2) & expandedTiming) != 0)
            {
                var prescalers = base.ReadDoubleWord((long)Registers.EnhancedCanBitTimingPrescalers);
                var data = base.ReadDoubleWord((long)Registers.EnhancedDataPhaseCanBitTiming);
                return new ReplaySamplePhase(bit - tail, tail, 1 + (prescalers >> 16), 1 + ((data >> 22) & 0xf), scale);
            }

            var fdcbt = base.ReadDoubleWord((long)Registers.CanFdBitTiming);
            return new ReplaySamplePhase(bit - tail, tail, 1 + ((fdcbt >> 20) & 0x3ff), 1 + ((fdcbt >> 16) & 7), scale);
        }

        private ulong NominalJumpWidth()
        {
            const uint expandedTiming = 1u << 13, extendedTiming = 1u << 31;
            if((base.ReadDoubleWord((long)Registers.Control2) & expandedTiming) != 0)
            {
                var nominal = base.ReadDoubleWord((long)Registers.EnhancedNominalCanBitTiming);
                return 1 + ((nominal >> 22) & 0x7f);
            }

            var cbt = base.ReadDoubleWord((long)Registers.CanBitTiming);
            return (cbt & extendedTiming) != 0 ? 1 + ((cbt >> 16) & 0x1f)
                : 1 + ((base.ReadDoubleWord((long)Registers.Control1) >> 22) & 3);
        }

        private void StopReplayCounter()
        {
            if(replayCounterRunning)
            {
                replayCounterRunning = false;
                EndFrameCounter();
            }
        }

        private void UpdateBusIntegration()
        {
            if(!busIntegrationPending)
            {
                return;
            }
            // Pretended Networking keeps the protocol engine running after CHI stops.
            var networking = NetworkingCanReceive;
            if(waitForRxMux || (!networking && !ProtocolPrescalerRunning))
            {
                ClearBusIntegrationWindow();
                return;
            }

            var clock = networking ? NetworkingClock : ProtocolEngineClock;
            var (bit, _, quantum) = NominalBitTiming;
            var filterEnabled = IntegrationEdgeFilterEnabled;
            if(busIntegrationTiming != (clock, bit, quantum, filterEnabled))
            {
                ClearBusIntegrationWindow();
                busIntegrationTiming = (clock, bit, quantum, filterEnabled);
            }

            // A clock callback may run before the end of the machine time slice.
            var now = machine.ClockSource.CurrentValue;
            var timing = new BitTiming(clock, bit);
            var qualify = timing.DurationCycles(2 * quantum);
            if(busIntegrationDominantAt is { } edge && now >= edge + qualify)
            {
                ClearBusIntegrationWindow();
            }
            if(RxPadDominant)
            {
                if(!filterEnabled || !busIntegrationRecessiveAt.HasValue)
                {
                    ClearBusIntegrationWindow();
                    return;
                }
                busIntegrationDominantAt ??= now;
                ArmBusIntegration(busIntegrationDominantAt.Value + qualify, now);
                return;
            }

            busIntegrationDominantAt = null;
            var start = busIntegrationRecessiveAt ?? now;
            if(ReceptionPinSelected && replayRecessiveTailAt > start)
            {
                start = replayRecessiveTailAt;
            }
            busIntegrationRecessiveAt = start;
            var deadline = start + timing.Duration(RecessiveSequenceBits);
            if(now < deadline)
            {
                ArmBusIntegration(deadline, now);
                return;
            }

            busIntegrationPending = false;
            ClearBusIntegrationWindow();
            WakeBus();
        }

        private void ClearBusIntegrationWindow()
        {
            busIntegrationRecessiveAt = null;
            busIntegrationDominantAt = null;
            busIntegrationDeadline = null;
        }

        private void ArmBusIntegration(TimeInterval deadline, TimeInterval now)
        {
            if(busIntegrationDeadline == deadline)
            {
                return;
            }
            busIntegrationDeadline = deadline;
            machine.ScheduleAction(deadline - now, _ =>
            {
                if(busIntegrationDeadline == deadline)
                {
                    busIntegrationDeadline = null;
                    UpdateBusIntegration();
                }
            });
        }

        protected override uint BusRecoveryProgress => (uint)Math.Min(RecoverySequenceCount,
            recoverySequences + IdleSequencesElapsed());

        protected override void OnBusOffEntered()
        {
            // An abort can release the mailbox before an extended error flag causes bus-off.
            recoveryTiming = pendingTransmission?.Timing ?? new BitTiming(ProtocolEngineClock, NominalBitCycles);
            recoverySequences = 0;
            recoveryTarget = RecoverySequenceCount;
            recoveryHeld = ManualBusRecovery;
            recoveryIdleStart = null;
            recoveryCountingSince = machine.ElapsedVirtualTime.TimeElapsed;
            recoveryEpoch++;
            ClearRecoveryEdge();
            UpdateRecoveryEdge();
        }

        private void UpdateRecoveryClock(bool restart)
        {
            if(!TransmissionBusOff)
            {
                return;
            }
            if(!ProtocolPrescalerRunning)
            {
                InterruptRecoveryIdle();
                ClearRecoveryEdge();
                return;
            }
            var timing = new BitTiming(ProtocolEngineClock, NominalBitCycles);
            if(restart || timing.Frequency != recoveryTiming.Frequency || timing.Divider != recoveryTiming.Divider
                || timing.BitCycles(1) != recoveryTiming.BitCycles(1))
            {
                // Count complete groups at the old rate and start a fresh group at the new rate.
                InterruptRecoveryIdle();
                if(!TransmissionBusOff)
                {
                    return;
                }
                ClearRecoveryEdge();
                recoveryTiming = timing;
                recoveryCountingSince = machine.ElapsedVirtualTime.TimeElapsed;
            }
            UpdateRecoveryEdge();
        }

        private void UpdateRecoveryEdge()
        {
            if(!ProtocolPrescalerRunning)
            {
                return;
            }
            var dominant = RxPadDominant;
            if(dominant == recoveryDominantSince.HasValue)
            {
                return;
            }
            if(!dominant)
            {
                if(recoveryDominantQualified)
                {
                    recoveryCountingSince = machine.ElapsedVirtualTime.TimeElapsed;
                }
                ClearRecoveryEdge();
                if(recoveryIdleStart.HasValue)
                {
                    ArmRecoveryTimer();
                }
                else if(!wireScheduled)
                {
                    ObserveIdleBus();
                }
                return;
            }

            recoveryDominantSince = machine.ElapsedVirtualTime.TimeElapsed;
            if(!IntegrationEdgeFilterEnabled)
            {
                QualifyRecoveryEdge();
                return;
            }
            var edge = ++recoveryEdgeGeneration;
            var timing = new BitTiming(ProtocolEngineClock, NominalBitCycles);
            machine.ScheduleAction(timing.DurationCycles(2 * NominalBitTiming.Quantum), _ =>
            {
                if(edge == recoveryEdgeGeneration && TransmissionBusOff)
                {
                    QualifyRecoveryEdge();
                }
            });
        }

        private void ClearRecoveryEdge()
        {
            recoveryDominantSince = null;
            recoveryDominantQualified = false;
            recoveryEdgeGeneration++;
        }

        private void QualifyRecoveryEdge()
        {
            recoveryDominantQualified = true;
            InterruptRecoveryIdle();
        }

        private void InterruptRecoveryIdle()
        {
            if(recoveryIdleStart.HasValue)
            {
                CountIdleSequences();
                recoveryIdleStart = null;
                recoveryEpoch++;
            }
        }

        protected override void OnRecoveryPolicyChanged()
        {
            if(!TransmissionBusOff || !recoveryHeld || ManualBusRecovery)
            {
                return;
            }
            machine.ClockSource.ExecuteInLock(() =>
            {
                CountIdleSequences();
                recoveryHeld = false;
                if(recoverySequences == RecoverySequenceCount)
                {
                    recoveryTarget++;
                    recoveryCountingSince = machine.ElapsedVirtualTime.TimeElapsed;
                    recoveryIdleStart = null;
                    if(ProtocolPrescalerRunning && !wireScheduled && !recoveryDominantSince.HasValue)
                    {
                        BeginRecoveryIdle(recoveryCountingSince);
                    }
                }
                if(recoveryIdleStart.HasValue)
                {
                    ArmRecoveryTimer();
                }
            });
        }

        private void EndIntermission(TimeInterval recessiveTime, bool joinAtIdentifier = false)
        {
            localTransmitOwnsWire = false;
            // Either the valid frame tail or the error delimiter plus intermission is recessive for 11 bits.
            TrackRecoveryTail(recessiveTime);
            var releasedNetworkingStop = NetworkingStopOnWire;
            externalBusState = ExternalBusState.Idle;
            FinishPendingModeChange();
            if(power.LowPowerRequested || releasedNetworkingStop)
            {
                RefreshClock();
                power.RecheckLowPower();
            }
            Arbitrate(joinAtIdentifier);
            // The peer's retry can publish SOF before our intermission callback at the same tick.
            if(!wireScheduled && pendingPadStart == machine.ClockSource.CurrentValue && RxPadDominant)
            {
                ObserveDominantEdge();
            }
            pendingPadStart = null;
        }

        private void TrackRecoveryTail(TimeInterval recessiveTime)
        {
            if(!TransmissionBusOff || !ProtocolPrescalerRunning || recoveryDominantQualified || recoverySequences == recoveryTarget)
            {
                return;
            }
            var tailStart = machine.ElapsedVirtualTime.TimeElapsed - recessiveTime;
            BeginRecoveryIdle(tailStart > recoveryCountingSince ? tailStart : recoveryCountingSince);
            CountIdleSequences();
            // A pending pad pulse either invalidates the unfinished tail or allows it to continue.
            if(recoveryIdleStart.HasValue && !recoveryDominantSince.HasValue)
            {
                ArmRecoveryTimer();
            }
        }

        private void ObserveIdleBus()
        {
            if(TransmissionBusOff && ProtocolPrescalerRunning && !recoveryDominantSince.HasValue
                && !recoveryIdleStart.HasValue && recoverySequences < recoveryTarget)
            {
                BeginRecoveryIdle(machine.ElapsedVirtualTime.TimeElapsed);
                ArmRecoveryTimer();
            }
        }

        private void BeginRecoveryIdle(TimeInterval start)
        {
            recoveryIdleStart = start;
            recoveryIdleSequencesCounted = 0;
        }

        private int IdleSequencesElapsed()
        {
            if(!recoveryIdleStart.HasValue)
            {
                return 0;
            }
            // A pulse can still qualify. Count through the falling edge until its outcome is known.
            var end = recoveryDominantSince ?? machine.ElapsedVirtualTime.TimeElapsed;
            if(end <= recoveryIdleStart.Value)
            {
                return 0;
            }
            var elapsed = end - recoveryIdleStart.Value;
            var elapsedScaledCycles = (UInt128)elapsed.Ticks * recoveryTiming.Frequency;
            var sequenceScaledCycles = (UInt128)recoveryTiming.BitCycles(RecessiveSequenceBits) * recoveryTiming.Divider
                * TimeInterval.TicksPerSecond;
            var completed = (int)UInt128.Min(elapsedScaledCycles / sequenceScaledCycles, (uint)recoveryTarget);
            return Math.Max(0, completed - recoveryIdleSequencesCounted);
        }

        private void CountIdleSequences()
        {
            var sequences = IdleSequencesElapsed();
            if(sequences != 0)
            {
                recoveryIdleSequencesCounted += sequences;
                CountRecoverySequences(sequences);
            }
        }

        private void CountRecoverySequences(int sequences)
        {
            var previous = recoverySequences;
            recoverySequences = Math.Min(recoveryTarget, previous + sequences);
            if(previous < RecoverySequenceCount && recoverySequences >= RecoverySequenceCount)
            {
                ReportBusRecoveryWindowComplete();
            }
            if(!recoveryHeld && recoverySequences == recoveryTarget)
            {
                recoveryIdleStart = null;
                FinishBusRecovery();
                if(pendingTransmission?.State == TransmissionState.Waiting)
                {
                    pendingTransmission.State = TransmissionState.Ready;
                    WakeBus();
                }
            }
        }

        private void ArmRecoveryTimer()
        {
            var epoch = ++recoveryEpoch;
            var groups = recoveryIdleSequencesCounted + recoveryTarget - recoverySequences;
            var deadline = recoveryIdleStart.Value + recoveryTiming.Duration(groups * RecessiveSequenceBits);
            var now = machine.ElapsedVirtualTime.TimeElapsed;
            machine.ScheduleAction(deadline > now ? deadline - now : TimeInterval.Empty, _ =>
            {
                if(epoch == recoveryEpoch && recoveryIdleStart.HasValue && !recoveryDominantSince.HasValue)
                {
                    CountIdleSequences();
                    if(recoverySequences == recoveryTarget)
                    {
                        recoveryIdleStart = null;
                    }
                    else
                    {
                        ArmRecoveryTimer();
                    }
                }
            });
        }

        private static TimeInterval SocketBitTime(int bits)
        {
            return TimeInterval.FromMicroseconds((ulong)bits * (1000000 / SocketBitRate));
        }

        private static TimeInterval SocketFDTime(ulong quanta)
            => TimeInterval.FromNanoseconds(quanta * (TimeInterval.TicksPerSecond / SocketBitRate / ReplayFDNominal.Bit));

        private static int CompareArbitration(CANMessageFrame first, CANMessageFrame second)
        {
            var comparison = first.StandardIdPart.CompareTo(second.StandardIdPart);
            if(comparison != 0) return comparison;
            // Standard frames dominate a matching extended prefix at RTR/SRR or IDE.
            comparison = first.ExtendedFormat.CompareTo(second.ExtendedFormat);
            if(comparison != 0) return comparison;
            comparison = first.Id.CompareTo(second.Id);
            return comparison != 0 ? comparison : first.RemoteFrame.CompareTo(second.RemoteFrame);
        }

        private void ForwardFrame(CANMessageFrame frame)
        {
            if(ProtocolClockFrequency != 0 && pinControl.IsSelected(txPin, pinFunction))
            {
                TraceFrame(frame);
                FrameSent?.Invoke(frame);
            }
        }

        private void TraceFrame(CANMessageFrame frame)
        {
            if(hostTrace == null)
            {
                return;
            }
            var time = (ulong)machine.ElapsedVirtualTime.TimeElapsed.TotalMicroseconds;
            var id = frame.Id.ToString(frame.ExtendedFormat ? "X8" : "X3");
            var data = frame.RemoteFrame ? "R" + frame.Data.Length : Convert.ToHexString(frame.Data);
            if(frame.FDFormat)
            {
                var flags = ReplayFDF | (frame.BitRateSwitch ? ReplayBRS : 0) | (frame is ErrorPassiveFDFrame ? ReplayESI : 0);
                data = $"#{flags:X1}{data}";
            }
            else if(frame is ClassicFrameWithRawDLC classic)
            {
                data = $"{data}_{classic.DLC:X1}";
            }
            try
            {
                hostTrace.WriteLine(FormattableString.Invariant(
                    $"({time / 1000000}.{time % 1000000:D6}) {traceInterface} {id}#{data}"));
            }
            catch(IOException error)
            {
                this.Log(LogLevel.Error, "Unable to write virtual CAN trace: {0}", error.Message);
                var failedTrace = hostTrace;
                hostTrace = null;
                try
                {
                    failedTrace.Dispose();
                }
                catch(IOException)
                {
                }
            }
        }

        private async Task ReceiveFrames(Socket endpoint)
        {
            var buffer = new byte[MaxReplayFrameLength + 1];
            try
            {
                while(true)
                {
                    int count;
                    try
                    {
                        count = await endpoint.ReceiveAsync(buffer.AsMemory(), SocketFlags.None).ConfigureAwait(false);
                    }
                    catch(SocketException error) when(error.SocketErrorCode == SocketError.MessageSize)
                    {
                        continue;
                    }
                    if(count > MaxReplayFrameLength)
                    {
                        continue;
                    }
                    if(count == 5 && buffer[0] == 'A' && buffer[1] == 'C' && buffer[2] == 'K' && buffer[3] == '#'
                        && (buffer[4] == '0' || buffer[4] == '1'))
                    {
                        SetHostAck(buffer[4] == '1');
                        continue;
                    }
                    if(count == 5 && buffer[0] == 'E' && buffer[1] == 'R' && buffer[2] == 'R' && buffer[3] == '#'
                        && (buffer[4] == '0' || buffer[4] == '1'))
                    {
                        SetTransmitBitError(buffer[4] == '1');
                        continue;
                    }
                    var text = Encoding.ASCII.GetString(buffer, 0, count);
                    if(TryParseReplayFrame(text.AsSpan(), out var frame))
                    {
                        QueueHostFrame(frame);
                    }
                }
            }
            catch(ObjectDisposedException)
            {
            }
            catch(SocketException error) when(error.SocketErrorCode == SocketError.OperationAborted)
            {
            }
            catch(SocketException error)
            {
                this.Log(LogLevel.Error, "Virtual CAN input stopped: {0}", error.Message);
            }
        }

        private static bool TryParseReplayFrame(ReadOnlySpan<char> text, out CANMessageFrame frame)
        {
            frame = null;
            var delimiter = text.IndexOf('#');
            var extended = delimiter == 8;
            if((delimiter != 3 && !extended)
                || !uint.TryParse(text.Slice(0, delimiter), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var id)
                || id > (extended ? 0x1fffffffu : 0x7ffu))
            {
                return false;
            }

            var payload = text.Slice(delimiter + 1);
            var fd = payload.Length != 0 && payload[0] == '#';
            var flags = 0;
            byte rawDLC = 0;
            if(!fd && payload.Length >= 2 && payload[^2] == '_')
            {
                if(!byte.TryParse(payload.Slice(payload.Length - 1), NumberStyles.AllowHexSpecifier,
                    CultureInfo.InvariantCulture, out rawDLC) || rawDLC <= 8)
                {
                    return false;
                }
                payload = payload.Slice(0, payload.Length - 2);
            }
            if(fd)
            {
                if(payload.Length < 2 || payload[1] < '0' || payload[1] > '7')
                {
                    return false;
                }
                flags = payload[1] - '0';
                payload = payload.Slice(2);
            }
            else if(payload.Length != 0 && (payload[0] == 'R' || payload[0] == 'r'))
            {
                if(payload.Length > 2 || (payload.Length == 2 && (payload[1] < '0' || payload[1] > '8')))
                {
                    return false;
                }
                var dlc = payload.Length == 2 ? payload[1] - '0' : 0;
                if(rawDLC != 0 && dlc != 8)
                {
                    return false;
                }
                var data = new byte[dlc];
                frame = rawDLC != 0 ? new ClassicFrameWithRawDLC(id, data, extended, true, rawDLC)
                    : new CANMessageFrame(id, data, extendedFormat: extended, remoteFrame: true);
                return true;
            }
            var length = payload.Length / 2;
            if((payload.Length & 1) != 0 || (rawDLC != 0 && length != 8)
                || (fd ? length > 64 || !CANDataLengthCode.TryFromPayloadLength(length, out _) : length > 8))
            {
                return false;
            }
            try
            {
                var brs = (flags & ReplayBRS) != 0;
                var data = Convert.FromHexString(payload);
                frame = rawDLC != 0 ? new ClassicFrameWithRawDLC(id, data, extended, false, rawDLC)
                    : new CANMessageFrame(id, data, extendedFormat: extended, fdFormat: fd, bitRateSwitch: brs);
                if((flags & ReplayESI) != 0)
                {
                    frame = new ErrorPassiveFDFrame(frame, brs);
                }
                return true;
            }
            catch(FormatException)
            {
                return false;
            }
        }

        private void UpdateMailboxInterrupts()
        {
            var low = base.ReadDoubleWord((long)Registers.InterruptMasks1)
                & base.ReadDoubleWord((long)Registers.InterruptFlags1) & LegacyFifoInterruptMask;
            var high = base.ReadDoubleWord((long)Registers.InterruptMasks2)
                & base.ReadDoubleWord((long)Registers.InterruptFlags2);
            if(!BusClockEnabled)
            {
                low = high = 0;
            }
            Mailbox0To15.Set((low & 0xFFFF) != 0);
            Mailbox16To31.Set((low >> 16) != 0);
            Mailbox32To47.Set((high & 0xFFFF) != 0);
            Mailbox48To63.Set((high >> 16) != 0);
        }

        protected override bool DeferMailboxAbort(ulong offset)
        {
            var selected = pendingTransmission;
            if(selected == null)
            {
                return base.DeferMailboxAbort(offset);
            }
            if(selected.Offset != offset || selected.State != TransmissionState.OnWire)
            {
                return false;
            }
            selected.AbortRequested = true;
            return true;
        }

        protected override void CompleteMailboxAbort(ulong offset)
        {
            machine.ClockSource.ExecuteInLock(() =>
            {
                if(pendingTransmission?.Offset == offset)
                {
                    pendingTransmission = null;
                }
                base.CompleteMailboxAbort(offset);
            });
        }

        private const uint NominalBitRate = 500000;
        private const uint SocketBitRate = 500000;
        private const uint SocketDataBitRate = 2000000;
        private static readonly (ulong Bit, ulong Tail) ReplayFDNominal = (16, 3), ReplayFDData = (4, 1);
        private const int MaxReplayFrameLength = 8 + 2 + 1 + 2 * 64; // Extended ID, ##, flags and payload.
        private const int ReplayBRS = 1, ReplayESI = 2, ReplayFDF = 4;
        private const int TimestampCaptureBit = 2; // From SOF to the start of the second identifier bit.
        private const int IntermissionBits = 3;
        private const int AfterAckBits = 8; // ACK delimiter and EOF.
        private const int ActiveErrorFlagBits = 6;
        private const int ErrorDelimiterBits = 8;
        private const int ErrorFrameBits = ActiveErrorFlagBits + ErrorDelimiterBits;
        private const int MaximumFDWireBits = 768; // Extended 64-byte frame including stuff bits and EOF.
        private const int SuspendTransmissionBits = 8;
        private const int RecoverySequenceCount = 128;
        private const int RecessiveSequenceBits = 11;
        private readonly IMachine machine;
        private readonly YuntuPinControl pinControl;
        private readonly YuntuGPIO pinPort;
        private readonly YuntuDMA dma;
        private readonly int rxRequest;
        private readonly YuntuIPC clocks;
        private readonly YuntuPowerController power;
        private readonly YuntuCycleTimer loopbackTimer;
        private readonly int clockIndex;
        private readonly int rxPin, txPin;
        private readonly uint pinFunction;
        private Socket hostInput;
        private StreamWriter hostTrace;
        private string traceInterface;
        private readonly Queue<(CANMessageFrame Frame, ReplayReceiveError? Error)> hostFrames = new();
        private Transmission pendingTransmission;
        private bool mailboxHooksRequested;
        private bool hostAcknowledges = true;
        private bool filteredRxHigh = true;
        private TransmitBitFault transmitBitFault;
        private bool wireScheduled;
        private TimeInterval? arbitrationAt;
        private bool localTransmitOwnsWire;
        private TimeInterval? transmitSuspendedUntil;
        private ExternalBusState externalBusState;
        private uint wireReceptionGeneration, wireTransmitGeneration;
        private (ulong Frequency, ulong Divider) replayClock = (0, 1);
        private bool replayCounterRunning;
        private bool loopbackIntermission;
        private ulong loopbackClockDivider = 1;
        private bool busIntegrationPending;
        private ((ulong Frequency, ulong Divider) Clock, ulong Bit, ulong Quantum, bool FilterEnabled) busIntegrationTiming;
        private TimeInterval replayRecessiveTailAt;
        private TimeInterval? replayReceptionValidAt;
        private TimeInterval? busIntegrationRecessiveAt, busIntegrationDominantAt, busIntegrationDeadline;
        private BitTiming recoveryTiming;
        private TimeInterval? recoveryIdleStart;
        private TimeInterval? recoveryDominantSince;
        private TimeInterval recoveryCountingSince;
        private int recoverySequences, recoveryTarget, recoveryIdleSequencesCounted;
        private uint recoveryEpoch, recoveryEdgeGeneration;
        private bool recoveryHeld, recoveryDominantQualified;

        private sealed class Transmission
        {
            public Transmission(ulong offset, Func<CANMessageFrame> moveOut,
                Action<CANMessageFrame, FrameTimestamps, uint> complete)
            {
                Offset = offset;
                this.moveOut = moveOut;
                Complete = complete;
            }

            public CANMessageFrame ReadAttemptFrame() => requestedFrame ?? moveOut();

            public Transmission ForRetry() => new Transmission(Offset, moveOut, Complete)
            {
                requestedFrame = requestedFrame,
                AbortRequested = AbortRequested,
            };

            public void StartAttempt(CANMessageFrame frame, BitTiming timing, bool allowBitRateSwitch, bool errorPassive, bool iso)
            {
                requestedFrame = frame;
                Timing = timing;
                ISO = iso;
                OutputInterrupted = false;
                PadAcknowledged = false;
                PassiveAtStart = errorPassive;
                Timestamp = null;
                HighResolutionTimestamp = null;
                SelfReceiveTimestamp = null;
                Frame = PrepareTransmittedFrame(requestedFrame, allowBitRateSwitch, errorPassive);
                advancedCycles = 0;
            }

            public TimeInterval AdvanceBits(int bits, ulong dataCycles = 0)
            {
                var cycles = Timing.BitCycles(bits) + dataCycles;
                var duration = DurationUntilCycles(cycles);
                advancedCycles += cycles;
                return duration;
            }

            public TimeInterval DurationUntilBits(int bits) => DurationUntilCycles(Timing.BitCycles(bits));

            // A wire error replaces the previously scheduled ACK or EOF deadline.
            public void SetFrameCycle(ulong cycle) => advancedCycles = cycle;

            // Round cumulative time so ACK, EOF and intermission share one bit phase.
            public TimeInterval DurationUntilCycles(ulong cycles)
                => Timing.DurationCycles(advancedCycles + cycles) - Timing.DurationCycles(advancedCycles);

            public BitTiming Timing { get; private set; }
            public CANMessageFrame Frame { get; private set; }
            public bool HasAttempted => requestedFrame != null;
            public bool ISO { get; private set; }
            public bool PassiveAtStart { get; private set; }
            public ushort? Timestamp;
            public uint? HighResolutionTimestamp;
            public uint? SelfReceiveTimestamp;
            public (int Nominal, int Data, int FormatBit, uint CRC, int CRCStart, int ReservedBit) Layout;
            public ulong LoopbackCycles;
            public ulong? LoopbackPriorityScanCycle;
            public ulong? LoopbackHighResolutionCycle;
            public ulong LoopbackNextCycle;
            public readonly ulong Offset;
            public readonly Action<CANMessageFrame, FrameTimestamps, uint> Complete;
            public TransmissionState State;
            public bool AbortRequested;
            public bool OutputInterrupted;
            public bool PadAcknowledged;
            private readonly Func<CANMessageFrame> moveOut;
            private CANMessageFrame requestedFrame;
            private ulong advancedCycles;
        }

        private readonly struct FDWireTiming
        {
            public FDWireTiming(int nominalBits, int dataBits, (ulong Bit, ulong Tail) nominal, (ulong Bit, ulong Tail) data,
                ulong? secondarySampleOffset = null)
            {
                this.nominalBits = nominalBits;
                this.dataBits = dataBits;
                this.nominal = nominal;
                this.data = data;
                this.secondarySampleOffset = secondarySampleOffset;
            }

            public ulong EndOfCRC => (ulong)nominalBits * nominal.Bit + (ulong)dataBits * data.Bit;

            public int BitsThroughCRC => nominalBits + dataBits;

            public bool IsDataPhase(int index) => index >= nominalBits && index < nominalBits + dataBits;

            public ulong BitStart(int index) => SampleCycle(index) - (IsDataPhase(index) ? data.Bit - data.Tail : nominal.Bit - nominal.Tail);

            public ulong TransmitSampleCycle(int index) => IsDataPhase(index) && secondarySampleOffset is { } offset
                ? BitStart(index) + offset : SampleCycle(index);

            public ulong ErrorFlagStart((int Bit, ulong Cycle) error)
            {
                // A secondary sample can detect a mismatch on either side of the regular sample point.
                var sample = SampleCycle(error.Bit);
                if(sample < error.Cycle)
                {
                    sample += data.Bit;
                }
                return sample + nominal.Tail;
            }

            private ulong SampleCycle(int index)
            {
                // BRS samples at the nominal rate. CRC delimiter samples at the data rate.
                if(IsDataPhase(index))
                {
                    return (ulong)nominalBits * nominal.Bit - nominal.Tail + (ulong)(index - nominalBits + 1) * data.Bit;
                }
                return index < nominalBits ? (ulong)(index + 1) * nominal.Bit - nominal.Tail
                    : EndOfCRC + (ulong)(index - nominalBits - dataBits + 1) * nominal.Bit - nominal.Tail;
            }

            public (int Bit, ulong Cycle) FindErrorFlagSample(byte[] bits, ulong start, ulong end)
            {
                for(var bit = 0; bit < BitsThroughCRC + 1 + AfterAckBits; bit++)
                {
                    var sample = TransmitSampleCycle(bit);
                    if(sample >= end)
                    {
                        break;
                    }
                    if(sample >= start && bits[bit] != 0)
                    {
                        return (bit, sample);
                    }
                }
                return (-1, ulong.MaxValue);
            }

            private readonly int nominalBits, dataBits;
            private readonly (ulong Bit, ulong Tail) nominal, data;
            private readonly ulong? secondarySampleOffset;
        }

        private readonly struct ReplaySamplePhase
        {
            public ReplaySamplePhase(ulong sample, ulong tail, ulong quantum, ulong jumpWidth, UInt128 scale)
            {
                Sample = sample * scale;
                Tail = tail * scale;
                Quantum = quantum * scale;
                JumpWidth = Quantum * jumpWidth;
            }

            public readonly UInt128 Sample, Tail, Quantum, JumpWidth;
        }

        private readonly struct BitTiming
        {
            public BitTiming((ulong Frequency, ulong Divider) clock, ulong cyclesPerBit)
            {
                Frequency = clock.Frequency;
                Divider = clock.Divider;
                this.cyclesPerBit = cyclesPerBit;
            }

            public ulong Frequency { get; }
            public ulong Divider { get; }

            public bool MatchesRate(uint bitrate) => MatchesRate(bitrate, cyclesPerBit);

            public bool MatchesRate(uint bitrate, ulong bitCycles) => Frequency == (UInt128)bitCycles * bitrate * Divider;

            public bool ResynchronizePeerBits(ReadOnlySpan<byte> bits, ReplaySamplePhase nominal, bool tripleSampling, int hardSyncBit,
                FDWireTiming? peer, ReplaySamplePhase fast, UInt128 scale, Span<(int Bits, ulong BitDuration)> bitPeriods)
            {
                // The peer geometry and the receiver's phases share one exact time scale.
                var frequency = (UInt128)Frequency;
                UInt128 PeerBoundary(int index) => (peer?.BitStart(index) ?? (ulong)index) * frequency;
                var bitStart = UInt128.Zero;
                var previousEnd = 0ul;
                var edgeIndex = NextDominantEdge(bits, 1); // The SOF edge hard-synchronizes the receiver.
                var mayResynchronize = false;
                for(var index = 0; index < bits.Length; index++)
                {
                    // BRS samples at nominal timing and ends at data timing; the CRC delimiter does the reverse.
                    var beforeSample = peer?.IsDataPhase(index) == true ? fast : nominal;
                    var afterSample = peer?.IsDataPhase(index + 1) == true ? fast : nominal;
                    var sample = bitStart + beforeSample.Sample;
                    var bitEnd = sample + afterSample.Tail;
                    while(edgeIndex < bits.Length && PeerBoundary(edgeIndex) < sample)
                    {
                        var edge = PeerBoundary(edgeIndex);
                        var hardSync = edgeIndex == hardSyncBit && index == hardSyncBit;
                        edgeIndex = NextDominantEdge(bits, edgeIndex + 1);
                        if(!mayResynchronize)
                        {
                            continue;
                        }

                        mayResynchronize = false;
                        if(hardSync || edge >= bitStart + beforeSample.Quantum)
                        {
                            // The FD res edge hard-synchronizes even in Sync_Seg, without an SJW limit.
                            var correction = hardSync ? edge - bitStart : UInt128.Min(edge - bitStart, beforeSample.JumpWidth);
                            sample += correction;
                            bitEnd += correction;
                        }
                    }

                    if(tripleSampling)
                    {
                        var expected = bits[index];
                        var votes = MatchPeerSample(bits, sample - 2 * nominal.Quantum, expected)
                            + MatchPeerSample(bits, sample - nominal.Quantum, expected) + MatchPeerSample(bits, sample, expected);
                        if(votes < 2)
                        {
                            return false;
                        }
                    }
                    else if(sample <= PeerBoundary(index) || sample >= PeerBoundary(index + 1))
                    {
                        return false;
                    }

                    // The verified bit value, including a majority vote when enabled, qualifies the next dominant edge.
                    mayResynchronize = bits[index] != 0;
                    while(edgeIndex < bits.Length && PeerBoundary(edgeIndex) < bitEnd)
                    {
                        var edge = PeerBoundary(edgeIndex);
                        var hardSync = edgeIndex == hardSyncBit && index + 1 == hardSyncBit;
                        edgeIndex = NextDominantEdge(bits, edgeIndex + 1);
                        if(mayResynchronize)
                        {
                            // An early edge shortens Phase_Seg2 without moving the already completed sample.
                            bitEnd = hardSync ? edge : bitEnd - UInt128.Min(bitEnd - edge, afterSample.JumpWidth);
                            mayResynchronize = false;
                        }
                    }
                    // Convert the boundary rather than each duration to avoid accumulating rounding across the frame.
                    var scaledEnd = (ulong)((bitEnd * TimeInterval.TicksPerSecond + scale - 1) / scale);
                    bitPeriods[index] = (1, scaledEnd - previousEnd);
                    previousEnd = scaledEnd;
                    bitStart = bitEnd;
                }
                return true;
            }

            private int MatchPeerSample(ReadOnlySpan<byte> bits, UInt128 sample, byte expected)
            {
                var (peerIndex, phase) = UInt128.DivRem(sample, Frequency);
                if(peerIndex >= (uint)bits.Length)
                {
                    return expected == 1 ? 1 : 0; // The replay peer releases the bus after EOF.
                }
                var index = (int)peerIndex;
                var level = bits[index];
                var precedingLevel = index == 0 ? 1 : bits[index - 1];
                // A tap on a transition does not cast a vote.
                return level == expected && (phase != 0 || level == precedingLevel) ? 1 : 0;
            }

            private static int NextDominantEdge(ReadOnlySpan<byte> bits, int start)
            {
                for(var index = start; index < bits.Length; index++)
                {
                    if(bits[index - 1] != 0 && bits[index] == 0)
                    {
                        return index;
                    }
                }
                return bits.Length;
            }

            public ulong BitCycles(int bits) => (ulong)bits * cyclesPerBit;

            public TimeInterval Duration(int bits) => DurationCycles(BitCycles(bits));

            public TimeInterval DurationCycles(ulong cycles) => DurationScaledCycles(cycles, 1);

            public TimeInterval DurationScaledCycles(ulong cycles, ulong scale)
            {
                var divisor = (UInt128)Frequency * scale;
                var ticks = (UInt128)cycles * Divider * TimeInterval.TicksPerSecond;
                return TimeInterval.FromNanoseconds((ulong)((ticks + divisor - 1) / divisor));
            }

            private readonly ulong cyclesPerBit;
        }

        private enum ExternalBusState
        {
            Idle,
            Receiving,
            Transmitting,
            Finishing, // Error signaling or intermission still keeps the protocol engine active.
            PretendedNetworkingStop,
        }

        private enum TransmissionState
        {
            Ready,
            OnWire,
            Waiting,
        }

        private enum TransmitBitFault
        {
            None,
            CRCDelimiter,
            FastRecessive,
            FastDominant,
        }

        private readonly record struct ReplayReceiveError(ReceiveError Error, int DetectionBit, int ErrorFlagBit,
            int NominalBits = 0, int FastBits = 0, bool ProtocolException = false);
    }
}
