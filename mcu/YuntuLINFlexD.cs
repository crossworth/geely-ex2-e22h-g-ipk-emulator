using System;
using System.Collections.Generic;
using System.Numerics;
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.DMA;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.UART
{
    public sealed class YuntuLINFlexD : UARTBase, IUARTWithFrameInfo, IDoubleWordPeripheral, IWordPeripheral, IBytePeripheral,
        IKnownSize, IDisposable
    {
        public YuntuLINFlexD(IMachine machine, YuntuIPC clocks, int clockIndex,
                            YuntuLINFlexDPads pads, int instance,
                            YuntuDMA dma, int rxRequest, int txRequest, YuntuPowerController power = null) : base(machine)
        {
            this.machine = machine;
            this.clocks = clocks;
            this.clockIndex = clockIndex;
            this.pads = pads;
            this.instance = instance;
            this.dma = dma;
            this.power = power;
            this.rxRequest = rxRequest;
            this.txRequest = txRequest;
            receiver = new YuntuCycleTimer(machine.ClockSource, this, "receive", 1, workMode: WorkMode.OneShot);
            receiver.LimitReached += ReceiveOnWire;
            uartPinSampler = new YuntuCycleTimer(machine.ClockSource, this, "UART RX sample", 1, workMode: WorkMode.OneShot);
            uartPinSampler.LimitReached += SampleUartPin;
            transmitter = new YuntuCycleTimer(machine.ClockSource, this, "transmit", 1, workMode: WorkMode.OneShot);
            transmitter.LimitReached += TransmitOnWire;
            linTransmitSample = new YuntuCycleTimer(machine.ClockSource, this, "LIN transmit sample", 1, workMode: WorkMode.OneShot);
            linTransmitSample.LimitReached += SampleLinTransmit;
            receiveTimeout = new YuntuCycleTimer(machine.ClockSource, this, "receiveTimeout", 1,
                direction: Direction.Ascending);
            receiveTimeout.LimitReached += ReceiveTimeoutReached;
            linTimeout = new YuntuCycleTimer(machine.ClockSource, this, "linTimeout", 1,
                direction: Direction.Ascending, workMode: WorkMode.OneShot);
            linTimeout.LimitReached += LinTimeoutReached;
            stuckAtZero = new YuntuCycleTimer(machine.ClockSource, this, "stuckAtZero", 1, workMode: WorkMode.OneShot);
            stuckAtZero.LimitReached += StuckAtZeroReached;
            pads.ConnectReceiveInput(instance, ReceiveInput);
            pads.RoutingChanged += OnRoutingChanged;
            dma.RegisterRequestCompletion(rxRequest, AcknowledgeLinReceiveDMA);
            dma.RegisterRequestCompletion(txRequest, AcknowledgeLinTransmitDMA);
            clocks.Connect(clockIndex, UpdateClock, Reset);
            power?.RegisterLowPowerParticipant(CanAcknowledgeLowPower);
            Reset();
        }

        public override uint BaudRate => BaudDivisor == 0 ? 0 : (uint)(clockFrequency / FastTimerCycles(BaudDivisor));

        public override void WriteChar(byte value) => WriteChar(value, null);

        public void WriteChar(byte value, UARTFrame frame)
        {
            machine.ClockSource.ExecuteInLock(() =>
            {
                lock(innerLock)
                {
                    if(InternalLoopback || !CanStartUartReceive || BaudDivisor == 0 || !CanDetectUartStart)
                    {
                        // A bridge byte represents a start edge even while the receiver is asleep.
                        if(Sleeping && IsUart && !Initializing && EngineEnabled && !InternalLoopback && pads.IsReceiveSelected(instance))
                        {
                            SignalWakeup();
                        }
                        return;
                    }
                    // A hub can reuse or modify its frame after submission.
                    var snapshot = frame == null ? null
                        : new UARTFrame(frame.ParityBit, frame.StopBits, frame.BaudRate, frame.Noise);
                    incoming.Enqueue((value, snapshot));
                    TryStartReceive();
                }
            });
        }

        public override Bits StopBits => TransmitStopBitCount == 2 ? Bits.Two : Bits.One;

        public override Parity ParityBit => TransmitParityEnabled ? SelectedParity : Parity.None;

        public long Size => 0xA0;
        public GPIO IRQ { get; } = new GPIO();

        public void SynchronizeTimedAccesses() => YuntuCortexM.InstallTimedAccessHooks(machine, this, GetTimedAccess,
            _ => SysbusAccessWidth.Byte | SysbusAccessWidth.Word);

        private static Access GetTimedAccess(long offset) => offset switch
        {
            LineControl1 or LinInterruptEnable or LineStatus or LinErrorStatus or UARTControl or UARTStatus
                or LinTimeoutControlStatus or LinOutputCompare or FractionalBaudRate or IntegerBaudRate
                or ChecksumField or LineControl2 or BufferIdentifier or BufferDataLow or BufferDataHigh => Access.ReadAndWrite,
            LinTimeoutControl or GlobalControl or TimeoutPreset or DmaTxEnable or DmaRxEnable => Access.Write,
            IdentifierFilterMatch or TimeoutCount => Access.Read,
            _ => 0,
        };

        public void Dispose()
        {
            pads.RoutingChanged -= OnRoutingChanged;
            power?.UnregisterLowPowerParticipant(CanAcknowledgeLowPower);
        }

        private void OnRoutingChanged()
        {
            // The byte bridge needs one continuous path from start through stop. Losing
            // a route does not stop the shifter or alter the individual pad samples.
            lock(innerLock)
            {
                if(receiverWordBytes != 0) receiveRoutes &= pads.ReceiveRoutes(instance);
                if(transmitting.HasValue) transmitRoutes &= pads.TransmitRoutes(instance);
            }
        }

        public override void Reset()
        {
            machine.ClockSource.ExecuteInLock(() =>
            {
                lock(innerLock)
                {
                    Array.Clear(registers, 0, registers.Length);
                    checksumUpdates.Clear();
                    registers[0] = 0x82;
                    registers[LinTimeoutControlStatus / 4] = IdleOnTimeout;
                    registers[LinOutputCompare / 4] = 0xffff;
                    registers[LinTimeoutControl / 4] = 0xe2c;
                    registers[LineControl2 / 4] = 0x6000;
                    registers[TimeoutPreset / 4] = TimeoutMask;
                    ResetTransfers();
                }
            });
        }

        public uint ReadDoubleWord(long offset)
        {
            if((GetTimedAccess(offset) & Access.Read) != 0)
            {
                YuntuCortexM.SyncTimedAccess(machine.GetSystemBus(this));
            }
            clocks.CheckGuestBusClockAccess(this, clockIndex);
            if(offset == BufferDataHigh && IsUart)
            {
                uint value = 0;
                machine.ClockSource.ExecuteInLock(() => value = ReadReceiveData());
                return value;
            }
            if(offset == TimeoutCount || offset == ChecksumField)
            {
                uint value = 0;
                machine.ClockSource.ExecuteInLock(() =>
                {
                    lock(innerLock)
                    {
                        value = offset == TimeoutCount ? ReadTimeoutCount() : ReadChecksumField();
                    }
                });
                return value;
            }
            if(offset == LinTimeoutControlStatus)
            {
                return ReadLinTimeoutControl();
            }
            lock(innerLock)
            {
                switch(offset)
                {
                    case LineStatus:
                        var receivePinState = pads.IsReceiveHigh(instance) ? ReceivePinHigh : 0u;
                        var uartMode = IsUart;
                        var receiving = uartMode ? !Initializing && !Sleeping && UartReceiveBusy : LinReceiveBusy;
                        var activeState = uartMode
                            ? (receiving || transmitting.HasValue ? LinState.Data : LinState.Idle)
                            : ((registers[0] & LinStateCaptureEnable) != 0 ? capturedLinState ?? linState : linState);
                        var lineState = Initializing ? LinState.Initialization : Sleeping ? LinState.Sleep : activeState;
                        var linReceiveStatus = uartMode ? 0 : registers[LineStatus / 4];
                        return receivePinState | ((uint)lineState << LinStateShift) | (receiving ? ReceiveBusy : 0u)
                            | (status & (TxFlag | RxFlag | WakeupFlag)) | linReceiveStatus;
                    case LinErrorStatus:
                        return status & VisibleLinErrors;
                    case UARTControl:
                        var configuration = RxFifo
                            ? (control & ~ReceiveLengthField) | ((uint)Count << ReceiveLengthShift) : control;
                        return TxFifo
                            ? (configuration & ~TransmitLengthField) | ((uint)TxPendingBytes << TransmitLengthShift) : configuration;
                    case UARTStatus:
                        var flags = TxFifo ? (status & ~TxFlag) | (TxPendingBytes == FifoDepth ? TxFlag : 0u) : status;
                        var uartPinState = IsUart && pads.IsReceiveHigh(instance) ? ReceivePinHigh : 0u;
                        return uartPinState | (RxFifo ? (flags & ~(RxFlag | ReceiveBufferLocked))
                            | (Count == 0 ? RxFlag : 0x10u) : flags);
                    case LinTimeoutControl when !IsUart && !IsLinSlave:
                        return (registers[LinTimeoutControl / 4] & ~HeaderTimeoutMask) | 28;
                    case GlobalControl:
                        return ControlBits & ~SoftReset;
                    case FractionalBaudRate when AutoSyncResultReady:
                        return linMeasuredBitCycles & 0xf;
                    case IntegerBaudRate when AutoSyncResultReady:
                        return linMeasuredBitCycles >> 4;
                    default:
                        return registers[offset / 4];
                }
            }
        }

        public void WriteDoubleWord(long offset, uint value) => WriteRegister(offset, value, uint.MaxValue);

        private void WriteRegister(long offset, uint value, uint writeMask)
        {
            var guestCpu = (GetTimedAccess(offset) & Access.Write) != 0
                ? YuntuCortexM.SyncTimedAccess(machine.GetSystemBus(this)) : null;
            clocks.CheckGuestBusClockAccess(this, clockIndex);
            var restart = false;
            machine.ClockSource.ExecuteInLock(() =>
            {
                // A shorter preset can advance the next deadline even if the counter is already running.
                if(guestCpu != null)
                {
                    restart = offset switch
                    {
                        LineControl1 or UARTControl or TimeoutPreset or LinTimeoutControlStatus or LinOutputCompare
                            or LineControl2 or GlobalControl => true,
                        BufferDataLow => IsUart && (writeMask & byte.MaxValue) != 0 && !transmitter.Enabled,
                        DmaRxEnable or DmaTxEnable => IsUart && (value & writeMask & 1) != 0 && (registers[offset / 4] & 1) == 0
                            && (offset == DmaRxEnable ? UartReceiveDMAReady : UartTransmitDMAReady),
                        _ => false,
                    };
                }
                WriteRegisterLocked(offset, value, writeMask);
            });
            if(restart)
            {
                guestCpu.RequestTranslationBlockRestart(quiet: true);
            }
        }

        private void WriteRegisterLocked(long offset, uint value, uint writeMask)
        {
            lock(innerLock)
            {
                if(clocks.IsResetAsserted(clockIndex))
                {
                    return;
                }
                switch(offset)
                {
                    case LineControl1:
                        var wasInitializing = Initializing;
                        var wasSleeping = Sleeping;
                        var wasSlave = IsLinSlave;
                        if(!wasInitializing && (value & writeMask & 1) == 0)
                        {
                            writeMask &= ~LoopbackEnable;
                        }
                        StoreRegister(offset, value & writeMask, writeMask);
                        TryLeaveSleepOnWakeup();
                        if(!wasInitializing && Initializing)
                        {
                            ResetTransfers();
                        }
                        else
                        {
                            if(Sleeping)
                            {
                                StopDominantDetection();
                                CancelUartReceive();
                            }
                            else if(!Initializing && (wasInitializing || wasSleeping))
                            {
                                StartDominantDetection();
                            }
                            if(Sleeping && LinTransmitActive)
                            {
                                transmitter.Enabled = false;
                                EndLinTransmit();
                            }
                            if(Sleeping && (LinReceiveActive || LinSlaveHeader || linSlaveStopPending))
                            {
                                receiver.Enabled = false;
                                StopLinReceive();
                            }
                            if(!wasSleeping && Sleeping && !LinOutputCompareMode)
                            {
                                ResetLinTimeoutCounter();
                            }
                            UpdateTimeoutEnable();
                        }
                        if(TxFifo)
                        {
                            StartTransmit();
                        }
                        RefreshUartTransmitPad();
                        if(LinOutputCompareMode && wasSlave != IsLinSlave)
                        {
                            ReconfigureOutputCompare();
                        }
                        break;
                    case LineStatus:
                        status &= ~(value & (TxFlag | RxFlag | WakeupFlag));
                        registers[LineStatus / 4] &= ~(value & (ReceiveBufferNotEmpty | ReceiveMessageReady | HeaderReceived | AutoSyncComplete));
                        // The LINFlexD state interrupt has no readable status flag. Writing all ones to LINS acknowledges it.
                        if(!IsUart && (value & writeMask & LinStateMask) == LinStateMask)
                        {
                            linStateInterruptPending = false;
                        }
                        break;
                    case LinErrorStatus:
                        var clearedErrors = value & VisibleLinErrors;
                        status &= ~clearedErrors;
                        if((clearedErrors & LinBitErrorFlag) != 0)
                        {
                            capturedLinState = null;
                        }
                        break;
                    case UARTControl:
                        var previousControl = control;
                        WriteUARTControl(value, writeMask);
                        var changedControl = previousControl ^ control;
                        if((changedControl & TransmitEnable) != 0)
                        {
                            var disablingActiveTX = (control & TransmitEnable) == 0 && transmitting.HasValue && !TransmitAbortPending;
                            // DMA can clear TXEN before the last accepted FIFO words reach the wire.
                            uartTransmitDrainWords = TxFifo && disablingActiveTX ? outgoing.Count : 0;
                            if(!TxFifo && disablingActiveTX)
                            {
                                // The interrupt driver releases the buffer without ABRQ. Only the shifter drains.
                                outgoing.Clear();
                                uartBufferReleased = true;
                            }
                        }
                        if((changedControl & ReceiveEnable) != 0 && (control & ReceiveEnable) == 0 && receiverWordBytes == 0)
                        {
                            incoming.Clear();
                        }
                        if(IsUart && linDriving)
                        {
                            pads.DriveTransmit(instance, null);
                            linDriving = false;
                        }
                        if((changedControl & (MonitorIdle | ReducedOversampling | OversamplingMask)) != 0)
                        {
                            ReloadTimeout();
                        }
                        else if((changedControl & (ReceiveEnable | UartMode)) != 0)
                        {
                            UpdateTimeoutEnable();
                        }
                        if((changedControl & (DisableTimeoutOnComplete | ExpectedFramesMask)) != 0)
                        {
                            timeoutFrames = 0;
                        }
                        if(LinOutputCompareMode && (changedControl & (UartMode | ReducedOversampling | OversamplingMask)) != 0)
                        {
                            ReconfigureOutputCompare();
                        }
                        if(TxFifo)
                        {
                            StartTransmit();
                        }
                        RefreshUartTransmitPad();
                        break;
                    case UARTStatus:
                        if(!RxFifo && (value & status & ReceiveBufferLocked) != 0)
                        {
                            bufferedBytes = 0;
                        }
                        status &= ~(value & (TimeoutFlag | BufferOverrun | LinReceiveErrors | ParityErrors
                            | (IsUart ? OutputCompareFlag | WakeupFlag | StuckAtZeroFlag : 0u)
                            | (RxFifo ? 0 : ReceiveBufferLocked | RxFlag)));
                        if(!TxFifo)
                        {
                            status &= ~(value & TxFlag);
                        }
                        break;
                    case LinTimeoutControlStatus:
                        var previousTimerControl = registers[LinTimeoutControlStatus / 4];
                        var timeoutMask = writeMask & LinTimeoutConfigurationMask;
                        var requestedTimerControl = (previousTimerControl & ~timeoutMask) | (value & timeoutMask);
                        if(!Initializing && (requestedTimerControl & LinTimeoutMode) == 0)
                        {
                            timeoutMask &= ~LinTimeoutEnable;
                        }
                        StoreRegister(offset, value & timeoutMask, timeoutMask);
                        var changedTimerControl = previousTimerControl ^ registers[LinTimeoutControlStatus / 4];
                        if((changedTimerControl & LinTimeoutMode) != 0 || (LinOutputCompareMode && (changedTimerControl & LinTimeoutEnable) != 0))
                        {
                            ReconfigureOutputCompare();
                        }
                        break;
                    case LinOutputCompare:
                        if(LinOutputCompareMode)
                        {
                            StoreRegister(offset, value & 0xffff, writeMask & 0xffff);
                            ReconfigureOutputCompare(linTimeoutActive ? linTimeout.CyclePhase : 0);
                        }
                        break;
                    case LinTimeoutControl:
                        var durationsMask = writeMask & (ResponseTimeoutMask | (IsLinSlave ? HeaderTimeoutMask : 0u));
                        StoreRegister(offset, value & durationsMask, durationsMask);
                        break;
                    case FractionalBaudRate:
                    case IntegerBaudRate:
                        if(!Initializing)
                        {
                            return;
                        }
                        var previousDivisor = BaudDivisor;
                        var divisorMask = offset == FractionalBaudRate ? 0xfu : 0xfffffu;
                        StoreRegister(offset, value & divisorMask, writeMask & divisorMask);
                        if(BaudDivisor != previousDivisor)
                        {
                            ReloadTimeout();
                            if(LinOutputCompareMode)
                            {
                                ReconfigureOutputCompare();
                            }
                        }
                        break;
                    case ChecksumField:
                        if((registers[0] & SoftwareChecksum) != 0 && (writeMask & byte.MaxValue) != 0)
                        {
                            ScheduleChecksumUpdate((byte)value, ChecksumWriteBusEdges);
                        }
                        break;
                    case LineControl2:
                        if(!IsUart)
                        {
                            WriteLinControl2(value, writeMask);
                            break;
                        }
                        var uartLineControlMask = writeMask & ~(AbortRequest | DataRequest | (Sleeping ? WakeupRequest : 0u));
                        StoreRegister(offset, value & uartLineControlMask, uartLineControlMask);
                        if((value & writeMask & AbortRequest) != 0)
                        {
                            RequestTransmitAbort();
                        }
                        break;
                    case BufferIdentifier:
                        var identifierMask = (registers[0] & MasterMode) != 0 ? IdentifierConfigurationMask : IdentifierConfigurationMask & ~IdentifierMask;
                        StoreRegister(offset, value & writeMask & identifierMask, writeMask & identifierMask);
                        break;
                    case IdentifierFilterMatch:
                        break;
                    case IdentifierFilterEnable:
                    case IdentifierFilterMode:
                    case >= IdentifierFilterControl and <= LastIdentifierFilterControl:
                        if(Initializing)
                        {
                            var filterMask = offset == IdentifierFilterEnable ? 0xffffu
                                : offset == IdentifierFilterMode ? 0xffu : IdentifierConfigurationMask;
                            StoreRegister(offset, value & writeMask & filterMask, writeMask & filterMask);
                        }
                        break;
                    case BufferDataLow:
                        if(IsUart)
                        {
                            WriteTransmitData(value, writeMask);
                        }
                        else
                        {
                            StoreRegister(offset, value, writeMask);
                        }
                        break;
                    case BufferDataHigh:
                        if(!IsUart)
                        {
                            StoreRegister(offset, value, writeMask);
                        }
                        break;
                    case GlobalControl:
                        if(Initializing)
                        {
                            StoreRegister(offset, value & GlobalControlMask, writeMask & GlobalControlMask);
                            if((value & writeMask & SoftReset) != 0)
                            {
                                ResetTransfers(softwareReset: true);
                            }
                            else if(LinOutputCompareMode && !linTimeoutActive)
                            {
                                StartNextOutputCompare();
                            }
                        }
                        break;
                    case TimeoutPreset:
                        if((writeMask & TimeoutMask) != 0)
                        {
                            StoreRegister(offset, value & TimeoutMask, writeMask & TimeoutMask);
                            ReloadTimeout();
                            if(IsUart && registers[TimeoutPreset / 4] == 0)
                            {
                                status |= TimeoutFlag;
                            }
                        }
                        break;
                    case TimeoutCount:
                        break;
                    case DmaTxEnable:
                    case DmaRxEnable:
                        StoreRegister(offset, value & 0xffff, writeMask & 0xffff);
                        if(offset == DmaTxEnable && !LinDMAChannelEnabled(DmaTxEnable, linDmaTransmitChannel))
                        {
                            linDmaTransmitChannel = 0;
                        }
                        if((writeMask & 1) != 0 && !IsUart && !IsLinSlave && !LinDMAChannelEnabled(offset, MasterDMAChannel))
                        {
                            linMasterDMAReceivePending = false;
                        }
                        break;
                    default:
                        StoreRegister(offset, value, writeMask);
                        break;
                }
                UpdateSignals();
            }
        }

        public byte ReadByte(long offset) => (byte)(ReadDoubleWord(offset & ~3L) >> (int)(8 * (offset & 3)));
        public ushort ReadWord(long offset) => (ushort)(ReadDoubleWord(offset & ~3L) >> (int)(8 * (offset & 3)));
        public void WriteByte(long offset, byte value) => WritePartialRegister(offset, value, 0xFF);
        public void WriteWord(long offset, ushort value) => WritePartialRegister(offset, value, 0xFFFF);

        protected override void CharWritten() => UpdateSignals();

        protected override void QueueEmptied() => UpdateSignals();

        private void TryStartReceive(ulong initialOffset = 0)
        {
            if(UartReceiveBusy || incoming.Count < WordBytes || !CanStartUartReceive)
            {
                return;
            }
            var bitCycles = BaudDivisor;
            if(bitCycles == 0)
            {
                return;
            }
            receiverWordBytes = WordBytes;
            receiveRoutes = pads.ReceiveRoutes(instance);
            RestartIdleMonitor();
            var startCycles = UsesFramedUartSampler(incoming.Peek().Frame) ? UartSampleOffset(bitCycles, UartSampleCount - 1) : 0;
            uartFramedStartPending = startCycles != 0;
            var cycles = uartFramedStartPending ? startCycles : UartFrameBitCount * bitCycles;
            StartOnFastBus(receiver, cycles, initialOffset);
        }

        private void RestartIdleMonitor()
        {
            if((control & MonitorIdle) != 0)
            {
                UpdateTimeoutEnable();
                RestartReceiveTimeout();
            }
        }

        private void ReceiveOnWire()
        {
            lock(innerLock)
            {
                if(receiver.StartedThisTick)
                {
                    return;
                }
                if(linSlaveStopPending)
                {
                    linSlaveStopPending = false;
                    if(LinDiscardPending)
                    {
                        StopLinReceive();
                        UpdateSignals();
                        return;
                    }
                    FinishSlaveHeaderTimeout(receiver.CycleOffset);
                    if(LinTransmitActive)
                    {
                        if(TransmitAbortPending)
                        {
                            EndLinTransmit();
                        }
                        else
                        {
                            StartSlaveResponseData(receiver.CycleOffset);
                        }
                        UpdateSignals();
                    }
                    return;
                }
                if(linRxBit >= 0)
                {
                    SampleLinReceive();
                    return;
                }
                if(linSyncEdges != 0)
                {
                    FinishAutoSync();
                    return;
                }
                if(LinSlaveHeader)
                {
                    if(linState == LinState.Break)
                    {
                        EnterLinState(LinState.Delimiter);
                        StartLinTimeout(registers[LinTimeoutControl / 4] & HeaderTimeoutMask, header: true, initialOffset: receiver.CycleOffset);
                    }
                    else
                    {
                        EnterLinState(LinState.Sync);
                    }
                    return;
                }
                if(!IsUart || !UartDeliveryPending)
                {
                    return;
                }
                // Another timer can gate the bus after this expiry was queued, before we sample or dequeue.
                if(clockFrequency == 0)
                {
                    pendingReceiveOffset = receiver.CycleOffset;
                    return;
                }
                if(sampledUartFrame is { } frameOnPin)
                {
                    sampledUartFrame = null;
                    if(Operational && UartReceiveConnected)
                    {
                        if(frameOnPin.Noisy) status |= NoiseFlag;
                        ReceiveSampledUartWord(frameOnPin.Word, WordBytes);
                        UpdateSignals();
                    }
                    FinishUartReceive();
                    return;
                }
                var validatingStart = uartFramedStartPending;
                if(validatingStart && TryFinishFramedUartStart())
                {
                    return;
                }
                var wordBytes = receiverWordBytes;
                receiverWordBytes = 0;
                var (low, frame) = incoming.Dequeue();
                var data = (uint)low;
                if(wordBytes == 2)
                {
                    data |= (uint)incoming.Dequeue().Value << 8;
                }
                if(!validatingStart && Operational && (InternalLoopback || receiveRoutes != 0))
                {
                    if(UsesFramedUartSampler(frame))
                    {
                        ReceiveFramedUartWord(data, wordBytes, frame);
                    }
                    else if(CheckStopBitsAndNoise(frame))
                    {
                        ReceiveUartWord(data, wordBytes, frame?.ParityBit ?? UARTFrame.ParityBitValue.Unsupported);
                    }
                    UpdateSignals();
                }
                FinishUartReceive();
            }
        }

        private void FinishUartReceive(ulong? initialOffset = null)
        {
            if((control & ReceiveEnable) == 0)
            {
                incoming.Clear();
            }
            TryStartReceive();
            if((control & MonitorIdle) != 0 && !UartReceiveBusy)
            {
                UpdateTimeoutEnable(initialOffset ?? receiver.CycleOffset);
            }
        }

        private void StartUartPinReceive()
        {
            var oversampling = UartOversampling;
            var bitCycles = BaudDivisor;
            if(bitCycles == 0 || !CanDetectUartStart
                || (oversampling < 8 && (UartSamplePoint < (oversampling == 6 ? 3u : 2u) || UartSamplePoint >= oversampling)))
            {
                return;
            }
            uartPinBit = 0;
            uartPinBitCycles = bitCycles;
            uartPinWord = uartPinSample = uartPinHighSamples = 0;
            uartPinNoisy = false;
            RestartIdleMonitor();
            StartOnFastBus(uartPinSampler, UartSampleOffset(uartPinBitCycles, 0));
        }

        private void CancelUartPinReceive()
        {
            if(uartPinBit >= 0)
            {
                uartPinBit = -1;
                pendingSampleOffset = null;
                uartPinSampler.Enabled = false;
            }
        }

        private void CancelUartReceive()
        {
            CancelUartPinReceive();
            if(UartDeliveryPending)
            {
                receiver.Enabled = false;
            }
            sampledUartFrame = null;
            receiverWordBytes = 0;
            pendingReceiveOffset = null;
            uartFramedStartPending = false;
            incoming.Clear();
        }

        private uint UartSampleOffset(uint bitCycles, uint index)
        {
            var oversampling = UartOversampling;
            var point = oversampling >= 8 ? oversampling / 2 - 1 + index : UartSamplePoint;
            return point * bitCycles / oversampling;
        }

        private void SampleUartPin()
        {
            lock(innerLock)
            {
                if(uartPinSampler.StartedThisTick || uartPinBit < 0) return;
                if(clockFrequency == 0)
                {
                    pendingSampleOffset = uartPinSampler.CycleOffset;
                    return;
                }
                SampleUartBit();
            }
        }

        private void SampleUartBit()
        {
            if(!Operational || !UartReceiveConnected)
            {
                CancelUartPinReceive();
                FinishUartReceive(uartPinSampler.CycleOffset);
                return;
            }

            var samples = UartSampleCount;
            var offset = UartSampleOffset(uartPinBitCycles, uartPinSample++);
            if(pads.IsReceiveHigh(instance))
            {
                uartPinHighSamples++;
            }
            if(uartPinSample < samples)
            {
                StartOnFastBus(uartPinSampler, UartSampleOffset(uartPinBitCycles, uartPinSample) - offset);
                return;
            }

            var high = uartPinHighSamples * 2 > samples;
            if(uartPinBit == 0 && high)
            {
                CancelUartPinReceive();
                FinishUartReceive(uartPinSampler.CycleOffset);
                return;
            }
            uartPinNoisy |= uartPinHighSamples != 0 && uartPinHighSamples != samples;
            if(high)
            {
                uartPinWord |= 1u << uartPinBit;
            }
            uartPinBit++;
            uartPinSample = uartPinHighSamples = 0;
            var untilEndOfBit = uartPinBitCycles - offset;
            if(uartPinBit == UartFrameBitCount)
            {
                // A faster peer may start another word after the final stop vote but
                // before this word becomes visible in the FIFO.
                sampledUartFrame = (uartPinWord, uartPinNoisy);
                uartPinBit = -1;
                StartOnFastBus(receiver, untilEndOfBit, uartPinSampler.CycleOffset);
                return;
            }
            StartOnFastBus(uartPinSampler, untilEndOfBit + UartSampleOffset(uartPinBitCycles, 0));
        }

        private bool UsesFramedUartSampler(UARTFrame frame)
            => frame != null && frame.BaudRate > 0 && !InternalLoopback && frame.BaudRate != BaudRate;

        private bool TryFinishFramedUartStart()
        {
            uartFramedStartPending = false;
            if(!Operational || receiveRoutes == 0)
            {
                return false;
            }

            var entries = incoming.GetEnumerator();
            entries.MoveNext();
            var (low, frame) = entries.Current;
            var data = (uint)low;
            if(receiverWordBytes == 2)
            {
                entries.MoveNext();
                data |= (uint)entries.Current.Value << 8;
            }

            var bitCycles = BaudDivisor;
            var sourceRate = (ulong)frame.BaudRate * fastBusDivider;
            var samples = UartSampleCount;
            if(CountFramedUartHighSamples(FramedUartWire(data, frame), sourceRate, bitCycles, 0, samples) * 2 > samples)
            {
                return false;
            }

            // Rearm the same timer from the last start tap to retain the expiry's clock carry.
            StartOnFastBus(receiver, UartFrameBitCount * bitCycles - UartSampleOffset(bitCycles, samples - 1));
            return true;
        }

        private uint FramedUartWire(uint data, UARTFrame frame)
        {
            // Frame metadata has no sender word length. Use the receiver's payload width,
            // the supplied wire parity bit, then the stop followed by recessive idle.
            var sourceStop = 1 + ReceiveDataBits;
            var wire = (data << 1) & ((1u << sourceStop) - 1);
            if(frame.ParityBit is UARTFrame.ParityBitValue.Zero or UARTFrame.ParityBitValue.One)
            {
                if(frame.ParityBit == UARTFrame.ParityBitValue.One)
                {
                    wire |= 1u << sourceStop;
                }
                sourceStop++;
            }
            // Bits.None denotes an invalid, dominant stop bit in injected frames.
            var idleStart = sourceStop + (frame.StopBits == Bits.None ? 1 : 0);
            return wire | (uint.MaxValue << idleStart);
        }

        private void ReceiveFramedUartWord(uint data, int wordBytes, UARTFrame frame)
        {
            var wire = FramedUartWire(data, frame);
            var bitCycles = BaudDivisor;
            var samples = UartSampleCount;
            var sourceRate = (ulong)frame.BaudRate * fastBusDivider;
            var received = 0u;
            var noisy = frame.Noise && samples > 1;
            var frameBits = UartFrameBitCount;
            for(var bit = 0u; bit < frameBits; bit++)
            {
                var highSamples = CountFramedUartHighSamples(wire, sourceRate, bitCycles, bit, samples);
                if(highSamples * 2 > samples)
                {
                    if(bit == 0)
                    {
                        return;
                    }
                    received |= 1u << (int)bit;
                }
                noisy |= highSamples != 0 && highSamples != samples;
            }
            if(noisy)
            {
                status |= NoiseFlag;
            }
            ReceiveSampledUartWord(received, wordBytes, frame.ParityBit != UARTFrame.ParityBitValue.Unsupported);
        }

        private uint CountFramedUartHighSamples(uint wire, ulong sourceRate, uint bitCycles, uint bit, uint samples)
        {
            var highSamples = 0u;
            for(var sample = 0u; sample < samples; sample++)
            {
                var cycle = (ulong)bit * bitCycles + UartSampleOffset(bitCycles, sample);
                var sourceBit = (ulong)((UInt128)cycle * sourceRate / clockFrequency);
                if(sourceBit >= 32 || (wire & (1u << (int)sourceBit)) != 0)
                {
                    highSamples++;
                }
            }
            return highSamples;
        }

        private void ReceiveSampledUartWord(uint word, int wordBytes, bool parityKnown = true)
        {
            var stops = word >> (int)UartStopStart;
            var goodHalfBits = 0u;
            while((stops & 1) != 0)
            {
                goodHalfBits += 2;
                stops >>= 1;
            }
            if(CheckStopBits(goodHalfBits))
            {
                var parity = (word & (1u << (ReceiveDataBits + 1))) != 0
                    ? UARTFrame.ParityBitValue.One : UARTFrame.ParityBitValue.Zero;
                var data = (word >> 1) & ((1u << ReceiveDataBits) - 1);
                ReceiveUartWord(data, wordBytes, parityKnown ? parity : UARTFrame.ParityBitValue.Unsupported);
            }
        }

        private void ReceiveUartWord(uint wireData, int wordBytes, UARTFrame.ParityBitValue parity)
        {
            var dataBits = ReceiveDataBits;
            var parityError = ReceiveParityEnabled && parity != UARTFrame.ParityBitValue.Unsupported
                && parity != UARTFrame.CalculateParityBit(wireData & ((1u << dataBits) - 1), SelectedParity);
            var data = TransformData(wireData, dataBits, ReceiveMsbFirst, ReceiveInversion);
            if(RxFifo)
            {
                ReceiveInFifo(data, wordBytes, parityError);
            }
            else
            {
                ResetTimeoutOnReceive(ReceiveInBuffer(data, wordBytes, parityError));
            }
        }

        private void ReceiveInFifo(uint data, int wordBytes, bool parityError)
        {
            ResetTimeoutOnReceive(false);
            if(Count + wordBytes > FifoDepth)
            {
                status |= BufferOverrun;
                return;
            }
            MarkParityError(parityError, Count);
            // RXEN gates start detection. A word already shifting still reaches the FIFO.
            base.WriteChar((byte)data);
            if(wordBytes == 2)
            {
                base.WriteChar((byte)(data >> 8));
            }
        }

        private bool CheckStopBitsAndNoise(UARTFrame frame)
        {
            if(frame == null)
            {
                return true;
            }
            if(frame.Noise && ((control & ReducedOversampling) == 0 || (control & OversamplingMask) == (8u << 24)))
            {
                status |= NoiseFlag;
            }
            var goodHalfBits = frame.StopBits switch
            {
                Bits.Half => 1u,
                Bits.One => 2u,
                Bits.OneAndAHalf => 3u,
                Bits.Two => 4u,
                _ => 0u
            };
            return CheckStopBits(goodHalfBits);
        }

        private bool CheckStopBits(uint goodHalfBits)
        {
            var expectedHalfBits = 2 * ReceiveStopBitCount;
            if(goodHalfBits < expectedHalfBits)
            {
                status |= FrameErrorFlag;
            }
            // A fault in the final configured stop bit still completes reception.
            return goodHalfBits + 2 >= expectedHalfBits;
        }

        private void MarkParityError(bool parityError, int offset)
        {
            if(parityError)
            {
                status |= 1u << (ParityErrorOffset + offset);
            }
        }

        private void ResetTimeoutOnReceive(bool receiveComplete)
        {
            if((control & DisableTimeoutOnComplete) == 0)
            {
                return;
            }
            var expectedFrames = (control & ExpectedFramesMask) >> 20;
            if(receiveComplete || (expectedFrames != 0 && ++timeoutFrames == expectedFrames))
            {
                timeoutFrames = 0;
                RestartReceiveTimeout(receiver.CycleOffset);
            }
        }

        private void RestartReceiveTimeout(ulong initialOffset = 0)
        {
            receiveTimeoutRestartedAt = machine.ClockSource.CurrentValue.Ticks;
            receiveTimeout.ResetValue();
            receiveTimeout.RestartPhase();
            // DTU counts from the stop-bit edge. In idle monitor mode FinishUartReceive applies this phase on resume.
            if(initialOffset != 0 && receiveTimeout.Enabled)
            {
                receiveTimeout.ResumeWithOffset(initialOffset);
            }
            SampleTimeoutCounter();
        }

        private void ReceiveTimeoutReached()
        {
            lock(innerLock)
            {
                if(receiveTimeoutRestartedAt == machine.ClockSource.CurrentValue.Ticks)
                {
                    return;
                }
                status |= TimeoutFlag;
                UpdateSignals();
            }
        }

        private void ReloadTimeout()
        {
            receiveTimeoutRestartedAt = machine.ClockSource.CurrentValue.Ticks;
            // Count bus cycles so the fractional baud divisor and the remaining phase survive clock gating.
            var cycles = FastTimerCycles((ulong)registers[TimeoutPreset / 4] * BaudDivisor);
            receiveTimeout.Limit = Math.Max(1ul, cycles);
            receiveTimeout.RestartPhase();
            UpdateTimeoutEnable();
            SampleTimeoutCounter();
        }

        private void UpdateTimeoutEnable(ulong initialOffset = 0)
        {
            var preset = registers[TimeoutPreset / 4];
            var enabled = ReceiverEnabled && BaudDivisor != 0 && preset != 0
                && ((control & MonitorIdle) == 0 || !UartReceiveBusy);
            if(receiveTimeout.Enabled != enabled)
            {
                if(enabled && initialOffset != 0)
                {
                    receiveTimeout.ResumeWithOffset(initialOffset);
                }
                else
                {
                    receiveTimeout.Enabled = enabled;
                }
                SampleTimeoutCounter();
            }
            if(ReceiverEnabled && preset == 0)
            {
                status |= TimeoutFlag;
            }
        }

        private uint ReadTimeoutCount()
        {
            if(!IsUart)
            {
                return 0;
            }
            var edge = RegisterBusEdge - TimeoutReadbackBusCycles;
            DiscardOldTimeoutSamples(edge);
            if(timeoutSamples.Count == 0 || timeoutSamples[0].BusEdge > edge)
            {
                return 0;
            }
            var sample = timeoutSamples[0];
            if(sample.Divisor == 0)
            {
                return 0;
            }
            var cycles = (BigInteger)sample.Value;
            if(sample.Enabled)
            {
                // Fast and Slow Bus share a source numerator. Each Slow Bus edge is
                // SlowDivider source cycles, including when the source is a PLL ratio.
                var (position, denominator) = sample.BusPosition;
                var edgeDenominator = denominator * TimeInterval.TicksPerSecond;
                var elapsed = edge * edgeDenominator - position;
                cycles += (elapsed * sample.SlowDivider + sample.Phase * denominator) / edgeDenominator;
            }
            return (uint)(cycles % sample.Limit / sample.Divisor);
        }

        private void SampleTimeoutCounter()
        {
            if(!IsUart)
            {
                return;
            }
            var position = ReadRegisterBusPosition(machine.ClockSource.CurrentValue.Ticks);
            var floor = BigInteger.DivRem(position.Numerator, position.Denominator * TimeInterval.TicksPerSecond, out var remainder);
            var edge = remainder.IsZero ? floor : floor + 1;
            DiscardOldTimeoutSamples(floor - TimeoutReadbackBusCycles);
            // The ME0 DFP UARTCTO note gives a 4–6 register-bus-cycle delay. Use six Slow Bus edges.
            // Keep one preceding sample and at most one per newer edge. Steady counting needs no events.
            if(timeoutSamples.Count != 0 && timeoutSamples[timeoutSamples.Count - 1].BusEdge == edge)
            {
                timeoutSamples.RemoveAt(timeoutSamples.Count - 1);
            }
            timeoutSamples.Add(new TimeoutCounterSample(edge, position, registerBusDivider, receiveTimeout.Value,
                receiveTimeout.CyclePhase, receiveTimeout.Limit, FastTimerCycles(BaudDivisor), receiveTimeout.Enabled));
        }

        private void DiscardOldTimeoutSamples(BigInteger edge)
        {
            while(timeoutSamples.Count > 1 && timeoutSamples[1].BusEdge <= edge)
            {
                timeoutSamples.RemoveAt(0);
            }
        }

        private void AdvanceRegisterBusClock()
        {
            var now = machine.ClockSource.CurrentValue.Ticks;
            var (numerator, denominator) = ReadRegisterBusPosition(now);
            var divisor = BigInteger.GreatestCommonDivisor(numerator, denominator);
            registerBusPosition = (numerator / divisor, denominator / divisor);
            registerBusTick = now;
        }

        // Absolute active Slow Bus cycles in units of 1 / TicksPerSecond. Only
        // commit the position on clock changes, so polling cannot accumulate error.
        private (BigInteger Numerator, BigInteger Denominator) ReadRegisterBusPosition(ulong now)
        {
            var elapsed = now - registerBusTick;
            if(elapsed == 0 || registerBusFrequency == 0)
            {
                return registerBusPosition;
            }
            var (numerator, denominator) = registerBusPosition;
            return (numerator * registerBusDivider + (BigInteger)elapsed * registerBusFrequency * denominator,
                denominator * registerBusDivider);
        }

        private BigInteger RegisterBusEdge
        {
            get
            {
                var (numerator, denominator) = ReadRegisterBusPosition(machine.ClockSource.CurrentValue.Ticks);
                return numerator / (denominator * TimeInterval.TicksPerSecond);
            }
        }

        private uint ReadChecksumField()
        {
            if(checksumUpdates.Count != 0)
            {
                ApplyChecksumUpdates(RegisterBusEdge);
            }
            return registers[ChecksumField / 4];
        }

        private void ScheduleChecksumUpdate(byte value, int busEdges)
        {
            var currentEdge = RegisterBusEdge;
            ApplyChecksumUpdates(currentEdge);
            var due = currentEdge + busEdges;
            var index = checksumUpdates.Count;
            while(index > 0 && checksumUpdates[index - 1].Edge > due)
            {
                index--;
            }
            // At most one publication survives per future bus edge.
            if(index > 0 && checksumUpdates[index - 1].Edge == due)
            {
                checksumUpdates[index - 1] = (due, value);
            }
            else
            {
                checksumUpdates.Insert(index, (due, value));
            }
        }

        private void ApplyChecksumUpdates(BigInteger edge)
        {
            while(checksumUpdates.Count != 0 && checksumUpdates[0].Edge <= edge)
            {
                registers[ChecksumField / 4] = checksumUpdates[0].Value;
                checksumUpdates.RemoveAt(0);
            }
        }

        private uint ReadReceiveData()
        {
            lock(innerLock)
            {
                if(!RxFifo)
                {
                    return receiveBuffer;
                }
                if(power != null && Count >= WordBytes && dma.IsServicingRequest(rxRequest))
                {
                    uartDmaReceiveNeedsInit = true;
                }
                TryGetCharacter(out var low);
                if(WordBytes == 1)
                {
                    return low;
                }
                TryGetCharacter(out var high);
                return low | ((uint)high << 8);
            }
        }

        private bool ReceiveInBuffer(uint data, int wordBytes, bool parityError)
        {
            var bufferFull = (status & ReceiveBufferLocked) != 0;
            var discard = bufferFull && (registers[0] & LockReceiveBuffer) != 0;
            if(bufferFull)
            {
                status |= BufferOverrun;
            }
            if(!discard)
            {
                var shift = 8 * bufferedBytes;
                var wordMask = wordBytes == 1 ? 0xffu : 0xffffu;
                MarkParityError(parityError, bufferedBytes);
                receiveBuffer = (receiveBuffer & ~(wordMask << shift)) | (data << shift);
            }
            // RBLM protects the unread buffer while reception of the configured group still completes.
            bufferedBytes += wordBytes;
            if(bufferedBytes >= RxLength)
            {
                bufferedBytes = 0;
                status |= RxFlag | ReceiveBufferLocked;
                return true;
            }
            return false;
        }

        private void WriteTransmitData(uint value, uint writeMask)
        {
            if(SoftwareResetActive)
            {
                return;
            }
            if(TxFifo)
            {
                if(writeMask == (WordBytes == 1 ? 0xffu : 0xffffu) && TxPendingBytes < FifoDepth)
                {
                    outgoing.Enqueue((ushort)value);
                    StartTransmit();
                }
                return;
            }

            StoreRegister(0x38, value, writeMask);
            var length = (int)((control >> TransmitLengthShift) & 3) + 1;
            if((writeMask & 0xff) == 0 || !CanStartTransmit || length % WordBytes != 0 || TransmitAbortPending
                || (transmitting.HasValue && !uartBufferReleased))
            {
                return;
            }
            uartBufferReleased = false;
            var contents = registers[0x38 / 4];
            var wordMask = WordBytes == 1 ? 0xffu : 0xffffu;
            for(var offset = 0; offset < length; offset += WordBytes)
            {
                outgoing.Enqueue((ushort)((contents >> (offset * 8)) & wordMask));
            }
            StartTransmit();
        }

        private void StartTransmit()
        {
            if(transmitting.HasValue || outgoing.Count == 0)
            {
                return;
            }
            if(!CanStartTransmit)
            {
                if(uartTransmitDrainWords == 0 || !Operational || BaudDivisor == 0)
                {
                    return;
                }
                uartTransmitDrainWords--;
            }
            ShiftNextWord();
        }

        private void ShiftNextWord()
        {
            var wireWord = TransformData(outgoing.Dequeue(), DataBits, TransmitMsbFirst, TransmitInversion);
            transmitting = (ushort)wireWord;
            transmitRoutes = pads.TransmitRoutes(instance);
            transmitBitCycles = BaudDivisor;
            var parity = TransmitParityEnabled ? UARTFrame.CalculateParityBit(wireWord, SelectedParity) : UARTFrame.ParityBitValue.None;
            var parityOffset = 1 + DataBits;
            var stopOffset = parityOffset + (TransmitParityEnabled ? 1 : 0);
            uartTransmitBits = (wireWord << 1) | (((1u << (int)TransmitStopBitCount) - 1) << stopOffset);
            if(parity == UARTFrame.ParityBitValue.One)
            {
                uartTransmitBits |= 1u << parityOffset;
            }
            ArmNextUartRun();
            if(InternalLoopback && ReceiverEnabled && CanDetectUartStart)
            {
                var frame = new UARTFrame(parity, StopBits, BaudRate, false);
                incoming.Enqueue(((byte)wireWord, frame));
                if(WordBytes == 2)
                {
                    incoming.Enqueue(((byte)(wireWord >> 8), null));
                }
                TryStartReceive(transmitter.CycleOffset);
            }
            // A pad observer can reset the UART before returning.
            RefreshUartTransmitPad();
        }

        private void ArmNextUartRun()
        {
            uartTransmitHigh = (uartTransmitBits & 1) != 0;
            // The final stop bit is high, so the packed word is empty after the last run is armed.
            var length = BitOperations.TrailingZeroCount(uartTransmitHigh ? ~uartTransmitBits : uartTransmitBits);
            uartTransmitBits >>= length;
            StartOnFastBus(transmitter, (ulong)length * transmitBitCycles);
        }

        private void RefreshUartTransmitPad()
        {
            var drive = IsUart && !Initializing && !SoftwareResetActive
                && (transmitting.HasValue || (!Sleeping && (control & TransmitEnable) != 0));
            if(drive || uartDriving)
            {
                uartDriving = drive;
                pads.DriveTransmit(instance, drive ? uartTransmitHigh : null);
            }
        }

        private void RequestTransmitAbort()
        {
            if(!IsTransmitting || TransmitAbortPending)
            {
                return;
            }
            uartTransmitDrainWords = 0;
            registers[LineControl2 / 4] |= AbortRequest;
            if(linSlaveStopPending)
            {
                return;
            }
            StopAtTransmitBitBoundary();
        }

        private void StopAtTransmitBitBoundary()
        {
            // The frame ends on a bit boundary, so its remaining cycles give the current bit's phase.
            var bitCycles = FastTimerCycles(transmitBitCycles);
            var cyclesToBoundary = transmitter.Value % bitCycles;
            transmitter.Limit = cyclesToBoundary == 0 ? bitCycles : cyclesToBoundary;
        }

        private void WriteLinControl2(uint value, uint writeMask)
        {
            var requests = value & writeMask;
            var writable = writeMask & ~(HeaderRequest | AbortRequest | DataRequest | DiscardRequest | WakeupRequest);
            StoreRegister(LineControl2, value & writable, writable);
            if(SoftwareResetActive)
            {
                return;
            }
            if((requests & WakeupRequest) != 0 && CanStartIdleLinTransmit)
            {
                registers[LineControl2 / 4] |= WakeupRequest;
                transmitBitCycles = BaudDivisor;
                linDriving = true;
                StartLinSymbol(LinState.Data, registers[BufferDataLow / 4] & 0xff);
                return;
            }
            if(IsLinSlave)
            {
                if((requests & DataRequest) != 0 && CanStartSlaveResponse)
                {
                    StartSlaveResponse();
                    return;
                }
                if((requests & DiscardRequest) != 0 && !Initializing && !Sleeping && LinReceiveActive
                    && (registers[LineStatus / 4] & HeaderReceived) != 0 && registers[IdentifierFilterMatch / 4] == 0)
                {
                    registers[LineControl2 / 4] |= DiscardRequest;
                    if(!linSlaveStopPending)
                    {
                        receiver.Enabled = false;
                        StopLinReceive();
                    }
                    return;
                }
            }
            else if(linState == LinState.Idle)
            {
                StoreRegister(LineControl2, requests & DiscardRequest, writeMask & DiscardRequest);
                if((requests & HeaderRequest) != 0 && CanStartIdleLinTransmit)
                {
                    StartLinHeader();
                    return;
                }
            }
            else if((requests & DiscardRequest) != 0 && !Initializing && !Sleeping && LinReceiveActive)
            {
                receiver.Enabled = false;
                linMasterDMAReceivePending = false;
                StopLinReceive();
                return;
            }
            if((requests & AbortRequest) != 0)
            {
                RequestTransmitAbort();
            }
        }

        private void StartSlaveResponse()
        {
            registers[LineControl2 / 4] |= DataRequest;
            linTransmitHadBitError = false;
            linIdentifier = registers[BufferIdentifier / 4];
            linPayload = LinDataBuffer;
            linBytesRemaining = LinDataLength;
            linChecksum = (linIdentifier & ClassicChecksum) != 0 ? 0 : linSlavePid;
            linDriving = true;
            if(linSlaveStopPending)
            {
                // HRF is visible at the PID stop sample. Keep TX recessive through its remaining half-bit.
                pads.DriveTransmit(instance, true);
            }
            else
            {
                StartSlaveResponseData();
            }
        }

        private void StartSlaveResponseData(ulong initialOffset = 0)
        {
            if(registers[IdentifierFilterMatch / 4] == 0)
            {
                ReloadBypassedResponseTimeout();
            }
            if(LinTransmitActive)
            {
                StartLinData(initialOffset);
            }
        }

        private void StartLinHeader()
        {
            registers[LineControl2 / 4] |= HeaderRequest;
            linTransmitHadBitError = false;
            linRxDiscard = false;
            transmitBitCycles = BaudDivisor;
            linIdentifier = registers[BufferIdentifier / 4];
            linPayload = LinDataBuffer;
            linChecksumMode = registers[0] & (SoftwareChecksum | DisableChecksumField);
            linDelimiterBits = (registers[LineControl2 / 4] & TwoBitDelimiter) != 0 ? 2u : TransmitStopBitCount;
            var breakLength = (registers[0] >> MasterBreakLengthShift) & 0xfu;
            EnterLinState(LinState.Break);
            linDriving = true;
            var breakBits = breakLength switch { 14 => 36u, 15 => 50u, _ => 10 + breakLength };
            DriveLinTransmit(false, breakBits);
        }

        private void AdvanceLinTransmit()
        {
            if(TransmitAbortPending || linAbortOnBitError)
            {
                EndLinTransmit();
                UpdateSignals();
                return;
            }
            switch(linState)
            {
                case LinState.Break:
                    EnterLinState(LinState.Delimiter);
                    DriveLinTransmit(true, linDelimiterBits);
                    break;
                case LinState.Delimiter:
                    StartLinSymbol(LinState.Sync, 0x55);
                    break;
                case LinState.Sync:
                case LinState.Identifier:
                case LinState.Data:
                case LinState.Checksum:
                    if(++linBit < 10)
                    {
                        var stopBit = linBit == 9;
                        var high = stopBit || ((linSymbol >> (linBit - 1)) & 1) != 0;
                        DriveLinTransmit(high, stopBit ? TransmitStopBitCount : 1u);
                    }
                    else
                    {
                        AdvanceLinSymbol();
                    }
                    break;
            }
        }

        private void AdvanceLinSymbol()
        {
            switch(linState)
            {
                case LinState.Sync:
                    StartLinSymbol(LinState.Identifier, ProtectLinIdentifier(linIdentifier & IdentifierMask));
                    break;
                case LinState.Identifier:
                    registers[LineControl2 / 4] &= ~HeaderRequest;
                    if(InternalLoopback)
                    {
                        StoreRegister(BufferIdentifier, linSymbol & IdentifierMask, IdentifierMask);
                    }
                    linChecksum = (linIdentifier & ClassicChecksum) != 0 ? 0 : linSymbol;
                    linBytesRemaining = LinDataLength;
                    if((linIdentifier & TransmitDirection) != 0)
                    {
                        registers[LineControl2 / 4] |= DataRequest;
                        StartLinData();
                    }
                    else
                    {
                        if(LinDiscardPending)
                        {
                            EndLinTransmit();
                            UpdateSignals();
                            break;
                        }
                        EnterLinState(LinState.HeaderComplete);
                        StartLinTimeout(LinResponseBitBudget, header: false, initialOffset: transmitter.CycleOffset);
                    }
                    break;
                case LinState.Data:
                    if((registers[LineControl2 / 4] & WakeupRequest) != 0)
                    {
                        EndLinTransmit();
                        UpdateSignals();
                        break;
                    }
                    if(InternalLoopback)
                    {
                        StoreLinReceivedByte(LinDataLength - linBytesRemaining - 1, linSymbol);
                    }
                    if(linBytesRemaining != 0)
                    {
                        StartLinData();
                        break;
                    }
                    var hardwareChecksum = (linChecksumMode & SoftwareChecksum) == 0;
                    var checksum = hardwareChecksum ? ScheduleHardwareLinChecksum() : (byte)0;
                    if((linChecksumMode & DisableChecksumField) == 0)
                    {
                        StartLinSymbol(LinState.Checksum, hardwareChecksum ? checksum : ReadChecksumField());
                        break;
                    }
                    CompleteLinData();
                    break;
                case LinState.Checksum:
                    CompleteLinData();
                    break;
            }
        }

        private void StartLinData(ulong initialOffset = 0)
        {
            var data = TransformData((uint)linPayload, 8, TransmitMsbFirst, TransmitInversion);
            linPayload >>= 8;
            linBytesRemaining--;
            AddLinChecksum(data);
            StartLinSymbol(LinState.Data, data, initialOffset);
        }

        private void AddLinChecksum(uint data)
        {
            linChecksum += data;
            if(linChecksum > 0xff)
            {
                linChecksum -= 0xff;
            }
        }

        private byte ScheduleHardwareLinChecksum()
        {
            var checksum = (byte)(0xffu - linChecksum);
            ScheduleChecksumUpdate(checksum, ChecksumReadbackBusEdges);
            return checksum;
        }

        private static uint ProtectLinIdentifier(uint id)
        {
            // LIN P0 is even parity over ID0/1/2/4 and P1 is odd parity over ID1/3/4/5.
            var p0 = (id ^ (id >> 1) ^ (id >> 2) ^ (id >> 4)) & 1;
            var p1 = (~((id >> 1) ^ (id >> 3) ^ (id >> 4) ^ (id >> 5))) & 1;
            return id | (p0 << 6) | (p1 << 7);
        }

        private void CompleteLinData()
        {
            if(!linTransmitHadBitError)
            {
                if(linDmaTransmitChannel == 0)
                {
                    status |= TxFlag;
                }
                if(InternalLoopback)
                {
                    ReportLinReceiveCompletion();
                }
            }
            EndLinTransmit();
            UpdateSignals();
        }

        private void StartLinSymbol(LinState state, uint symbol, ulong initialOffset = 0)
        {
            EnterLinState(state);
            linSymbol = symbol;
            linBit = 0;
            DriveLinTransmit(false, initialOffset: initialOffset);
        }

        private void DriveLinTransmit(bool high, uint bits = 1, ulong initialOffset = 0)
        {
            linTransmitHigh = high;
            StartOnFastBus(transmitter, (ulong)bits * transmitBitCycles, initialOffset);
            if(!InternalLoopback && (registers[LineControl2 / 4] & WakeupRequest) == 0)
            {
                linSamplesRemaining = bits;
                StartOnFastBus(linTransmitSample, transmitBitCycles / 2, transmitter.CycleOffset);
            }
            pads.DriveTransmit(instance, high);
        }

        private void SampleLinTransmit()
        {
            lock(innerLock)
            {
                if(linSamplesRemaining == 0 || linTransmitSample.StartedThisTick)
                {
                    return;
                }
                linSamplesRemaining--;
                if(pads.TryReadDrivenReceive(instance, out var echo) && echo != linTransmitHigh)
                {
                    if((registers[0] & LinStateCaptureEnable) != 0 && (status & LinBitErrorFlag) == 0)
                    {
                        capturedLinState = linState;
                    }
                    status |= LinBitErrorFlag;
                    linTransmitHadBitError = true;
                    if((registers[LineControl2 / 4] & IdleOnBitError) != 0)
                    {
                        linAbortOnBitError = true;
                        linSamplesRemaining = 0;
                        StopAtTransmitBitBoundary();
                    }
                    UpdateSignals();
                }
                if(linSamplesRemaining != 0 && !linTransmitSample.StartedThisTick)
                {
                    StartOnFastBus(linTransmitSample, transmitBitCycles);
                }
            }
        }

        private void EndLinTransmit()
        {
            StopFrameTimeout();
            linSamplesRemaining = 0;
            linTransmitSample.Enabled = false;
            linAbortOnBitError = false;
            linDmaTransmitChannel = 0;
            EnterLinState(LinState.Idle);
            linSlaveStopPending = false;
            registers[LineControl2 / 4] &= ~(HeaderRequest | DataRequest | AbortRequest | DiscardRequest | WakeupRequest);
            registers[LineStatus / 4] &= ~HeaderReceived;
            if(linDriving)
            {
                pads.DriveTransmit(instance, true);
            }
        }

        private uint TransformData(uint data, int bits, uint msbFirst, uint inversion)
        {
            var mask = (1u << bits) - 1;
            data &= mask;
            if((ControlBits & msbFirst) != 0)
            {
                // The UART connector packs bytes in wire order starting at bit zero.
                var reversed = 0u;
                for(var i = 0; i < bits; i++)
                {
                    reversed = (reversed << 1) | (data & 1);
                    data >>= 1;
                }
                data = reversed;
            }
            return (ControlBits & inversion) != 0 ? data ^ mask : data;
        }

        private void TransmitOnWire()
        {
            lock(innerLock)
            {
                if(transmitter.StartedThisTick)
                {
                    return;
                }
                if(LinTransmitActive)
                {
                    AdvanceLinTransmit();
                    return;
                }
                if(transmitting is not { } word)
                {
                    return;
                }
                if(clockFrequency == 0)
                {
                    pendingTransmitOffset = transmitter.CycleOffset;
                    return;
                }
                if(!TransmitAbortPending && uartTransmitBits != 0)
                {
                    ArmNextUartRun();
                    RefreshUartTransmitPad();
                    return;
                }
                transmitting = null;
                var bufferReleased = uartBufferReleased;
                uartBufferReleased = false;
                if(TransmitAbortPending)
                {
                    registers[LineControl2 / 4] &= ~AbortRequest;
                    uartTransmitBits = 0;
                    uartTransmitHigh = true;
                    if(InternalLoopback && receiverWordBytes != 0)
                    {
                        CancelUartReceive();
                        UpdateTimeoutEnable();
                    }
                    if(!TxFifo)
                    {
                        outgoing.Clear();
                    }
                    // A rising edge can synchronously reset and rearm the UART.
                    RefreshUartTransmitPad();
                    if(TxFifo)
                    {
                        StartTransmit();
                    }
                    UpdateSignals();
                    return;
                }
                var transmitToBridge = transmitRoutes != 0;
                var isHalfWord = WordBytes == 2;
                if(TxFifo)
                {
                    StartTransmit();
                }
                else if(outgoing.Count != 0)
                {
                    ShiftNextWord();
                }
                else if(!bufferReleased)
                {
                    status |= TxFlag;
                }
                RefreshUartTransmitPad();
                UpdateSignals();
                // Bridge callbacks can reset the peripheral. Retire this word before notifying them.
                if(transmitToBridge)
                {
                    TransmitCharacter((byte)word);
                    if(isHalfWord)
                    {
                        TransmitCharacter((byte)(word >> 8));
                    }
                }
            }
        }

        private ulong FastTimerCycles(ulong cycles) => cycles * fastBusDivider;

        private void StartOnFastBus(YuntuCycleTimer timer, ulong busCycles, ulong initialOffset = 0)
        {
            var cycles = FastTimerCycles(busCycles);
            if(initialOffset == 0)
            {
                timer.StartOneShot(cycles);
            }
            else
            {
                timer.StartOneShot(cycles, initialOffset);
            }
        }

        private void ResetTransfers(bool softwareReset = false)
        {
            var releasingLowPower = uartDmaReceiveNeedsInit;
            uartDmaReceiveNeedsInit = false;
            receiver.Reset();
            uartPinSampler.Reset();
            transmitter.Reset();
            receiveTimeoutRestartedAt = machine.ClockSource.CurrentValue.Ticks;
            receiveTimeout.Reset();
            timeoutSamples.Clear();
            stuckAtZero.Reset();
            dominantBitCycles = 0;
            if(!LinOutputCompareMode || softwareReset)
            {
                ResetLinTimeoutCounter();
            }
            timeoutFrames = 0;
            incoming.Clear();
            outgoing.Clear();
            uartTransmitDrainWords = 0;
            uartBufferReleased = false;
            receiverWordBytes = 0;
            pendingReceiveOffset = null;
            pendingSampleOffset = null;
            sampledUartFrame = null;
            uartFramedStartPending = false;
            uartPinBit = -1;
            transmitting = null;
            pendingTransmitOffset = null;
            uartTransmitBits = 0;
            uartTransmitHigh = true;
            EndLinTransmit();
            RefreshUartTransmitPad();
            StopLinReceive();
            registers[LineStatus / 4] = 0;
            linDmaReceiveMatch = 0;
            linMasterDMAReceivePending = false;
            bufferedBytes = 0;
            receiveBuffer = 0;
            status = LinOutputCompareMode && !softwareReset ? status & OutputCompareFlag : 0;
            linStateInterruptPending = false;
            capturedLinState = null;
            base.Reset();
            ReloadTimeout();
            UpdateClock();
            if(releasingLowPower)
            {
                power?.RecheckLowPower();
            }
        }

        // After UART RX DMA, the ME0 can withhold the PCU acknowledgement until LINCR1.INIT.
        private bool CanAcknowledgeLowPower() => !uartDmaReceiveNeedsInit;

        private void UpdateClock()
        {
            machine.ClockSource.ExecuteInLock(() =>
            {
                lock(innerLock)
                {
                    var (newBaudFrequency, newBaudDivider) = clocks.FastBusClock(clockIndex);
                    var (newBusFrequency, newBusDivider) = clocks.SlowBusClock(clockIndex);
                    var baudDividerChanged = newBaudFrequency != 0 && fastBusDivider != newBaudDivider;
                    var timeoutClockChanged = clockFrequency != newBaudFrequency || baudDividerChanged
                        || registerBusFrequency != newBusFrequency || registerBusDivider != newBusDivider;
                    if(timeoutClockChanged)
                    {
                        AdvanceRegisterBusClock();
                        registerBusFrequency = newBusFrequency;
                        registerBusDivider = newBusDivider;
                        clockFrequency = newBaudFrequency;
                    }
                    var wokeFromSleep = TryLeaveSleepOnWakeup();
                    if(clockFrequency != 0 && (receiver.Frequency != clockFrequency || baudDividerChanged))
                    {
                        var previousDivider = fastBusDivider;
                        fastBusDivider = newBaudDivider;
                        pendingReceiveOffset = pendingReceiveOffset * fastBusDivider / previousDivider;
                        pendingSampleOffset = pendingSampleOffset * fastBusDivider / previousDivider;
                        pendingTransmitOffset = pendingTransmitOffset * fastBusDivider / previousDivider;
                        linTimeoutElapsedPhase = FastTimerCycles(linTimeoutElapsedPhase / previousDivider);
                        UpdateFastTimerRate(receiver, previousDivider);
                        UpdateFastTimerRate(uartPinSampler, previousDivider);
                        UpdateFastTimerRate(transmitter, previousDivider);
                        UpdateFastTimerRate(linTransmitSample, previousDivider);
                        UpdateFastTimerRate(receiveTimeout, previousDivider, ascending: true);
                        UpdateFastTimerRate(linTimeout, previousDivider, ascending: true);
                        UpdateFastTimerRate(stuckAtZero, previousDivider);
                    }
                    if(clockFrequency != 0 && pendingReceiveOffset is ulong receiveOffset)
                    {
                        pendingReceiveOffset = null;
                        receiver.ResumeDeferredExpiry(receiveOffset, ReceiveOnWire);
                    }
                    else
                    {
                        receiver.Enabled = clockFrequency != 0 && (UartDeliveryPending || linRxBit >= 0 || LinSlaveHeaderTiming
                            || linSlaveStopPending || linSyncEdges != 0);
                    }
                    if(clockFrequency != 0 && pendingSampleOffset is ulong sampleOffset)
                    {
                        pendingSampleOffset = null;
                        uartPinSampler.ResumeDeferredExpiry(sampleOffset, SampleUartPin);
                    }
                    else
                    {
                        uartPinSampler.Enabled = clockFrequency != 0 && uartPinBit >= 0;
                    }
                    if(clockFrequency != 0 && pendingTransmitOffset is ulong transmitOffset)
                    {
                        pendingTransmitOffset = null;
                        transmitter.ResumeDeferredExpiry(transmitOffset, TransmitOnWire);
                    }
                    else
                    {
                        transmitter.Enabled = clockFrequency != 0 && IsTransmitting && !linSlaveStopPending;
                    }
                    linTransmitSample.Enabled = clockFrequency != 0 && linSamplesRemaining != 0;
                    linTimeout.Enabled = clockFrequency != 0 && linTimeoutActive;
                    stuckAtZero.Enabled = clockFrequency != 0 && dominantBitCycles != 0;
                    if(timeoutClockChanged && !Initializing && !Sleeping)
                    {
                        StartDominantDetection();
                    }
                    if(LinOutputCompareMode && !linTimeoutActive)
                    {
                        StartNextOutputCompare();
                    }
                    TryStartReceive();
                    StartTransmit();
                    if(wokeFromSleep && IsUart)
                    {
                        RefreshUartTransmitPad();
                    }
                    UpdateTimeoutEnable();
                    if(timeoutClockChanged)
                    {
                        SampleTimeoutCounter();
                    }
                    UpdateSignals();
                }
            });
        }

        private void UpdateFastTimerRate(YuntuCycleTimer timer, uint previousDivider, bool ascending = false)
        {
            if(previousDivider != 1 || fastBusDivider != 1)
            {
                // Keep the whole bus cycles across a rate change. A pure IPC gate
                // never takes this path and retains the sub-cycle phase as well.
                var limit = (timer.Limit + previousDivider - 1) / previousDivider;
                var value = (timer.Value + (ascending ? 0u : previousDivider - 1)) / previousDivider;
                var elapsed = ascending ? value : limit - value;
                timer.SetNextInterval(FastTimerCycles(limit), FastTimerCycles(elapsed));
                timer.RestartPhase();
            }
            if(timer.Frequency != clockFrequency)
            {
                timer.SetFrequency(clockFrequency);
            }
        }

        private void EnterLinState(LinState state)
        {
            if(linState == state)
            {
                return;
            }
            linState = state;
            if((registers[LinInterruptEnable / 4] & LinStateInterruptEnable) != 0
                && state is LinState.Delimiter or LinState.Sync or LinState.Identifier or LinState.Checksum)
            {
                linStateInterruptPending = true;
                UpdateSignals();
            }
        }

        private void UpdateSignals()
        {
            var interruptEnable = registers[LinInterruptEnable / 4];
            var sources = TimeoutFlag | BufferOverrun | FrameErrorFlag | (RxFifo ? 0 : RxFlag) | (TxFifo ? 0 : TxFlag);
            var linSources = TxFlag | RxFlag | FrameErrorFlag | ChecksumErrorFlag | BufferOverrun | LinBitErrorFlag;
            var sharedInterrupt = EngineEnabled && (status & interruptEnable & (OutputCompareFlag | WakeupFlag | StuckAtZeroFlag)) != 0;
            var linInterrupt = !IsUart && EngineEnabled && ((status & interruptEnable & linSources) != 0
                || (registers[LineStatus / 4] & interruptEnable & HeaderReceived) != 0
                || (linStateInterruptPending && (interruptEnable & LinStateInterruptEnable) != 0)
                || ((status & LinHeaderErrors) != 0 && (interruptEnable & HeaderErrorEnable) != 0));
            IRQ.Set(sharedInterrupt || linInterrupt || (Operational && (status & interruptEnable & sources) != 0));
            if(!IsUart)
            {
                dma.SetRequest(rxRequest, LinReceiveDMARequested);
                dma.SetRequest(txRequest, LinTransmitDMARequested);
                return;
            }
            // UART mode exposes one DMA handshake in each direction (channel 0 in DMARXE/DMATXE).
            var rxLevel = (registers[DmaRxEnable / 4] & 1) != 0 && UartReceiveDMAReady;
            var txLevel = (registers[DmaTxEnable / 4] & 1) != 0 && UartTransmitDMAReady;
            dma.SetRequests(rxRequest, rxLevel, txRequest, txLevel);
        }

        private void AcknowledgeLinReceiveDMA()
        {
            lock(innerLock)
            {
                if(LinReceiveDMARequested)
                {
                    linMasterDMAReceivePending = false;
                    status &= ~RxFlag;
                    UpdateSignals();
                }
            }
        }

        private void AcknowledgeLinTransmitDMA()
        {
            lock(innerLock)
            {
                if(!LinTransmitDMARequested)
                {
                    return;
                }
                if(IsLinSlave)
                {
                    linDmaTransmitChannel = LinTransmitDMAChannel;
                    StartSlaveResponse();
                }
                else
                {
                    var publishesResponse = (registers[BufferIdentifier / 4] & TransmitDirection) != 0;
                    linDmaTransmitChannel = publishesResponse ? MasterDMAChannel : 0;
                    linMasterDMAReceivePending = !publishesResponse && !LinDiscardPending;
                    StartLinHeader();
                }
                UpdateSignals();
            }
        }

        private bool LinDMAChannelEnabled(long enableRegister, uint match)
            => match != 0 && (registers[enableRegister / 4] & (1u << ((int)match - 1))) != 0;

        private void ReceiveInput(bool high, bool edge)
        {
            machine.ClockSource.ExecuteInLock(() =>
            {
                lock(innerLock)
                {
                    if(InternalLoopback)
                    {
                        return;
                    }
                    if(high && dominantBitCycles != 0)
                    {
                        StopDominantDetection();
                    }
                    if(Initializing || !EngineEnabled || clocks.IsResetAsserted(clockIndex))
                    {
                        return;
                    }
                    if(!high && !Sleeping)
                    {
                        StartDominantDetection();
                    }
                    if(!edge)
                    {
                        return;
                    }
                    if(IsUart)
                    {
                        if(!high)
                        {
                            if(Sleeping)
                            {
                                SignalWakeup();
                            }
                            else if(ReceiverEnabled && receiverWordBytes == 0 && uartPinBit < 0)
                            {
                                StartUartPinReceive();
                            }
                        }
                        return;
                    }
                    if(!Sleeping && IsLinSlave && linState <= LinState.Identifier)
                    {
                        ReceiveSlaveHeaderEdge(high);
                        return;
                    }
                    if(high)
                    {
                        return;
                    }
                    if(!Sleeping && LinReceiveActive)
                    {
                        var publisher = IsLinSlave && linState == LinState.HeaderComplete
                            && (registers[BufferIdentifier / 4] & TransmitDirection) != 0;
                        if(!LinDiscardPending && !publisher)
                        {
                            if(linSlaveStopPending)
                            {
                                FinishSlaveHeaderTimeout();
                            }
                            linSlaveStopPending = false;
                            if(LinReceiveActive)
                            {
                                StartLinReceiveSymbol();
                            }
                        }
                        return;
                    }
                    if(!Sleeping && ((registers[0] & MasterMode) == 0 || linState != LinState.Idle))
                    {
                        return;
                    }
                    SignalWakeup();
                }
            });
        }

        private void SignalWakeup()
        {
            status |= WakeupFlag;
            if(TryLeaveSleepOnWakeup())
            {
                if(IsUart)
                {
                    UpdateTimeoutEnable();
                    StartTransmit();
                    RefreshUartTransmitPad();
                }
                StartDominantDetection();
            }
            UpdateSignals();
        }

        private bool TryLeaveSleepOnWakeup()
        {
            if(Initializing || !Sleeping || !EngineEnabled
                || (registers[0] & AutomaticWakeup) == 0 || (status & WakeupFlag) == 0)
            {
                return false;
            }
            registers[0] &= ~SleepRequest;
            return true;
        }

        private void StartDominantDetection()
        {
            if(InternalLoopback || dominantBitCycles != 0 || !EngineEnabled || pads.IsReceiveHigh(instance))
            {
                return;
            }
            dominantBitCycles = LinReceiveActive ? transmitBitCycles : BaudDivisor;
            if(dominantBitCycles != 0)
            {
                StartOnFastBus(stuckAtZero, StuckAtZeroInitialBits * dominantBitCycles);
            }
        }

        private void StopDominantDetection()
        {
            stuckAtZero.Enabled = false;
            dominantBitCycles = 0;
        }

        private void StuckAtZeroReached()
        {
            lock(innerLock)
            {
                if(stuckAtZero.StartedThisTick)
                {
                    return;
                }
                if(dominantBitCycles == 0 || pads.IsReceiveHigh(instance))
                {
                    StopDominantDetection();
                    return;
                }
                status |= StuckAtZeroFlag;
                StartOnFastBus(stuckAtZero, StuckAtZeroRepeatBits * dominantBitCycles);
                UpdateSignals();
            }
        }

        private void ReceiveSlaveHeaderEdge(bool high)
        {
            switch(linState)
            {
                case LinState.Idle:
                    if(!high && BaudDivisor != 0)
                    {
                        StartSlaveBreak();
                    }
                    break;
                case LinState.Break:
                    if(high)
                    {
                        receiver.Enabled = false;
                        StopLinReceive();
                    }
                    break;
                case LinState.Delimiter:
                    if(high)
                    {
                        linDelimiterHigh = true;
                        StartOnFastBus(receiver, AutoSyncEnabled ? transmitBitCycles * AutoSyncMinimumRatio / AutoSyncRatioBase : transmitBitCycles);
                    }
                    else if(linDelimiterHigh)
                    {
                        status |= DelimiterErrorFlag;
                        StartSlaveBreak();
                        UpdateSignals();
                    }
                    break;
                case LinState.Sync when AutoSyncEnabled:
                    if(!high)
                    {
                        MeasureAutoSyncEdge();
                    }
                    break;
                case LinState.Sync:
                case LinState.Identifier:
                    if(!high)
                    {
                        StartLinReceiveSymbol();
                    }
                    break;
            }
        }

        private void StartSlaveBreak()
        {
            StopFrameTimeout();
            EnterLinState(LinState.Break);
            linDelimiterHigh = false;
            transmitBitCycles = BaudDivisor;
            var breakLength = (registers[0] & ShortSlaveBreak) != 0 ? 10u : 11u;
            StartOnFastBus(receiver, breakLength * transmitBitCycles);
        }

        private void MeasureAutoSyncEdge()
        {
            if(linSyncEdges == 0)
            {
                registers[LineStatus / 4] &= ~AutoSyncComplete;
                linSyncEdges = 1;
                linSyncLastEdge = 0;
                var budget = (ulong)transmitBitCycles * 8 * AutoSyncMaximumRatio / AutoSyncRatioBase;
                // Allow the last edge to arrive on the latest accepted cycle.
                StartOnFastBus(receiver, budget + 1);
                return;
            }
            if(linSyncEdges == 5)
            {
                return;
            }
            var cycles = (receiver.Limit - receiver.Value) / fastBusDivider;
            if((cycles - linSyncLastEdge) * 8 < transmitBitCycles * 13)
            {
                FailAutoSync(SyncErrorFlag);
                return;
            }
            linSyncLastEdge = cycles;
            if(++linSyncEdges != 5)
            {
                return;
            }
            if(cycles * AutoSyncRatioBase < (ulong)transmitBitCycles * 8 * AutoSyncMinimumRatio)
            {
                FailAutoSync(SyncErrorFlag);
                return;
            }
            // The five falling edges of 0x55 span eight baud periods including the start bit.
            var measured = (uint)((cycles + 4) / 8);
            if(measured < 16 || measured > 0xffffff)
            {
                FailAutoSync(SyncErrorFlag);
                return;
            }
            linMeasuredBitCycles = measured;
            transmitBitCycles = linMeasuredBitCycles;
            registers[LineStatus / 4] |= AutoSyncComplete;
            StartOnFastBus(receiver, 3 * transmitBitCycles / 2);
        }

        private void FinishAutoSync()
        {
            if(linSyncEdges != 5)
            {
                FailAutoSync(SyncErrorFlag);
                return;
            }
            if(!pads.IsReceiveHigh(instance))
            {
                FailAutoSync(FrameErrorFlag);
                return;
            }
            linSyncEdges = 0;
            EnterLinState(LinState.Identifier);
        }

        private void FailAutoSync(uint error)
        {
            status |= error;
            registers[LineStatus / 4] &= ~AutoSyncComplete;
            receiver.Enabled = false;
            StopLinReceive();
            UpdateSignals();
        }

        private void StartLinReceiveSymbol()
        {
            if(linRxBit < 0)
            {
                linRxBit = 0;
                linRxSymbol = linRxSample = linRxHighSamples = 0;
                StartOnFastBus(receiver, LinReceiveSampleOffset(0));
            }
        }

        private uint LinReceiveSampleOffset(uint sample) => (7 + sample) * transmitBitCycles / 16;

        private void SampleLinReceive()
        {
            var offset = LinReceiveSampleOffset(linRxSample++);
            if(pads.IsReceiveHigh(instance))
            {
                linRxHighSamples++;
            }
            if(linRxSample < 3)
            {
                StartOnFastBus(receiver, LinReceiveSampleOffset(linRxSample) - offset);
                return;
            }
            var high = linRxHighSamples >= 2;
            if(linRxHighSamples is 1 or 2 && (linRxBit != 0 || !high))
            {
                status |= NoiseFlag;
            }
            linRxSample = linRxHighSamples = 0;
            switch(linRxBit)
            {
                case 0:
                    if(high)
                    {
                        linRxBit = -1;
                        return;
                    }
                    if(linState == LinState.HeaderComplete)
                    {
                        EnterLinState(LinState.Data);
                        linRxDiscard = false;
                    }
                    break;
                case 9:
                    linRxBit = -1;
                    if(high)
                    {
                        ReceiveLinSymbol();
                    }
                    else
                    {
                        status |= FrameErrorFlag;
                        StopLinReceive();
                        if(IsLinSlave)
                        {
                            StartSlaveBreak();
                        }
                    }
                    UpdateSignals();
                    return;
                default:
                    if(high)
                    {
                        linRxSymbol |= 1u << (linRxBit - 1);
                    }
                    break;
            }
            linRxBit++;
            StartOnFastBus(receiver, transmitBitCycles - offset + LinReceiveSampleOffset(0));
        }

        private void ReceiveLinSymbol()
        {
            if(LinSlaveHeader)
            {
                ReceiveSlaveHeaderSymbol();
                return;
            }
            if(linState == LinState.Checksum)
            {
                if((linChecksumMode & SoftwareChecksum) == 0)
                {
                    var checksum = ScheduleHardwareLinChecksum();
                    if(linRxSymbol != checksum)
                    {
                        status |= ChecksumErrorFlag;
                        StopLinReceive();
                        return;
                    }
                }
                CompleteLinReceive();
                return;
            }
            var firstByte = LinDataLength == linBytesRemaining;
            var bypass = firstByte && IsLinSlave && registers[IdentifierFilterMatch / 4] == 0;
            if(bypass)
            {
                linIdentifier = registers[BufferIdentifier / 4];
                linBytesRemaining = LinDataLength;
                linChecksum = (linIdentifier & ClassicChecksum) != 0 ? 0 : linSlavePid;
            }
            StoreLinReceivedByte(LinDataLength - linBytesRemaining, linRxSymbol);
            AddLinChecksum(linRxSymbol);
            if(bypass)
            {
                ReloadBypassedResponseTimeout();
                if(linState == LinState.Idle)
                {
                    return;
                }
            }
            if(--linBytesRemaining == 0)
            {
                if((linChecksumMode & DisableChecksumField) == 0)
                {
                    EnterLinState(LinState.Checksum);
                }
                else
                {
                    if((linChecksumMode & SoftwareChecksum) == 0)
                    {
                        ScheduleHardwareLinChecksum();
                    }
                    CompleteLinReceive();
                }
            }
        }

        private void StoreLinReceivedByte(uint index, uint data)
        {
            if((registers[LineStatus / 4] & ReceiveMessageReady) != 0)
            {
                status |= BufferOverrun;
                if(index == 0)
                {
                    linRxDiscard = (registers[0] & LockReceiveBuffer) != 0;
                }
            }
            if(!linRxDiscard)
            {
                var offset = BufferDataLow + (int)(index >> 2) * 4;
                var shift = (int)(index & 3) * 8;
                var payload = TransformData(data, 8, ReceiveMsbFirst, ReceiveInversion);
                StoreRegister(offset, payload << shift, 0xffu << shift);
                StoreRegister(LineStatus, (index << ReceiveCountShift) | ReceiveBufferNotEmpty, ReceiveCountMask | ReceiveBufferNotEmpty);
            }
        }

        private void ReceiveSlaveHeaderSymbol()
        {
            if(linState == LinState.Sync)
            {
                if(linRxSymbol == 0x55)
                {
                    EnterLinState(LinState.Identifier);
                }
                else
                {
                    status |= SyncErrorFlag;
                    StopLinReceive();
                }
                return;
            }
            var id = linRxSymbol & IdentifierMask;
            if(linRxSymbol != ProtectLinIdentifier(id))
            {
                status |= IdentifierParityErrorFlag;
                if((registers[LineControl2 / 4] & IdleOnParityError) != 0)
                {
                    StopLinReceive();
                    return;
                }
            }
            StoreRegister(BufferIdentifier, id, IdentifierMask);
            var match = FindIdentifierFilter(id);
            registers[IdentifierFilterMatch / 4] = (uint)match;
            if(match == 0 && (registers[0] & FilterBypass) == 0)
            {
                StopLinReceive();
                return;
            }
            if(match != 0)
            {
                var configuration = registers[IdentifierFilterControl / 4 + match - 1];
                StoreRegister(BufferIdentifier, configuration & ~IdentifierMask, IdentifierConfigurationMask & ~IdentifierMask);
            }
            linIdentifier = registers[BufferIdentifier / 4];
            linSlavePid = linRxSymbol;
            linChecksumMode = registers[0] & (SoftwareChecksum | DisableChecksumField);
            linChecksum = (linIdentifier & ClassicChecksum) != 0 ? 0 : linRxSymbol;
            linBytesRemaining = LinDataLength;
            EnterLinState(LinState.HeaderComplete);
            if(match == 0 || (linIdentifier & TransmitDirection) != 0)
            {
                registers[LineStatus / 4] |= HeaderReceived;
            }
            linSlaveStopPending = true;
            StartOnFastBus(receiver, transmitBitCycles - LinReceiveSampleOffset(2));
        }

        private int FindIdentifierFilter(uint id)
        {
            var enabled = registers[IdentifierFilterEnable / 4];
            var modes = registers[IdentifierFilterMode / 4];
            for(var index = 0; index < IdentifierFilterCount; index++)
            {
                var maskedPair = (modes & (1u << (index / 2))) != 0;
                if((enabled & (1u << index)) == 0 || (maskedPair && (index & 1) != 0))
                {
                    continue;
                }
                var filter = IdentifierFilterControl / 4 + index;
                var mask = maskedPair ? registers[filter + 1] & IdentifierMask : IdentifierMask;
                if(((id ^ registers[filter]) & mask) == 0)
                {
                    return index + 1;
                }
            }
            return 0;
        }

        private void CompleteLinReceive()
        {
            ReportLinReceiveCompletion();
            StopLinReceive();
        }

        private void ReportLinReceiveCompletion()
        {
            if(!linRxDiscard)
            {
                registers[LineStatus / 4] |= ReceiveMessageReady;
                status |= RxFlag;
                linDmaReceiveMatch = LinTransmitActive ? 0 : registers[IdentifierFilterMatch / 4];
            }
        }

        private void StopLinReceive()
        {
            StopFrameTimeout();
            EnterLinState(LinState.Idle);
            linRxBit = -1;
            linRxDiscard = false;
            linDelimiterHigh = false;
            linSlaveStopPending = false;
            linSyncEdges = 0;
            registers[LineStatus / 4] &= ~HeaderReceived;
            registers[LineControl2 / 4] &= ~DiscardRequest;
        }

        private void StartLinTimeout(uint bits, bool header, ulong initialOffset = 0)
        {
            if(LinOutputCompareMode)
            {
                return;
            }
            linTimeoutCount = header ? (byte)0 : LinTimeoutCounter;
            linTimeoutBitCycles = transmitBitCycles;
            linTimeoutElapsedPhase = 0;
            linTimeoutTarget = (byte)(linTimeoutCount + bits);
            var shift = header ? 0 : 8;
            StoreRegister(LinOutputCompare, (uint)linTimeoutTarget << shift, 0xffu << shift);
            linTimeoutActive = true;
            if(bits == 0)
            {
                CompleteLinTimeout();
            }
            else
            {
                StartOnFastBus(linTimeout, (ulong)bits * linTimeoutBitCycles, initialOffset);
            }
        }

        private void FinishSlaveHeaderTimeout(ulong initialOffset = 0)
        {
            StopFrameTimeout();
            StartLinTimeout(registers[IdentifierFilterMatch / 4] == 0 ? SoftwareResponseWindow : LinResponseBitBudget,
                header: false, initialOffset: initialOffset);
        }

        private void ReloadBypassedResponseTimeout()
        {
            if(LinOutputCompareMode || !linTimeoutActive)
            {
                return;
            }
            var elapsedCycles = LinTimeoutCycles;
            var bitCycles = FastTimerCycles(linTimeoutBitCycles);
            var newBudgetCycles = LinResponseBitBudget * bitCycles;
            if(elapsedCycles >= newBudgetCycles)
            {
                linTimeoutTarget = LinTimeoutCounter;
                linTimeout.Enabled = false;
                CompleteLinTimeout();
                return;
            }
            linTimeoutTarget = (byte)(linTimeoutCount + LinResponseBitBudget);
            StoreRegister(LinOutputCompare, (uint)linTimeoutTarget << 8, 0xff00);
            linTimeoutCount = LinTimeoutCounter;
            linTimeoutElapsedPhase = elapsedCycles % bitCycles;
            linTimeout.StartOneShot(newBudgetCycles - elapsedCycles, linTimeout.CyclePhase);
        }

        private uint ReadLinTimeoutControl()
        {
            var result = 0u;
            machine.ClockSource.ExecuteInLock(() =>
            {
                lock(innerLock)
                {
                    var control = registers[LinTimeoutControlStatus / 4];
                    if(!LinOutputCompareMode && !Initializing)
                    {
                        control = (control & ~LinTimeoutEnable) | (linTimeoutActive ? LinTimeoutEnable : 0u);
                    }
                    result = control | LinTimeoutCounter;
                }
            });
            return result;
        }

        private void StopFrameTimeout()
        {
            if(!LinOutputCompareMode)
            {
                PauseLinCounter();
            }
        }

        private void PauseLinCounter()
        {
            if(linTimeoutActive)
            {
                var cycles = LinTimeoutCycles + linTimeoutElapsedPhase;
                linTimeoutCount = LinTimeoutCounter;
                linTimeoutElapsedPhase = cycles % FastTimerCycles(linTimeoutBitCycles);
                linTimeoutActive = false;
                linTimeout.Enabled = false;
            }
        }

        private void ReconfigureOutputCompare(ulong initialPhase = 0)
        {
            if(!LinOutputCompareMode && (IsUart || Initializing || Sleeping))
            {
                ResetLinTimeoutCounter();
                return;
            }
            PauseLinCounter();
            if(LinOutputCompareMode)
            {
                StartNextOutputCompare(initialPhase);
            }
        }

        private void ResetLinTimeoutCounter()
        {
            linTimeout.Enabled = false;
            linTimeout.ResetValue();
            linTimeout.RestartPhase();
            linTimeoutActive = false;
            linTimeoutCount = 0;
            linTimeoutElapsedPhase = 0;
        }

        private void StartNextOutputCompare(ulong initialPhase = 0)
        {
            var bitCycles = BaudDivisor;
            if(!EngineEnabled || bitCycles == 0
                || (registers[LinTimeoutControlStatus / 4] & LinTimeoutEnable) == 0)
            {
                return;
            }
            if(linTimeoutBitCycles != bitCycles)
            {
                linTimeoutElapsedPhase = 0;
                linTimeoutBitCycles = bitCycles;
            }
            var compares = registers[LinOutputCompare / 4];
            var next = CompareDistance((byte)(compares >> 8));
            if(IsLinSlave)
            {
                next = Math.Min(next, CompareDistance((byte)compares));
            }
            linTimeoutTarget = (byte)(linTimeoutCount + next);
            linTimeoutActive = true;
            var cycles = FastTimerCycles((ulong)next * bitCycles) - linTimeoutElapsedPhase;
            if(initialPhase == 0)
            {
                linTimeout.StartOneShot(cycles);
            }
            else
            {
                linTimeout.StartOneShot(cycles, initialPhase);
            }
        }

        private uint CompareDistance(byte target)
        {
            var distance = (byte)(target - linTimeoutCount);
            return distance == 0 ? 256u : distance;
        }

        private void LinTimeoutReached()
        {
            lock(innerLock)
            {
                if(linTimeoutActive && !linTimeout.StartedThisTick)
                {
                    CompleteLinTimeout();
                }
            }
        }

        private void CompleteLinTimeout()
        {
            linTimeoutActive = false;
            linTimeoutCount = linTimeoutTarget;
            linTimeoutElapsedPhase = 0;
            status |= OutputCompareFlag;
            if(LinOutputCompareMode)
            {
                StartNextOutputCompare();
            }
            else if((registers[LinTimeoutControlStatus / 4] & IdleOnTimeout) != 0)
            {
                receiver.Enabled = false;
                if(LinTransmitActive)
                {
                    transmitter.Enabled = false;
                    EndLinTransmit();
                }
                else
                {
                    StopLinReceive();
                }
            }
            UpdateSignals();
        }

        private void WritePartialRegister(long offset, uint value, uint mask)
        {
            var shift = (int)(8 * (offset & 3));
            WriteRegister(offset & ~3L, value << shift, mask << shift);
        }

        private void WriteUARTControl(uint value, uint writeMask)
        {
            var requested = (control & ~writeMask) | (value & writeMask);
            var writable = 0u;
            if(Initializing)
            {
                writable = UartMode;
                if((requested & UartMode) != 0)
                {
                    // In buffer mode the high bits are reserved. In FIFO mode all three bits report occupancy.
                    writable = ~(TransmitLengthField | ReceiveLengthField);
                    if((requested & TransmitFifoMode) == 0)
                    {
                        writable |= 3u << TransmitLengthShift;
                    }
                    if((requested & ReceiveFifoMode) == 0)
                    {
                        writable |= 3u << ReceiveLengthShift;
                    }
                }
            }
            else if((control & UartMode) != 0)
            {
                writable = TransmitEnable | ReceiveEnable;
            }
            var effectiveMask = writeMask & writable;
            StoreRegister(UARTControl, value & effectiveMask, effectiveMask);
        }

        private void StoreRegister(long offset, uint value, uint mask)
        {
            var index = offset / 4;
            registers[index] = (registers[index] & ~mask) | value;
        }

        private bool Initializing => (registers[0] & 1) != 0;
        private bool Sleeping => (registers[0] & SleepRequest) != 0;
        private bool IsUart => (control & UartMode) != 0;
        private bool InternalLoopback => (registers[0] & LoopbackEnable) != 0;
        private bool SoftwareResetActive => (ControlBits & SoftReset) != 0;
        private bool EngineEnabled => clockFrequency != 0 && !SoftwareResetActive;
        private bool Operational => EngineEnabled && !Initializing && !Sleeping && IsUart;
        private bool ReceiverEnabled => Operational && (control & ReceiveEnable) != 0;
        // RXEN controls start detection. DMA can still read words already in the FIFO.
        private bool UartReceiveDMAReady => Operational && RxFifo && Count >= WordBytes;
        private bool UartTransmitDMAReady => TxFifo && CanStartTransmit && TxPendingBytes < FifoDepth;
        private bool UartReceiveConnected => InternalLoopback || pads.IsReceiveSelected(instance);
        private bool CanStartUartReceive => ReceiverEnabled && UartReceiveConnected;
        private bool UartDeliveryPending => receiverWordBytes != 0 || sampledUartFrame.HasValue;
        private bool UartReceiveBusy => UartDeliveryPending || uartPinBit >= 0;
        private uint UartOversampling => (control & ReducedOversampling) != 0 ? (control & OversamplingMask) >> 24 : 16;
        private uint UartSampleCount => UartOversampling >= 8 ? 3u : 1u;
        private uint UartStopStart => 1u + (uint)ReceiveDataBits + (ReceiveParityEnabled ? 1u : 0u);
        private uint UartFrameBitCount => UartStopStart + ReceiveStopBitCount;
        private bool CanDetectUartStart => UartOversampling is 4 or 5 or 6 or 8 or 16;
        private uint UartSamplePoint => (control >> 28) & 7;
        private uint control => registers[UARTControl / 4];
        private uint ControlBits => registers[GlobalControl / 4];
        private bool RxFifo => (control & ReceiveFifoMode) != 0;
        private bool TxFifo => (control & TransmitFifoMode) != 0;
        private int RxLength => (int)((control >> ReceiveLengthShift) & 3) + 1;
        private int WordBytes => (control & 0x80) != 0 ? 2 : 1;
        private bool FullWordLength => (control & WordLengthLow) != 0;
        private int DataBits => 8 * WordBytes - (FullWordLength ? 0 : 1);
        private bool SpecialReceiveWord => (control & SpecialWordLength) != 0 && RxFifo && DataBits == 16;
        private int ReceiveDataBits => SpecialReceiveWord ? 12 : DataBits;
        private bool TransmitParityEnabled => !FullWordLength || (control & ParityEnable) != 0;
        private bool ReceiveParityEnabled => TransmitParityEnabled || SpecialReceiveWord;
        private Parity SelectedParity => (control & (ParitySelectLow | ParitySelectHigh)) switch
        {
            ParitySelectLow => Parity.Odd,
            ParitySelectHigh => Parity.Forced0,
            ParitySelectLow | ParitySelectHigh => Parity.Forced1,
            _ => Parity.Even
        };
        private uint TransmitStopBitCount => (ControlBits & TwoTransmitStopBits) != 0 ? 2u : 1u;
        private uint ReceiveStopBitCount => ((control >> 17) & 3) switch
        {
            1 => 2,
            2 => 3,
            _ => 1
        };
        private int TxPendingBytes => outgoing.Count * WordBytes;
        private bool TransmitAbortPending => (registers[LineControl2 / 4] & AbortRequest) != 0;
        private bool IsTransmitting => transmitting.HasValue || LinTransmitActive;
        private bool LinTransmitActive => !IsUart && (registers[LineControl2 / 4] & (HeaderRequest | DataRequest | WakeupRequest)) != 0;
        private bool CanStartIdleLinTransmit => linState == LinState.Idle && !Initializing && !Sleeping && EngineEnabled && BaudDivisor != 0;
        private bool LinDiscardPending => (registers[LineControl2 / 4] & DiscardRequest) != 0;
        private bool LinReceiveActive => !IsUart && !LinTransmitActive && linState >= LinState.HeaderComplete;
        private bool IsLinSlave => !IsUart && (registers[0] & MasterMode) == 0;
        private bool AutoSyncEnabled => IsLinSlave && (registers[0] & AutoSynchronize) != 0;
        private bool AutoSyncResultReady => AutoSyncEnabled && (registers[LineStatus / 4] & AutoSyncComplete) != 0;
        private bool LinSlaveHeader => IsLinSlave && linState >= LinState.Break && linState <= LinState.Identifier;
        private bool LinSlaveHeaderTiming => LinSlaveHeader && (linState == LinState.Break || linState == LinState.Delimiter && linDelimiterHigh);
        private bool LinReceiveBusy => LinSlaveHeader || LinReceiveActive && linState != LinState.HeaderComplete;
        private bool LinReceiveDMARequested => !IsUart && !Initializing && !Sleeping && EngineEnabled
            && (status & RxFlag) != 0 && (IsLinSlave
                ? (status & TxFlag) == 0 && LinDMAChannelEnabled(DmaRxEnable, linDmaReceiveMatch)
                : linMasterDMAReceivePending && LinDMAChannelEnabled(DmaRxEnable, MasterDMAChannel));
        private bool LinTransmitDMARequested => !IsUart && (status & (RxFlag | TxFlag)) == 0
            && LinDMAChannelEnabled(DmaTxEnable, LinTransmitDMAChannel)
            && (IsLinSlave ? CanStartSlaveResponse : LinDMAChannelEnabled(DmaRxEnable, MasterDMAChannel)
                && !linMasterDMAReceivePending && CanStartIdleLinTransmit);
        private uint LinTransmitDMAChannel => IsLinSlave ? registers[IdentifierFilterMatch / 4] : MasterDMAChannel;
        private bool CanStartSlaveResponse => EngineEnabled && !Initializing && !Sleeping && !LinTransmitActive && !LinDiscardPending
            && linState == LinState.HeaderComplete && linRxBit < 0 && (registers[LineStatus / 4] & HeaderReceived) != 0
            && (registers[BufferIdentifier / 4] & TransmitDirection) != 0;
        private ulong LinDataBuffer => ((ulong)registers[BufferDataHigh / 4] << 32) | registers[BufferDataLow / 4];
        private uint LinDataLength => ((linIdentifier >> DataLengthShift) & 7) + 1;
        private uint LinResponseBitBudget => ((registers[LinTimeoutControl / 4] & ResponseTimeoutMask) >> 8) * (LinDataLength + 1);
        private bool LinOutputCompareMode => (registers[LinTimeoutControlStatus / 4] & LinTimeoutMode) != 0;
        // A matched one-shot is disabled and its ascending counter cleared before
        // another peripheral's IRQ can read or rewrite this compare in the same tick.
        private ulong LinTimeoutCycles => linTimeoutActive && clockFrequency != 0 && !linTimeout.Enabled
            ? linTimeout.Limit : linTimeout.Value;
        private byte LinTimeoutCounter => (byte)(linTimeoutCount + (linTimeoutActive
            ? (LinTimeoutCycles + linTimeoutElapsedPhase) / FastTimerCycles(linTimeoutBitCycles) : 0));
        private uint VisibleLinErrors => LinReceiveErrors | StuckAtZeroFlag | (IsUart ? 0u
            : ChecksumErrorFlag | BufferOverrun | LinHeaderErrors | OutputCompareFlag | LinBitErrorFlag);
        private bool CanStartTransmit => Operational && (control & TransmitEnable) != 0 && BaudDivisor != 0;
        private uint BaudDivisor
        {
            get
            {
                var integer = registers[IntegerBaudRate / 4];
                if(integer == 0)
                {
                    return 0;
                }
                return IsUart && (control & ReducedOversampling) != 0 ? integer * ((control & OversamplingMask) >> 24)
                    : 16 * integer + registers[FractionalBaudRate / 4];
            }
        }

        private const uint NoiseFlag = 1;
        private const uint TxFlag = 1 << 1;
        private const uint RxFlag = 1 << 2;
        private const uint TimeoutFlag = 1 << 3;
        private const uint WakeupFlag = 1 << 5;
        private const uint ReceivePinHigh = 1 << 6;
        private const uint BufferOverrun = 1 << 7;
        private const uint FrameErrorFlag = 1 << 8;
        private const uint ReceiveBufferLocked = 1 << 9;
        private const uint ChecksumErrorFlag = 1 << 12;
        private const uint LinBitErrorFlag = 1 << 13;
        private const uint OutputCompareFlag = 1 << 14;
        private const uint StuckAtZeroFlag = 1 << 15;
        private const ulong StuckAtZeroInitialBits = 100, StuckAtZeroRepeatBits = 87;
        private const uint SyncErrorFlag = 1 << 11, DelimiterErrorFlag = 1 << 10, IdentifierParityErrorFlag = 1 << 9;
        private const uint LinHeaderErrors = SyncErrorFlag | DelimiterErrorFlag | IdentifierParityErrorFlag;
        private const uint HeaderReceived = 1, HeaderErrorEnable = 1 << 11;
        private const uint LinStateInterruptEnable = 1 << 6;
        private const int LinStateShift = 12;
        private const uint LinStateMask = 0xfu << LinStateShift;
        private const uint LinStateCaptureEnable = 1 << 16;
        private const int ParityErrorOffset = 10;
        private const uint ParityErrors = 0xf << ParityErrorOffset;
        private const uint LinReceiveErrors = FrameErrorFlag | NoiseFlag;
        private const int FractionalBaudRate = 0x24, IntegerBaudRate = 0x28;
        private const int LinTimeoutControlStatus = 0x18, LinOutputCompare = 0x1c, LinTimeoutControl = 0x20;
        private const uint LinTimeoutMode = 1 << 10, IdleOnTimeout = 1 << 9, LinTimeoutEnable = 1 << 8;
        private const uint LinTimeoutConfigurationMask = LinTimeoutMode | IdleOnTimeout | LinTimeoutEnable;
        private const uint HeaderTimeoutMask = 0x7f, ResponseTimeoutMask = 0xf00;
        private const uint SoftwareResponseWindow = 36;
        private const int ChecksumField = 0x2c, LineControl2 = 0x30, BufferIdentifier = 0x34;
        private const int BufferDataLow = 0x38, BufferDataHigh = 0x3c;
        private const int LineControl1 = 0x00, LinInterruptEnable = 0x04, LineStatus = 0x08, LinErrorStatus = 0x0c, ReceiveCountShift = 16;
        private const int UARTControl = 0x10, UARTStatus = 0x14;
        private const uint LockReceiveBuffer = 1 << 2, ReceiveBusy = 1 << 7, ReceiveBufferNotEmpty = 1 << 8;
        private const uint ReceiveMessageReady = 1 << 9, ReceiveCountMask = 7u << ReceiveCountShift;
        private const uint SoftwareChecksum = 1 << 15, DisableChecksumField = 1 << 14;
        private const uint SleepRequest = 1 << 1, MasterMode = 1 << 4, LoopbackEnable = 1 << 5, AutomaticWakeup = 1 << 12;
        private const uint ShortSlaveBreak = 1 << 3, FilterBypass = 1 << 7, AutoSynchronize = 1 << 13;
        private const uint AutoSyncComplete = 1 << 19;
        private const uint AutoSyncRatioBase = 64, AutoSyncMinimumRatio = 55, AutoSyncMaximumRatio = 73;
        private const int MasterBreakLengthShift = 8;
        private const uint AbortRequest = 1 << 9;
        private const uint HeaderRequest = 1 << 8, DataRequest = 1 << 10, DiscardRequest = 1 << 11, TwoBitDelimiter = 1 << 15;
        private const uint WakeupRequest = 1 << 12;
        private const uint IdleOnParityError = 1 << 13, IdleOnBitError = 1 << 14;
        private const int IdentifierFilterEnable = 0x40, IdentifierFilterMatch = 0x44, IdentifierFilterMode = 0x48;
        private const int IdentifierFilterControl = 0x4c, IdentifierFilterCount = 16;
        private const int LastIdentifierFilterControl = IdentifierFilterControl + 4 * (IdentifierFilterCount - 1);
        private const int DataLengthShift = 10;
        private const uint IdentifierMask = 0x3f, ClassicChecksum = 1 << 8, TransmitDirection = 1 << 9, IdentifierConfigurationMask = 0x1f3f;
        private const uint SoftReset = 1, TwoTransmitStopBits = 1 << 1;
        private const uint ReceiveInversion = 1 << 2, TransmitInversion = 1 << 3;
        private const uint ReceiveMsbFirst = 1 << 4, TransmitMsbFirst = 1 << 5;
        private const uint GlobalControlMask = SoftReset | TwoTransmitStopBits | ReceiveInversion
            | TransmitInversion | ReceiveMsbFirst | TransmitMsbFirst;
        private const int GlobalControl = 0x8c;
        private const int TimeoutPreset = 0x90, TimeoutCount = 0x94;
        private const uint UartMode = 1, TransmitEnable = 1 << 4, ReceiveEnable = 1 << 5, DisableTimeoutOnComplete = 1 << 19;
        private const uint TransmitFifoMode = 1 << 8, ReceiveFifoMode = 1 << 9;
        private const int ReceiveLengthShift = 10, TransmitLengthShift = 13;
        private const uint ReceiveLengthField = 7u << ReceiveLengthShift, TransmitLengthField = 7u << TransmitLengthShift;
        private const uint WordLengthLow = 1 << 1, SpecialWordLength = 1 << 16;
        private const uint ParityEnable = 1 << 2, ParitySelectLow = 1 << 3, ParitySelectHigh = 1 << 6;
        private const uint ExpectedFramesMask = 7 << 20, ReducedOversampling = 1 << 23;
        private const uint OversamplingMask = 0xf << 24, MonitorIdle = 1u << 31;
        private const uint TimeoutMask = 0xfff;
        private const int TimeoutReadbackBusCycles = 6;
        private const int ChecksumReadbackBusEdges = 6, ChecksumWriteBusEdges = 3;
        private const int DmaTxEnable = 0x98, DmaRxEnable = 0x9c;
        private const uint MasterDMAChannel = 1; // One-based selector, like IFMI in slave mode.
        private const int FifoDepth = 4;
        private readonly uint[] registers = new uint[0xA0 / 4];
        private readonly IMachine machine;
        private readonly YuntuIPC clocks;
        private readonly int clockIndex;
        private readonly YuntuDMA dma;
        private readonly YuntuPowerController power;
        private readonly int rxRequest, txRequest;
        private readonly YuntuCycleTimer receiver, uartPinSampler, transmitter, linTransmitSample, receiveTimeout, linTimeout, stuckAtZero;
        private uint dominantBitCycles;
        private bool linTimeoutActive;
        private uint linTimeoutBitCycles;
        private ulong linTimeoutElapsedPhase;
        private byte linTimeoutCount, linTimeoutTarget;
        private LinState linState;
        private LinState? capturedLinState;
        private bool linStateInterruptPending;
        private uint linDelimiterBits, linIdentifier, linSymbol, linChecksumMode, linChecksum, linBytesRemaining;
        private ulong linPayload;
        private int linBit;
        private uint linSamplesRemaining;
        private bool linTransmitHigh, linTransmitHadBitError, linAbortOnBitError;
        private bool linDriving;
        private int linRxBit = -1;
        private uint linRxSymbol, linRxSample, linRxHighSamples;
        private uint linSlavePid;
        private uint linDmaReceiveMatch, linDmaTransmitChannel;
        private bool linMasterDMAReceivePending;
        private bool uartDmaReceiveNeedsInit;
        private bool linRxDiscard;
        private bool linDelimiterHigh;
        private bool linSlaveStopPending;
        private int linSyncEdges;
        private ulong linSyncLastEdge;
        private uint linMeasuredBitCycles;
        private enum LinState { Sleep, Initialization, Idle, Break, Delimiter, Sync, Identifier, HeaderComplete, Data, Checksum }
        // Host writes wait on the wire before occupying the MCU buffer or FIFO.
        private readonly Queue<(byte Value, UARTFrame Frame)> incoming = new Queue<(byte, UARTFrame)>();
        // The word in the shift register is no longer part of the FIFO count.
        private readonly Queue<ushort> outgoing = new Queue<ushort>(FifoDepth);
        private readonly YuntuLINFlexDPads pads;
        private readonly int instance;
        private uint status, receiveBuffer;
        private int bufferedBytes;
        private int receiverWordBytes;
        private uint receiveRoutes, transmitRoutes;
        private bool uartFramedStartPending;
        private ulong? pendingTransmitOffset, pendingReceiveOffset, pendingSampleOffset;
        private (uint Word, bool Noisy)? sampledUartFrame;
        private uint uartTransmitBits;
        private int uartTransmitDrainWords;
        private bool uartBufferReleased;
        private bool uartDriving, uartTransmitHigh = true;
        private int uartPinBit = -1;
        private uint uartPinBitCycles, uartPinWord, uartPinSample, uartPinHighSamples;
        private bool uartPinNoisy;
        private uint timeoutFrames;
        private readonly List<TimeoutCounterSample> timeoutSamples = new List<TimeoutCounterSample>(TimeoutReadbackBusCycles + 2);
        private readonly List<(BigInteger Edge, byte Value)> checksumUpdates = new List<(BigInteger, byte)>(ChecksumReadbackBusEdges);
        private (BigInteger Numerator, BigInteger Denominator) registerBusPosition = (0, 1);
        private ulong registerBusFrequency, registerBusTick;
        private uint registerBusDivider = 1;
        private ulong clockFrequency;
        private uint fastBusDivider = 1;
        private ulong receiveTimeoutRestartedAt;
        private uint transmitBitCycles;
        private ushort? transmitting;

        private readonly struct TimeoutCounterSample
        {
            public TimeoutCounterSample(BigInteger busEdge, (BigInteger, BigInteger) busPosition, uint slowDivider,
                ulong value, ulong phase, ulong limit, ulong divisor, bool enabled)
            {
                BusEdge = busEdge;
                BusPosition = busPosition;
                SlowDivider = slowDivider;
                Value = value;
                Phase = phase;
                Limit = limit;
                Divisor = divisor;
                Enabled = enabled;
            }

            public readonly BigInteger BusEdge;
            public readonly (BigInteger, BigInteger) BusPosition;
            public readonly ulong Value, Phase, Limit, Divisor;
            public readonly uint SlowDivider;
            public readonly bool Enabled;
        }
    }
}
