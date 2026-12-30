using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Numerics;
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.DMA
{
    public sealed class YuntuDMA : IDoubleWordPeripheral, IWordPeripheral, IBytePeripheral,
        IKnownSize, INumberedGPIOOutput, IGPIOReceiver, IDisposable
    {
        public YuntuDMA(IMachine machine, YuntuIPC clocks, int clockIndex, YuntuPowerController power = null)
        {
            this.machine = machine;
            this.clocks = clocks;
            this.clockIndex = clockIndex;
            this.power = power;
            channelWaitTimer = new YuntuCycleTimer(machine.ClockSource, this, "DMA channel arbitration", 1,
                workMode: WorkMode.OneShot);
            channelWaitTimer.LimitReached += ResumeWaitingChannels;
            busWaitTimer = new YuntuCycleTimer(machine.ClockSource, this, "DMA bandwidth wait", 8,
                workMode: WorkMode.OneShot);
            busWaitTimer.LimitReached += ResumeTransfer;
            var outputs = new Dictionary<int, IGPIO>();
            for(var channel = 0; channel < ChannelCount; channel++)
            {
                outputs.Add(channel, new GPIO());
                channels[channel] = new uint[DescriptorSize / 4];
            }
            Connections = outputs;
            clocks.Connect(clockIndex, UpdateClock, ResetController);
            if(power != null)
            {
                power.RegisterLowPowerParticipant(CanAcknowledgeLowPower);
                power.LowPowerRequestChanged += ServiceRequests;
            }
            Reset();
        }

        public long Size => 0x600;
        public IReadOnlyDictionary<int, IGPIO> Connections { get; }
        public GPIO ErrorIRQ { get; } = new GPIO();

        public void SynchronizeTimedAccesses() => YuntuCortexM.InstallTimedAccessHooks(machine, this, GetTimedAccess,
            _ => SysbusAccessWidth.Byte | SysbusAccessWidth.Word);

        private static Access GetTimedAccess(long offset) => offset switch
        {
            >= Control and <= Done or >= Mux and < Mux + ChannelCount => Access.ReadAndWrite,
            // A descriptor reload can replace all eight words while the CPU polls the channel.
            >= Descriptors => Access.ReadAndWrite,
            _ => 0,
        };

        private YuntuCortexM PrepareAccess(long offset, Access access)
        {
            var cpu = !servicing && (GetTimedAccess(offset) & access) != 0
                ? YuntuCortexM.SyncTimedAccess(machine.GetSystemBus(this)) : null;
            clocks.CheckGuestBusClockAccess(this, clockIndex);
            return cpu;
        }

        public void Dispose()
        {
            if(power != null)
            {
                power.LowPowerRequestChanged -= ServiceRequests;
                power.UnregisterLowPowerParticipant(CanAcknowledgeLowPower);
            }
        }

        public void Reset()
        {
            Array.Clear(requests, 0, requests.Length);
            ResetController();
        }

        private void ResetController()
        {
            control = 0x3000;
            complete = halfComplete = errors = errorEnable = lastError = requestEnable = start = loopLinks = done = pulseRequests = 0;
            activeChannel = NoChannel;
            activeRequestSource = NoChannel;
            // A completion IRQ can reset and rearm the controller inside the current arbitration pass.
            completedThisPass = yieldedSelfLinks = 0;
            pendingCancel = 0;
            reloadWait = repeatWait = linkWait = releasedWaits = 0;
            arbitrationClock = busDeadline = 0;
            arbitrationClockUpdatedAt = machine.ClockSource.CurrentValue.Ticks;
            transfer = default;
            waitingForBus = completingBusWait = false;
            channelWaitTimer.Reset();
            busWaitTimer.Reset();
            Array.Clear(mux, 0, mux.Length);
            foreach(var registers in channels)
            {
                Array.Clear(registers, 0, registers.Length);
            }
            UpdateCompletionInterrupts(AllChannels);
            ErrorIRQ.Unset();
            power?.RecheckLowPower();
        }

        public void SetRequest(int source, bool level)
        {
            if(UpdateRequestLevel(source, level))
            {
                ServiceRequests();
            }
        }

        internal void SetRequests(int firstSource, bool firstLevel, int secondSource, bool secondLevel)
        {
            var firstChanged = UpdateRequestLevel(firstSource, firstLevel);
            var secondChanged = UpdateRequestLevel(secondSource, secondLevel);
            if(firstChanged || secondChanged)
            {
                ServiceRequests();
            }
        }

        internal void RegisterRequestCompletion(int source, Action completed) => requestCompleted[source] = completed;

        internal bool IsServicingRequest(int source) => servicing && activeRequestSource == source;

        public void OnGPIO(int number, bool value)
        {
            if(number == 0 && debugHalted != value)
            {
                AdvanceArbitrationClock();
                debugHalted = value;
                if((control & DebugDisable) != 0)
                {
                    UpdateTransferTimers(resuming: !debugHalted);
                }
                if(!debugHalted)
                {
                    ServiceRequests();
                }
            }
        }

        public void PulseRequest(int source)
        {
            if(source == DisabledRequestSource || clockFrequency == 0)
            {
                return;
            }
            var enabled = requestEnable;
            for(var channel = 0; enabled >> channel != 0; channel++)
            {
                var bit = 1u << channel;
                if((enabled & bit) != 0 && mux[channel] == source)
                {
                    pulseRequests |= bit;
                }
            }
            ServiceRequests();
        }

        public uint ReadDoubleWord(long offset)
        {
            PrepareAccess(offset, Access.Read);
            return ReadRegister(offset);
        }

        private uint ReadRegister(long offset)
        {
            if(offset >= Descriptors)
            {
                var channel = (int)(offset - Descriptors) / DescriptorSize;
                var index = (int)(offset % DescriptorSize) / 4;
                var value = channels[channel][index];
                if(index != Csr)
                {
                    return value;
                }
                var bit = 1u << channel;
                var active = activeChannel == channel;
                var started = active || ((start | loopLinks) & bit) != 0;
                return value | ((done & bit) != 0 ? DoneFlag : 0) | (started ? StartFlag : 0) | (active ? ActiveFlag : 0);
            }
            if(offset >= Mux && offset < Mux + ChannelCount)
            {
                var channel = (int)(offset - Mux);
                return (uint)(mux[channel] | mux[channel + 1] << 8 |
                    mux[channel + 2] << 16 | mux[channel + 3] << 24);
            }
            switch(offset)
            {
                case Control:
                    return control | pendingCancel |
                        (activeChannel != NoChannel ? ActiveStatus | ((uint)activeChannel << 24) : 0);
                case Complete: return complete;
                case HalfComplete: return halfComplete;
                case Errors: return errors;
                case ErrorEnable: return errorEnable;
                case ErrorStatus: return errors != 0 ? ErrorValid | lastError : 0;
                case RequestEnable: return requestEnable;
                case RequestStatus:
                    uint pending = 0;
                    for(var channel = 0; channel < ChannelCount; channel++)
                    {
                        if(IsRequestAsserted(mux[channel])) pending |= 1u << channel;
                    }
                    return pending | pulseRequests;
                case Start: return start | loopLinks;
                case Done: return done;
                default: return 0;
            }
        }

        public void WriteDoubleWord(long offset, uint value) => WriteRegister(offset, value, uint.MaxValue);
        public ushort ReadWord(long offset) => (ushort)ReadPart(offset);
        public byte ReadByte(long offset) => (byte)ReadPart(offset);
        public void WriteWord(long offset, ushort value) => WritePart(offset, value, ushort.MaxValue);
        public void WriteByte(long offset, byte value) => WritePart(offset, value, byte.MaxValue);

        private bool UpdateRequestLevel(int source, bool level)
        {
            if(source == DisabledRequestSource || requests[source] == level)
            {
                return false;
            }
            requests[source] = level;
            if(!level && activeRequestSource == source)
            {
                activeRequestSource = NoChannel;
            }
            return true;
        }

        private uint ReadPart(long offset) => ReadDoubleWord(offset & ~3L) >> (8 * (int)(offset & 3));

        private void WritePart(long offset, uint value, uint mask)
        {
            var shift = 8 * (int)(offset & 3);
            WriteRegister(offset & ~3L, value << shift, mask << shift);
        }

        private void WriteRegister(long offset, uint value, uint mask)
        {
            var cpu = PrepareAccess(offset, Access.Write);
            var written = value & mask;
            if(clocks.IsResetAsserted(clockIndex))
            {
                return;
            }
            var combined = (ReadRegister(offset) & ~mask) | (value & mask);
            if(offset >= Descriptors)
            {
                var channel = (int)(offset - Descriptors) / DescriptorSize;
                var index = (int)(offset % DescriptorSize) / 4;
                if(index == Csr)
                {
                    var bit = 1u << channel;
                    if((written & StartFlag) != 0)
                    {
                        start |= bit;
                    }
                    if((~value & mask & DoneFlag) != 0)
                    {
                        done &= ~bit;
                    }
                    combined &= ~(StartFlag | DoneFlag | ActiveFlag);
                }
                channels[channel][index] = combined;
            }
            else if(offset >= Mux && offset < Mux + ChannelCount)
            {
                for(var lane = 0; lane < 4; lane++)
                {
                    var channel = (int)(offset - Mux) + lane;
                    var source = (byte)((combined >> (8 * lane)) & 0x7f);
                    if(mux[channel] != source)
                    {
                        mux[channel] = source;
                        var bit = 1u << channel;
                        pulseRequests &= ~bit;
                        ClearRepeatWait(bit);
                    }
                }
            }
            else
            {
                switch(offset)
                {
                    case Control:
                        var nextControl = combined & 0x00033704;
                        var debugPauseChanged = debugHalted && ((control ^ nextControl) & DebugDisable) != 0;
                        if(debugPauseChanged)
                        {
                            AdvanceArbitrationClock();
                        }
                        control = nextControl;
                        if(activeChannel != NoChannel)
                        {
                            pendingCancel |= value & mask & (CancelTransfer | CancelWithError);
                        }
                        if((written & StartAllChannels) != 0) start |= AllChannels;
                        if((value & 2) != 0) done = 0;
                        if(debugPauseChanged)
                        {
                            UpdateTransferTimers(resuming: TransferClockRunning);
                        }
                        break;
                    case Complete: AcknowledgeCompletion(ref complete, value & mask); break;
                    case HalfComplete: AcknowledgeCompletion(ref halfComplete, value & mask); break;
                    case Errors:
                        errors &= ~(value & mask);
                        UpdateErrorInterrupt();
                        break;
                    case ErrorEnable:
                        errorEnable = combined & AllChannels;
                        UpdateErrorInterrupt();
                        break;
                    case RequestEnable:
                        requestEnable = combined & AllChannels;
                        pulseRequests &= requestEnable;
                        ClearRepeatWait(~requestEnable);
                        break;
                    case Start: start |= value & mask & AllChannels; break;
                    case Done: done &= ~(value & mask); break;
                }
            }
            ServiceRequests();
            if(cpu != null && (waitingForBus || WaitingChannels != 0))
            {
                cpu.RequestTranslationBlockRestart(quiet: true);
            }
        }

        private void ServiceRequests()
        {
            if(servicing || !TransferClockRunning || waitingForBus) return;
            servicing = true;
            var suspended = false;
            completedThisPass = 0;
            try
            {
                while(TransferClockRunning)
                {
                    if(activeChannel == NoChannel)
                    {
                        if(power?.LowPowerRequested == true || (control & Pause) != 0)
                        {
                            break;
                        }
                        var channel = FindRequestedChannel();
                        if(channel == NoChannel)
                        {
                            break;
                        }
                        var bit = 1u << channel;
                        var source = mux[channel];
                        if(((start | loopLinks) & bit) == 0 && IsRequestAsserted(source) && requestCompleted[source] != null)
                        {
                            activeRequestSource = source;
                        }
                        loopLinks &= ~bit;
                        start &= ~bit;
                        pulseRequests &= ~bit;
                        done &= ~bit;
                        yieldedSelfLinks = 0;
                        activeChannel = channel;
                        if(!PrepareTransfer(channel))
                        {
                            EndTransfer();
                            continue;
                        }
                    }
                    if(!ContinueTransfer())
                    {
                        suspended = true;
                        break;
                    }
                    EndTransfer();
                }
            }
            finally
            {
                if(!suspended && !waitingForBus && activeChannel != NoChannel)
                {
                    EndTransfer();
                }
                servicing = false;
            }
            power?.RecheckLowPower();
        }

        private bool CanAcknowledgeLowPower() => activeChannel == NoChannel || (clockFrequency == 0 && !servicing);

        private bool TransferClockRunning => clockFrequency != 0 && (!debugHalted || (control & DebugDisable) == 0);

        private uint WaitingChannels => reloadWait | repeatWait | linkWait;

        private void EndTransfer()
        {
            var channel = activeChannel;
            activeChannel = NoChannel;
            activeRequestSource = NoChannel;
            pendingCancel = 0;
            pulseRequests &= requestEnable;
            if(channel != NoChannel && ((complete | halfComplete) & (1u << channel)) != 0)
            {
                Connections[channel].Set(true);
            }
        }

        private int FindRequestedChannel()
        {
            var waiting = WaitingChannels;
            var pendingLinks = loopLinks & ~waiting;
            if(pendingLinks != 0)
            {
                return BitOperations.TrailingZeroCount(pendingLinks);
            }
            var deferred = NoChannel;
            for(var channel = 0; channel < ChannelCount; channel++)
            {
                var bit = 1u << channel;
                var requested = (start & bit) != 0 || HasPendingHardwareRequest(channel);
                if(!requested || (waiting & bit) != 0)
                {
                    continue;
                }
                if((yieldedSelfLinks & bit) == 0)
                {
                    return channel;
                }
                if(deferred == NoChannel)
                {
                    deferred = channel;
                }
            }
            return deferred;
        }

        private bool IsRequestAsserted(int source) => source == AlwaysOn0 || source == AlwaysOn1 || requests[source];

        private bool HasPendingHardwareRequest(int channel)
        {
            var bit = 1u << channel;
            return (requestEnable & bit) != 0 && ((pulseRequests & bit) != 0 || IsRequestAsserted(mux[channel]));
        }

        private bool PrepareTransfer(int channel)
        {
            var registers = channels[channel];
            var source = registers[Source];
            var destination = registers[Destination];
            var sourceSize = 1 << (int)((registers[SourceControl] >> 24) & 7);
            var destinationSize = 1 << (int)((registers[SourceControl] >> 16) & 7);
            var sourceModulo = (int)(registers[SourceControl] >> 27);
            var destinationModulo = (int)((registers[SourceControl] >> 19) & 31);
            var sourceStep = (short)registers[SourceControl];
            var destinationStep = (short)registers[DestinationControl];
            var triggerControl = registers[DestinationControl] >> 16;
            var csr = registers[Csr];
            var linkOnLoop = (triggerControl & LoopLinkEnable) != 0;
            var counterFormatsDiffer = ((triggerControl ^ (csr >> 16)) & LoopLinkEnable) != 0;
            var countMask = linkOnLoop ? 0x1ffu : 0x7fffu;
            var count = triggerControl & countMask;
            var byteCount = registers[ByteCount];
            var offsets = (control & LoopOffsetEnable) != 0 ? byteCount & 0xc0000000 : 0u;
            var bytes = (control & LoopOffsetEnable) == 0 ? byteCount :
                offsets == 0 ? byteCount & 0x3fffffff : byteCount & 0x3ff;
            var configurationError = AddressAndOffsetErrors(source, sourceStep, sourceSize, SourceAddressError, SourceOffsetError) |
                AddressAndOffsetErrors(destination, destinationStep, destinationSize, DestinationAddressError, DestinationOffsetError);
            if(counterFormatsDiffer || count == 0 || bytes == 0 || bytes % sourceSize != 0 || bytes % destinationSize != 0)
            {
                configurationError |= ByteCountError;
            }
            if(configurationError != 0)
            {
                RecordError(channel, configurationError, source, destination);
                return false;
            }

            var stallCycles = (csr >> 4) & 3;
            transfer = new TransferState
            {
                Source = source,
                Destination = destination,
                SourceSize = sourceSize,
                DestinationSize = destinationSize,
                SourceModulo = sourceModulo,
                DestinationModulo = destinationModulo,
                SourceStep = sourceStep,
                DestinationStep = destinationStep,
                TriggerControl = triggerControl,
                ByteCount = byteCount,
                MinorOffsetFlags = offsets,
                RemainingBytes = bytes,
                Csr = csr,
                StallCycles = stallCycles >= 2 ? 4u << (int)(stallCycles - 2) : 0,
            };
            return true;
        }

        // A suspended transfer keeps its grant and the buffered bytes until the clock resumes.
        private bool ContinueTransfer()
        {
            var bus = machine.GetSystemBus(this);
            ref var state = ref transfer;
            var registers = channels[activeChannel];
            if(!CompleteCancelledSequence())
            {
                return true;
            }
            while(state.RemainingBytes != 0)
            {
                var read = state.BufferedBytes < state.DestinationSize;
                try
                {
                    if(read)
                    {
                        // Power-of-two group widths divide the ring, so a group never straddles its end.
                        var tail = (state.BufferHead + state.BufferedBytes) & (MaxBurstSize - 1);
                        if(!TryReadData(bus, state.Source, transferBuffer.AsSpan(tail, state.SourceSize)))
                        {
                            return activeChannel == NoChannel;
                        }
                        if(activeChannel == NoChannel)
                        {
                            return true;
                        }
                        state.BufferedBytes += state.SourceSize;
                        state.Source = Advance(state.Source, state.SourceStep, state.SourceModulo);
                        registers[Source] = state.Source;
                    }
                    else
                    {
                        if(!TryWriteData(bus, state.Destination, transferBuffer.AsSpan(state.BufferHead, state.DestinationSize)))
                        {
                            return activeChannel == NoChannel;
                        }
                        if(activeChannel == NoChannel)
                        {
                            return true;
                        }
                        state.BufferHead = (state.BufferHead + state.DestinationSize) & (MaxBurstSize - 1);
                        state.BufferedBytes -= state.DestinationSize;
                        state.Destination = Advance(state.Destination, state.DestinationStep, state.DestinationModulo);
                        registers[Destination] = state.Destination;
                        state.RemainingBytes -= (uint)state.DestinationSize;
                        if(!CompleteCancelledSequence())
                        {
                            return true;
                        }
                    }
                }
                catch(BusAccessException)
                {
                    if(activeChannel != NoChannel)
                    {
                        RecordError(activeChannel, read ? SourceBusError : DestinationBusError, state.Source, state.Destination);
                    }
                    return true;
                }
                if(state.StallCycles != 0)
                {
                    WaitForBus(state.StallCycles);
                    return false;
                }
                if(!TransferClockRunning)
                {
                    return false;
                }
            }
            return RetireTransfer(bus);
        }

        private bool TryReadData(IBusController bus, uint address, Span<byte> bytes)
        {
            switch(bytes.Length)
            {
                case 1:
                    bytes[0] = bus.ReadByte(address, context: this);
                    return true;
                case 2:
                    BinaryPrimitives.WriteUInt16LittleEndian(bytes, bus.ReadWord(address, context: this));
                    return true;
                case sizeof(uint):
                    BinaryPrimitives.WriteUInt32LittleEndian(bytes, bus.ReadDoubleWord(address, context: this));
                    return true;
            }
            while(transfer.BurstOffset < bytes.Length)
            {
                if(!TransferClockRunning)
                {
                    return false;
                }
                var offset = transfer.BurstOffset;
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.Slice(offset), bus.ReadDoubleWord(address + (uint)offset, context: this));
                if(activeChannel == NoChannel)
                {
                    return false;
                }
                transfer.BurstOffset += sizeof(uint);
            }
            transfer.BurstOffset = 0;
            return true;
        }

        private bool TryWriteData(IBusController bus, uint address, ReadOnlySpan<byte> bytes)
        {
            switch(bytes.Length)
            {
                case 1:
                    bus.WriteByte(address, bytes[0], context: this);
                    return true;
                case 2:
                    bus.WriteWord(address, BinaryPrimitives.ReadUInt16LittleEndian(bytes), context: this);
                    return true;
                case sizeof(uint):
                    bus.WriteDoubleWord(address, BinaryPrimitives.ReadUInt32LittleEndian(bytes), context: this);
                    return true;
            }
            while(transfer.BurstOffset < bytes.Length)
            {
                if(!TransferClockRunning)
                {
                    return false;
                }
                var offset = transfer.BurstOffset;
                bus.WriteDoubleWord(address + (uint)offset, BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(offset)), context: this);
                if(activeChannel == NoChannel)
                {
                    return false;
                }
                transfer.BurstOffset += sizeof(uint);
            }
            transfer.BurstOffset = 0;
            return true;
        }

        private bool CompleteCancelledSequence()
        {
            if(pendingCancel == 0 || transfer.BufferedBytes != 0 || transfer.BurstOffset != 0)
            {
                return true;
            }
            if((pendingCancel & CancelWithError) != 0 && transfer.RemainingBytes != 0)
            {
                RecordError(activeChannel, CancelWithError, transfer.Source, transfer.Destination);
                if(activeChannel == NoChannel)
                {
                    return false; // The error IRQ can reset the controller synchronously.
                }
            }
            if(transfer.RemainingBytes != 0)
            {
                activeRequestSource = NoChannel;
            }
            pendingCancel = 0;
            transfer.RemainingBytes = 0;
            return true;
        }

        private bool RetireTransfer(IBusController bus)
        {
            var channel = activeChannel;
            var registers = channels[channel];
            var source = transfer.Source;
            var destination = transfer.Destination;
            var offsets = transfer.MinorOffsetFlags;
            if(offsets != 0)
            {
                var adjustment = (int)(transfer.ByteCount << 2) >> 12;
                if((offsets & (1u << 31)) != 0) source = Advance(source, adjustment, transfer.SourceModulo);
                if((offsets & (1u << 30)) != 0) destination = Advance(destination, adjustment, transfer.DestinationModulo);
            }
            var csr = transfer.Csr;
            var triggerControl = transfer.TriggerControl;
            var linkOnLoop = (triggerControl & LoopLinkEnable) != 0;
            var countMask = linkOnLoop ? 0x1ffu : 0x7fffu;
            var count = triggerControl & countMask;
            var bit = 1u << channel;
            // TCNTRV can be written independently of the control bits latched at arbitration.
            var reload = registers[Csr] >> 16;
            if(--count == (reload & countMask) / 2 && (csr & HalfInterruptEnable) != 0
                && !transfer.DescriptorAddress.HasValue)
            {
                halfComplete |= bit;
            }
            var completed = count == 0;
            var reloadDescriptor = completed && (csr & ReloadEnable) != 0;
            if(completed)
            {
                // The old descriptor exhausts its trigger count before a reload can suspend or fault.
                if(!transfer.DescriptorAddress.HasValue && (csr & DisableRequestOnDone) != 0)
                {
                    requestEnable &= ~bit;
                }
                if(reloadDescriptor)
                {
                    if(!transfer.DescriptorAddress.HasValue)
                    {
                        transfer.DescriptorAddress = registers[DestinationEnd];
                        registers[DestinationControl] &= ~(countMask << 16);
                    }
                    var fetch = ReloadDescriptor(bus, channel, transfer.DescriptorAddress.Value, source, destination);
                    if(fetch != DescriptorFetchResult.Complete)
                    {
                        return fetch != DescriptorFetchResult.Suspended;
                    }
                }
                else
                {
                    source = unchecked(source + registers[SourceEnd]);
                    destination = unchecked(destination + registers[DestinationEnd]);
                    done |= bit;
                }
                completedThisPass |= bit;
                if((csr & DoneInterruptEnable) != 0) complete |= bit;
                if(reloadDescriptor)
                {
                    // A self-link must share this deadline. A separate one-cycle wait
                    // would consume the fractional carry from the preceding reload.
                    reloadWait |= bit;
                    StartChannelWait(channel, DescriptorSize / sizeof(uint));
                }
                if((csr & LinkOnDone) != 0)
                {
                    var target = (int)((csr >> 8) & 15);
                    start |= 1u << target;
                    DeferRepeatedLink(target);
                }
                if(!reloadDescriptor && transfer.StallCycles == 0)
                {
                    DeferPendingHardwareRequest(channel);
                }
            }
            if(linkOnLoop)
            {
                var target = (int)((triggerControl >> 9) & 15);
                if(target != channel)
                {
                    // A different linked channel can clear a still-asserted peripheral request.
                    loopLinks |= 1u << target;
                    DeferRepeatedLink(target);
                }
                else if(!completed)
                {
                    if((control & ContinuousLinkMode) != 0)
                    {
                        loopLinks |= bit;
                    }
                    else
                    {
                        start |= bit;
                        yieldedSelfLinks |= bit;
                    }
                }
            }
            if(!reloadDescriptor)
            {
                registers[Source] = source;
                registers[Destination] = destination;
                if(completed)
                {
                    // TCNTRV and TCNT share the complete counter and channel-link layout.
                    registers[DestinationControl] = (registers[DestinationControl] & 0xffff) | (reload << 16);
                }
                else
                {
                    registers[DestinationControl] = (registers[DestinationControl] & ~(countMask << 16)) | (count << 16);
                }
            }
            if(completed && activeRequestSource != NoChannel)
            {
                requestCompleted[activeRequestSource]();
            }
            return true;
        }

        private UInt128 WaitDeadline(int channel, ulong cycles)
        {
            AdvanceArbitrationClock();
            var bit = 1u << channel;
            // A descriptor reload and a bus stall can follow each other within one clock tick.
            var start = completingBusWait ? busDeadline
                : (releasedWaits & bit) != 0 ? channelDeadlines[channel] : arbitrationClock;
            releasedWaits &= ~bit;
            if(arbitrationClock - start >= coreProgressPerNanosecond)
            {
                start = arbitrationClock;
            }
            return start + cycles * YuntuSystemClock.CoreCycleUnit;
        }

        private void WaitForBus(ulong cycles)
        {
            busDeadline = WaitDeadline(activeChannel, cycles);
            waitingForBus = true;
            UpdateBusWaitTimer();
        }

        private void ResumeTransfer()
        {
            AdvanceArbitrationClock();
            if(!TransferClockRunning || !waitingForBus || busDeadline > arbitrationClock)
            {
                // A clock switch can retire the old wait before its queued callback runs.
                return;
            }
            waitingForBus = false;
            completingBusWait = true;
            try
            {
                ServiceRequests();
            }
            finally
            {
                completingBusWait = false;
            }
        }

        private void AdvanceArbitrationClock()
        {
            var now = machine.ClockSource.CurrentValue.Ticks;
            if(TransferClockRunning)
            {
                arbitrationClock += (now - arbitrationClockUpdatedAt) * coreProgressPerNanosecond;
            }
            arbitrationClockUpdatedAt = now;
        }

        private void StartChannelWait(int channel, ulong cycles)
        {
            channelDeadlines[channel] = WaitDeadline(channel, cycles);
            UpdateChannelWaitTimer();
        }

        private void ResumeWaitingChannels()
        {
            AdvanceArbitrationClock();
            if(!TransferClockRunning) return;
            var expired = 0u;
            for(var waiting = WaitingChannels; waiting != 0; waiting &= waiting - 1)
            {
                var channel = BitOperations.TrailingZeroCount(waiting);
                if(channelDeadlines[channel] <= arbitrationClock)
                {
                    expired |= 1u << channel;
                }
            }
            // Make every channel due at this instant eligible before arbitrating.
            reloadWait &= ~expired;
            repeatWait &= ~expired;
            linkWait &= ~expired;
            UpdateChannelWaitTimer();
            releasedWaits = expired;
            try
            {
                ServiceRequests();
            }
            finally
            {
                releasedWaits = 0;
            }
        }

        private void UpdateChannelWaitTimer()
        {
            var waiting = WaitingChannels;
            if(!TransferClockRunning || waiting == 0)
            {
                channelWaitTimer.Enabled = false;
                return;
            }
            var next = UInt128.MaxValue;
            for(; waiting != 0; waiting &= waiting - 1)
            {
                next = UInt128.Min(next, channelDeadlines[BitOperations.TrailingZeroCount(waiting)]);
            }
            if(next <= arbitrationClock)
            {
                return; // Its expiry is already due in this clock update.
            }
            ArmWaitTimer(channelWaitTimer, next);
        }

        private void UpdateBusWaitTimer()
        {
            if(!TransferClockRunning || !waitingForBus)
            {
                busWaitTimer.Enabled = false;
                return;
            }
            if(busDeadline <= arbitrationClock)
            {
                waitingForBus = false;
                busWaitTimer.Enabled = false;
                return;
            }
            ArmWaitTimer(busWaitTimer, busDeadline);
        }

        private void ArmWaitTimer(YuntuCycleTimer timer, UInt128 deadline)
        {
            if(timer.Frequency != clockFrequency)
            {
                timer.SetFrequency(clockFrequency);
            }
            // Round only the timer's carrier subcycles, leaving the physical deadline intact.
            var remaining = (ulong)((deadline - arbitrationClock + carrierScale - 1) / carrierScale);
            var cycles = (remaining + TimeInterval.TicksPerSecond - 1) / TimeInterval.TicksPerSecond;
            timer.StartOneShot(cycles, cycles * TimeInterval.TicksPerSecond - remaining);
        }

        private void DeferPendingHardwareRequest(int channel)
        {
            var bit = 1u << channel;
            if(!HasPendingHardwareRequest(channel) || (WaitingChannels & bit) != 0)
            {
                return;
            }
            // A pending request can re-enter arbitration after virtual time has advanced.
            repeatWait |= bit;
            StartChannelWait(channel, 1);
        }

        private void DeferRepeatedLink(int channel)
        {
            var bit = 1u << channel;
            if((completedThisPass & bit) == 0)
            {
                return;
            }
            var alreadyWaiting = (WaitingChannels & bit) != 0;
            // A linked cycle can revisit a completed major loop indefinitely without advancing virtual time.
            linkWait |= bit;
            if(!alreadyWaiting)
            {
                StartChannelWait(channel, 1);
            }
        }

        private void ClearRepeatWait(uint mask)
        {
            if((repeatWait & mask) != 0)
            {
                repeatWait &= ~mask;
                AdvanceArbitrationClock();
                UpdateChannelWaitTimer();
            }
        }

        private void UpdateClock()
        {
            var (frequency, divider) = clocks.CoreBusClock(clockIndex);
            var scale = frequency != 0 ? YuntuSystemClock.CoreDividerScale / divider : carrierScale;
            if(frequency == clockFrequency && scale == carrierScale)
            {
                return;
            }
            var wasGated = clockFrequency == 0;
            AdvanceArbitrationClock();
            clockFrequency = frequency;
            carrierScale = scale;
            coreProgressPerNanosecond = (UInt128)frequency * scale;
            UpdateTransferTimers(resuming: wasGated);
            if(frequency == 0)
            {
                power?.RecheckLowPower();
                return;
            }
            ServiceRequests();
        }

        private void UpdateTransferTimers(bool resuming)
        {
            // The gate can close after the deadline but before Renode dispatches the expiry.
            // Process those waits with their original deadlines when the clock resumes.
            if(resuming && TransferClockRunning)
            {
                if(WaitingChannels != 0) ResumeWaitingChannels();
                if(waitingForBus && busDeadline <= arbitrationClock)
                {
                    ResumeTransfer();
                    return;
                }
            }
            else
            {
                UpdateChannelWaitTimer();
            }
            UpdateBusWaitTimer();
        }

        private DescriptorFetchResult ReloadDescriptor(IBusController bus, int channel, uint address, uint source, uint destination)
        {
            if((address & (DescriptorSize - 1)) != 0)
            {
                RecordError(channel, ReloadAddressError, source, destination);
                return DescriptorFetchResult.Aborted;
            }
            try
            {
                while(transfer.DescriptorWordsRead < nextDescriptor.Length && TransferClockRunning)
                {
                    var index = transfer.DescriptorWordsRead;
                    var word = bus.ReadDoubleWord(address + (uint)index * sizeof(uint), context: this);
                    if(activeChannel != channel)
                    {
                        return DescriptorFetchResult.Aborted;
                    }
                    nextDescriptor[index] = word;
                    transfer.DescriptorWordsRead++;
                }
            }
            catch(BusAccessException)
            {
                if(activeChannel == channel)
                {
                    RecordError(channel, SourceBusError, source, destination);
                }
                return DescriptorFetchResult.Aborted;
            }

            // The transfer may pause inside the last read. Keep the staged CTS until retirement can run.
            if(!TransferClockRunning)
            {
                return DescriptorFetchResult.Suspended;
            }
            var bit = 1u << channel;
            if((nextDescriptor[Csr] & StartFlag) != 0)
            {
                start |= bit;
            }
            nextDescriptor[Csr] &= ~(StartFlag | DoneFlag | ActiveFlag);
            nextDescriptor.CopyTo(channels[channel], 0);
            done &= ~bit;
            return DescriptorFetchResult.Complete;
        }

        private void RecordError(int channel, uint cause, uint source, uint destination)
        {
            channels[channel][Source] = source;
            channels[channel][Destination] = destination;
            errors |= 1u << channel;
            lastError = cause | (uint)channel;
            if((control & PauseOnError) != 0)
            {
                control |= Pause;
            }
            else
            {
                DeferPendingHardwareRequest(channel);
            }
            UpdateErrorInterrupt();
        }

        private void UpdateErrorInterrupt() => ErrorIRQ.Set((errors & errorEnable) != 0);

        private static uint AddressAndOffsetErrors(uint address, int step, int size, uint addressError, uint offsetError)
        {
            if(size is not (1 or 2 or 4 or 16 or MaxBurstSize))
            {
                return ByteCountError;
            }
            var alignmentMask = size - 1;
            return ((address & (uint)alignmentMask) != 0 ? addressError : 0) |
                ((step & alignmentMask) != 0 ? offsetError : 0);
        }

        private static uint Advance(uint address, int step, int modulo)
        {
            var advanced = unchecked((uint)(address + step));
            var mask = modulo == 0 ? uint.MaxValue : (1u << modulo) - 1;
            return (address & ~mask) | (advanced & mask);
        }

        private void AcknowledgeCompletion(ref uint flags, uint mask)
        {
            var acknowledged = flags & mask;
            flags &= ~acknowledged;
            UpdateCompletionInterrupts(acknowledged);
        }

        private void UpdateCompletionInterrupts(uint mask)
        {
            while(mask != 0)
            {
                var channel = BitOperations.TrailingZeroCount(mask);
                Connections[channel].Set(((complete | halfComplete) & (1u << channel)) != 0);
                mask &= mask - 1;
            }
        }

        private struct TransferState
        {
            public uint Source, Destination, TriggerControl, ByteCount, MinorOffsetFlags, RemainingBytes, Csr, StallCycles;
            public int SourceSize, DestinationSize, SourceModulo, DestinationModulo, SourceStep, DestinationStep;
            public int BufferHead, BufferedBytes, BurstOffset;
            public uint? DescriptorAddress;
            public int DescriptorWordsRead;
        }

        private enum DescriptorFetchResult
        {
            Complete,
            Suspended,
            Aborted,
        }

        private const int ChannelCount = 16, NoChannel = -1, MaxBurstSize = 32;
        private const int DisabledRequestSource = 0, AlwaysOn0 = 62, AlwaysOn1 = 63;
        private const uint AllChannels = (1u << ChannelCount) - 1;
        private const int Control = 0x0, Complete = 0x4, HalfComplete = 0x8, Errors = 0xc;
        private const int ErrorEnable = 0x10, ErrorStatus = 0x14, RequestEnable = 0x18;
        private const int RequestStatus = 0x1c, Start = 0x20, Done = 0x24, Mux = 0x40;
        private const int Descriptors = 0x400, DescriptorSize = 0x20;
        private const uint ReloadAddressError = 1 << 10, SourceBusError = 1 << 9, DestinationBusError = 1 << 8;
        private const uint ErrorValid = 1u << 31;
        private const uint SourceAddressError = 1 << 15, SourceOffsetError = 1 << 14;
        private const uint DestinationAddressError = 1 << 13, DestinationOffsetError = 1 << 12, ByteCountError = 1 << 11;
        private const int Source = 0, SourceControl = 1, ByteCount = 2, SourceEnd = 3;
        private const int Destination = 4, DestinationControl = 5, DestinationEnd = 6, Csr = 7;
        private const uint PauseOnError = 1u << 16, Pause = 1u << 17, LoopOffsetEnable = 1u << 10;
        private const uint ActiveStatus = 1u << 31, ContinuousLinkMode = 1u << 9;
        private const uint CancelTransfer = 1u << 19, CancelWithError = 1u << 18;
        private const uint StartAllChannels = 1;
        private const uint DebugDisable = 1 << 2;
        private const uint StartFlag = 1, DoneFlag = 2, ActiveFlag = 4, DisableRequestOnDone = 8;
        private const uint ReloadEnable = 1u << 6, LinkOnDone = 1u << 7;
        private const uint LoopLinkEnable = 1u << 15;
        private const uint HalfInterruptEnable = 1u << 14, DoneInterruptEnable = 1u << 15;
        private readonly IMachine machine;
        private readonly YuntuIPC clocks;
        private readonly YuntuPowerController power;
        private readonly int clockIndex;
        private readonly YuntuCycleTimer channelWaitTimer;
        private readonly YuntuCycleTimer busWaitTimer;
        private readonly uint[][] channels = new uint[ChannelCount][];
        private readonly byte[] transferBuffer = new byte[MaxBurstSize];
        private readonly uint[] nextDescriptor = new uint[DescriptorSize / sizeof(uint)];
        private readonly byte[] mux = new byte[ChannelCount];
        private readonly bool[] requests = new bool[128];
        private readonly Action[] requestCompleted = new Action[128];
        // Elapsed CORE_CLK cycles and deadlines use CoreCycleUnit even when the source changes.
        private readonly UInt128[] channelDeadlines = new UInt128[ChannelCount];
        private uint control, complete, halfComplete, errors, errorEnable, lastError, requestEnable, start, loopLinks, done;
        private uint pulseRequests, reloadWait, repeatWait, linkWait, yieldedSelfLinks, pendingCancel;
        private uint releasedWaits, completedThisPass;
        private UInt128 arbitrationClock, busDeadline, coreProgressPerNanosecond;
        private ulong clockFrequency, arbitrationClockUpdatedAt, carrierScale = YuntuSystemClock.CoreDividerScale;
        private TransferState transfer;
        private int activeChannel, activeRequestSource;
        private bool servicing, debugHalted, waitingForBus, completingBusWait;
    }
}
