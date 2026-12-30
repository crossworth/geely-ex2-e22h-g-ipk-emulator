using System;
using System.Collections.Generic;
using System.Numerics;
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.DMA;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Timers
{
    public sealed class YuntuEnhancedTimer : IDoubleWordPeripheral, IKnownSize, IGPIOReceiver, INumberedGPIOOutput
    {
        public YuntuEnhancedTimer(IMachine machine, YuntuIPC clocks, int clockIndex,
            YuntuDMA dma, int dmaRequest, bool separateDmaChannels = false, bool wideCounter = false,
            bool quadratureDecoder = false, bool mirrorOddOutputReadback = false)
        {
            this.machine = machine;
            this.clocks = clocks;
            this.clockIndex = clockIndex;
            this.dma = dma;
            this.dmaRequest = dmaRequest;
            this.separateDmaChannels = separateDmaChannels;
            this.mirrorOddOutputReadback = mirrorOddOutputReadback;
            counterMask = wideCounter ? uint.MaxValue : ushort.MaxValue;
            var channelIrqs = new Dictionary<int, IGPIO>();
            for(var pair = 0; pair < ChannelCount / 2; pair++)
            {
                channelIrqs.Add(pair, new GPIO());
            }
            Connections = channelIrqs;
            timer = new YuntuCycleTimer(machine.ClockSource, this, "counter", (ulong)counterMask + 1);
            timer.LimitReached += OnCounterExpiry;
            initialPulse = CreatePulseTimer("init trigger", InitTrigger);
            matchPulse = CreatePulseTimer("external trigger", ExtTrigger);
            fault = new YuntuETMRFault(machine, this);
            fault.Changed += FaultChanged;
            pairedPwm = new YuntuETMRDeadTime(machine, this, PwmDeadTime);
            pairedPwm.DelayedOutputChanged += PairedOutputChanged;
            dither = new YuntuETMRDither(ReadEdgeDitherConfig);
            if(quadratureDecoder)
            {
                quadrature = new YuntuETMRQuadrature(machine, this);
                quadrature.Overflowed += UpdateInterrupt;
            }
            clocks.Connect(clockIndex, UpdateClock, Reset);
            Reset();
        }

        public long Size => 0x268;
        public GPIO IRQ { get; } = new GPIO();
        public GPIO FaultIRQ { get; } = new GPIO();
        public IReadOnlyDictionary<int, IGPIO> Connections { get; }
        public GPIO InitTrigger { get; } = new GPIO();
        public GPIO ExtTrigger { get; } = new GPIO();
        public GPIO GlobalBase { get; } = new GPIO();
        public event Action<int, byte> DutyChanged;
        public event Action<int, bool?> PadOutputChanged;

        public bool? GetPadOutput(int channel) => PadOutput(channel, Count());

        public void SetOutputRouted(int channel, bool routed)
        {
            var bit = 1u << channel;
            if(((routedOutputs & bit) != 0) == routed)
            {
                return;
            }
            SyncTime();
            var count = Count();
            routedOutputs = routed ? routedOutputs | bit : routedOutputs & ~bit;
            if((pwmChannels & bit) != 0 && !IsPairedPwm(channel))
            {
                Schedule(count);
            }
            PublishPadOutputs(count);
        }

        public void Reset()
        {
            resetGeneration++;
            timer.Reset();
            counterReloadedAt = machine.ClockSource.CurrentValue.Ticks;
            initialPulse.Reset();
            matchPulse.Reset();
            Array.Clear(registers, 0, registers.Length);
            Array.Clear(buffered, 0, buffered.Length);
            registers[Modulus / 4] = buffered[Modulus / 4] = counterMask;
            // The DFP's MID description specifies a different reset value for 16-bit instances.
            registers[Middle / 4] = buffered[Middle / 4] = counterMask == uint.MaxValue ? ushort.MaxValue : byte.MaxValue;
            quadrature?.Reset();
            fault.Reset();
            pairedPwm.Reset();
            dither.Reset();
            faultRecovery = 0;
            end = (ulong)counterMask + 1;
            intervalStart = 0;
            fastBusDivider = 1;
            counterCyclesPerTick = 1;
            ticksAtStart = 0;
            batchedPeriod = 0;
            atMatch = false;
            modulusWrapPending = false;
            triggerLevels = 0;
            channelTriggers = 0;
            clockInputPhase = 0;
            compareChannels = channelOutputLatch = dmaChannels = pwmChannels = pwmInitialHolds = 0;
            ResetCaptureInputs();
            reloadCycles = 0;
            initialTriggerCycles = matchTriggerCycles = 0;
            UpdateInterrupt();
            InitTrigger.Unset();
            ExtTrigger.Unset();
            GlobalBase.Unset();
            UpdateClock();
        }

        public void SynchronizeTimedAccesses()
        {
            if(machine["sysbus.cpu"] is YuntuCortexM { SupportsMMIOPrefixSync: true })
            {
                return;
            }
            var bus = machine.SystemBus;
            foreach(var point in machine.GetPeripheralRegistrationPoints(bus, this))
            {
                if(point is BusRangeRegistration region && region.Offset == 0)
                {
                    bus.AddWatchpointHook(region.Range.StartAddress + Control, SysbusAccessWidth.DoubleWord, Access.Write, YuntuCortexM.BeforeTimedAccess);
                    bus.AddWatchpointHook(region.Range.StartAddress + Sync, SysbusAccessWidth.DoubleWord, Access.Write, YuntuCortexM.BeforeTimedAccess);
                    bus.AddWatchpointHook(region.Range.StartAddress + ChannelMask, SysbusAccessWidth.DoubleWord, Access.Write, YuntuCortexM.BeforeTimedAccess);
                    for(var channel = 0; channel < ChannelCount; channel++)
                    {
                        var address = region.Range.StartAddress + (ulong)(ChannelBase + channel * ChannelStride);
                        bus.AddWatchpointHook(address + 4, SysbusAccessWidth.DoubleWord, Access.Write, YuntuCortexM.BeforeTimedAccess);
                        bus.AddWatchpointHook(address + 8, SysbusAccessWidth.DoubleWord, Access.Write, YuntuCortexM.BeforeTimedAccess);
                    }
                    bus.AddWatchpointHook(region.Range.StartAddress + Counter, SysbusAccessWidth.DoubleWord, Access.Read, YuntuCortexM.BeforeTimedAccess);
                    bus.AddWatchpointHook(region.Range.StartAddress + Status, SysbusAccessWidth.DoubleWord, Access.Read, YuntuCortexM.BeforeTimedAccess);
                }
            }
        }

        public uint ReadDoubleWord(long offset)
        {
            if(!IsRegister(offset))
            {
                return 0;
            }
            var nativeTimeSynchronized = (offset is Counter or Status) && SyncNativeTime() != null;
            clocks.CheckGuestBusClockAccess(this, clockIndex);
            if((offset is Status or QuadratureCount or Counter or IoStatus) && !nativeTimeSynchronized)
            {
                SyncTime();
            }
            switch(offset)
            {
                case Status: return StatusValue;
                case QuadratureCount: return quadrature?.Position ?? 0;
                case QuadratureControl: return quadrature?.Control ?? 0;
                case QuadratureInitial: return quadrature?.Initial ?? 0;
                case QuadratureModulus: return quadrature?.Modulus ?? 0;
                case FaultControl: return fault.Control;
            }
            if(offset == Counter || offset == IoStatus)
            {
                var count = Count();
                if(offset == Counter)
                {
                    return count;
                }
                var levels = ((quadrature?.Phases ?? 0) << 24) | (fault.Inputs << 16);
                for(var channel = 0; channel < ChannelCount; channel++)
                {
                    if(OutputHigh(channel, count))
                    {
                        levels |= 1u << channel;
                    }
                }
                if(mirrorOddOutputReadback)
                {
                    // E503002 aliases only the IOSTS bits of odd channels in output mode.
                    var mirrored = (pwmChannels | compareChannels) & OddChannels;
                    levels = (levels & ~mirrored) | ((levels << 1) & mirrored);
                }
                return levels;
            }
            return registers[offset / 4];
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            if(!IsRegister(offset))
            {
                return;
            }
            var isCompare = IsCompare(offset);
            var timedCpu = offset is Control or Sync or ChannelMask || isCompare ? SyncNativeTime() : null;
            if(clocks.IsResetAsserted(clockIndex))
            {
                return;
            }
            clocks.CheckGuestBusClockAccess(this, clockIndex);
            if(timedCpu == null)
            {
                SyncTime();
            }
            EndOverflowBatch();
            var deadlineChanged = false;
            switch(offset)
            {
                case Status:
                    registers[Status / 4] &= ~value;
                    if((value & FaultFlags) != 0)
                    {
                        fault.Acknowledge((value & FaultFlags) >> 8);
                    }
                    if((value & QuadratureOverflow) != 0)
                    {
                        quadrature?.ClearOverflow();
                    }
                    UpdateInterrupt();
                    return;
                case IoStatus:
                case QuadratureCount:
                    return;
                case QuadratureControl:
                    if(quadrature == null)
                    {
                        return;
                    }
                    var previousMode = QuadratureEnabled;
                    quadrature.Control = value;
                    if(previousMode != QuadratureEnabled)
                    {
                        UpdateCounterClock();
                        ResetCaptureInputs();
                        fault.SetFunctional(!QuadratureEnabled);
                        if(QuadratureEnabled)
                        {
                            StopTriggerOutputs();
                        }
                        UpdateInterrupt();
                    }
                    break;
                case QuadratureInitial:
                    if(quadrature != null)
                    {
                        quadrature.Initial = value & ushort.MaxValue;
                    }
                    return;
                case QuadratureModulus:
                    if(quadrature != null)
                    {
                        quadrature.Modulus = value & ushort.MaxValue;
                    }
                    return;
                case Counter:
                    var useInitial = Enabled || (registers[Sync / 4] & CounterInit) != 0;
                    var nextCount = useInitial ? registers[Initial / 4] : value & counterMask;
                    Schedule(nextCount);
                    counterReloadedAt = machine.ClockSource.CurrentValue.Ticks;
                    UpdatePwmOutputs(nextCount);
                    PublishDuty();
                    return;
                case Control:
                    var wasEnabled = Enabled;
                    var count = Count();
                    var previousControl = registers[Control / 4];
                    value &= ControlMask;
                    registers[Control / 4] = value;
                    if(!wasEnabled && Enabled && (registers[Sync / 4] & CounterInit) != 0)
                    {
                        count = registers[Initial / 4];
                    }
                    if(((previousControl ^ value) & (Enable | ExternalClock | ClockPrescale)) != 0)
                    {
                        clockInputPhase = 0;
                    }
                    if(((previousControl ^ value) & (Enable | DitherModeMask)) != 0)
                    {
                        dither.Reset();
                        if(Enabled)
                        {
                            BeginDitherCycle();
                        }
                    }
                    Schedule(count, restartPrescaler: ((previousControl ^ value) & (ExternalClock | ClockPrescale)) != 0);
                    UpdateCounterClock();
                    if(wasEnabled != Enabled)
                    {
                        ResetCaptureInputs();
                    }
                    if(!Enabled)
                    {
                        StopTriggerOutputs();
                    }
                    deadlineChanged = previousControl != value;
                    break;
                case Sync:
                    var position = Count();
                    var hadMidpointEvent = HasMidpointEvent;
                    var hadModulusLoadEvent = HasModulusLoadEvent;
                    var pending = (registers[Sync / 4] | value) & LoadReady;
                    registers[Sync / 4] = value & SyncConfigurationMask;
                    if((value & ClearLoad) != 0)
                    {
                        reloadCycles = 0;
                    }
                    else
                    {
                        registers[Sync / 4] |= pending;
                    }
                    var synchronized = (value & SoftwareTrigger) != 0 && clockRunning &&
                        Synchronize(LoadEvent.Software, ref position);
                    var rescheduled = synchronized || hadMidpointEvent != HasMidpointEvent || hadModulusLoadEvent != HasModulusLoadEvent;
                    if(rescheduled)
                    {
                        Schedule(position);
                    }
                    var globalBaseLevel = (value & GlobalBaseEnable) != 0;
                    deadlineChanged = rescheduled || GlobalBase.IsSet != globalBaseLevel;
                    GlobalBase.Set(globalBaseLevel);
                    break;
                case OutputTrigger:
                    var outputCount = Count();
                    var previousTrigger = registers[OutputTrigger / 4];
                    registers[OutputTrigger / 4] = value & OutputTriggerMask;
                    if((previousTrigger & (TriggerPwm | TriggerFrequency | 7u)) !=
                       (value & (TriggerPwm | TriggerFrequency | 7u)))
                    {
                        initialTriggerCycles = matchTriggerCycles = 0;
                    }
                    if(((previousTrigger ^ value) & TriggerPwm) != 0)
                    {
                        StopTriggerOutputs();
                    }
                    Schedule(outputCount);
                    break;
                case InterruptEnable:
                    registers[InterruptEnable / 4] = value & InterruptEnableMask;
                    UpdateInterrupt();
                    return;
                case ChannelInitial:
                case ChannelSoftwareValue:
                    registers[offset / 4] = value & byte.MaxValue;
                    break;
                case FaultControl:
                    fault.Control = value;
                    return;
                case ChannelFaultValue:
                    registers[ChannelFaultValue / 4] = value & ushort.MaxValue;
                    break;
                case ChannelMask:
                    value &= ChannelMaskFields;
                    buffered[ChannelMask / 4] = value;
                    if(Enabled && (RegisterLoad != 0 || MaskLoad != 0))
                    {
                        return;
                    }
                    var previousMask = registers[ChannelMask / 4];
                    registers[ChannelMask / 4] = value;
                    if(UsesPwmTrigger || RoutedPwmChannels != 0)
                    {
                        Schedule(Count());
                        deadlineChanged = previousMask != value;
                    }
                    break;
                case DitherModulus:
                    registers[DitherModulus / 4] = value & DitherConfigurationMask;
                    return;
                default:
                    var index = offset / 4;
                    var rescheduleChannel = false;
                    var channelControl = IsChannelControl(offset);
                    if(IsCaptureResult(offset))
                    {
                        return;
                    }
                    if(offset >= ChannelBase && (offset & (ChannelStride - 1)) == ChannelDitherValue)
                    {
                        registers[index] = value & DitherConfigurationMask;
                        return;
                    }
                    if(offset >= ChannelBase && (offset & (ChannelStride - 1)) == ChannelDeadTime)
                    {
                        value &= ushort.MaxValue;
                    }
                    if(offset == Initial || offset == Modulus || offset == Middle || isCompare)
                    {
                        value &= counterMask;
                        buffered[index] = value;
                        if(Enabled && RegisterLoad != 0 &&
                           (!isCompare || (registers[(offset & ~0x3fL) / 4] & ChannelLoad) != 0))
                        {
                            return;
                        }
                    }
                    if(channelControl)
                    {
                        value &= ChannelControlMask;
                        var channelNumber = (int)((offset - ChannelBase) / ChannelStride);
                        var channel = 1u << channelNumber;
                        var mode = value & ChannelMode;
                        var previous = registers[index];
                        var triggered = (mode == PwmMode || mode == CompareMode) &&
                            (value & (TriggerValue0 | TriggerValue1)) != 0;
                        var previousEvents = channelTriggers | compareChannels | RoutedPwmChannels | pwmInitialHolds;
                        channelTriggers = triggered ? channelTriggers | channel : channelTriggers & ~channel;
                        compareChannels = mode == CompareMode ? compareChannels | channel : compareChannels & ~channel;
                        pwmChannels = mode == PwmMode ? pwmChannels | channel : pwmChannels & ~channel;
                        var dmaEnabled = (mode == CompareMode || mode == CaptureMode) && (value & ChannelDma) != 0;
                        dmaChannels = dmaEnabled ? dmaChannels | channel : dmaChannels & ~channel;
                        var holdsPwmInitial = mode == PwmMode && (value & PwmSourceMask) != SoftwarePwm;
                        if(!holdsPwmInitial)
                        {
                            pwmInitialHolds &= ~channel;
                        }
                        if(((previous ^ value) & CaptureConfiguration) != 0)
                        {
                            ResetCaptureInput(channelNumber);
                        }
                        if((value & ChannelOutputInit) != 0)
                        {
                            channelOutputLatch = (channelOutputLatch & ~channel) | (registers[ChannelInitial / 4] & channel);
                            if(holdsPwmInitial && !IsPairedPwm(channelNumber))
                            {
                                pwmInitialHolds |= channel;
                            }
                            value &= ~ChannelOutputInit;
                        }
                        rescheduleChannel = UsesPwmTrigger ||
                            ((previousEvents | channelTriggers | compareChannels | RoutedPwmChannels | pwmInitialHolds) & channel) != 0;
                    }
                    var compareChanged = isCompare && registers[index] != value;
                    registers[index] = value;
                    if(channelControl)
                    {
                        UpdateInterrupt();
                    }
                    if(offset == Modulus || offset == Middle || rescheduleChannel ||
                       ((offset == Initial || isCompare) && (HasOutputMatches || RoutedPwmChannels != 0)))
                    {
                        Schedule(Count());
                        deadlineChanged = compareChanged;
                    }
                    break;
            }
            UpdatePwmOutputs(Count());
            PublishDuty();
            if(deadlineChanged)
            {
                // A new deadline must be visible when the guest instruction retires, including after all STM beats.
                timedCpu?.RequestTranslationBlockRestart(quiet: true);
            }
        }

        public void OnGPIO(int number, bool value)
        {
            if(number == DebugHaltInput)
            {
                debugHalted = value;
                UpdateCounterClock();
                PublishDuty();
                return;
            }
            if(number == GlobalBaseInput)
            {
                globalBase = value;
                UpdateCounterClock();
                PublishDuty();
                return;
            }
            if(number < 0 || number > 2)
            {
                return;
            }
            var bit = 1u << number;
            var rising = value && (triggerLevels & bit) == 0;
            triggerLevels = value ? triggerLevels | bit : triggerLevels & ~bit;
            if(!rising || !clockRunning || QuadratureEnabled ||
               (registers[Sync / 4] & (TriggerEnable << number)) == 0)
            {
                return;
            }
            var position = Count();
            if(Synchronize(LoadEvent.Hardware, ref position))
            {
                Schedule(position);
                UpdatePwmOutputs(position);
                PublishDuty();
            }
        }

        public void ClockInputEdge()
        {
            machine.ClockSource.ExecuteInLock(() =>
            {
                if(!CounterRunning || InternalClock || ++clockInputPhase < Prescaler)
                {
                    return;
                }
                clockInputPhase = 0;
                if(timer.Value <= 1)
                {
                    timer.ResetValue();
                    Advance();
                }
                else
                {
                    timer.Value--;
                }
                PublishDuty();
            });
        }

        public void SetQuadraturePhase(int phase, bool high)
        {
            if((uint)phase >= 2)
            {
                throw new ArgumentOutOfRangeException(nameof(phase));
            }
            quadrature?.SetPhase(phase, high);
        }

        public void SetFaultInput(int input, bool high)
        {
            if((uint)input >= 4)
            {
                throw new ArgumentOutOfRangeException(nameof(input));
            }
            fault.SetInput(input, high);
        }

        private void SyncTime()
        {
            if(machine.GetSystemBus(this).TryGetCurrentCPU(out var cpu))
            {
                cpu.SyncTime();
            }
        }

        private YuntuCortexM SyncNativeTime()
        {
            var bus = machine.GetSystemBus(this);
            return bus.TryGetTransactionInitiator(out var initiator)
                && initiator is YuntuCortexM { SupportsMMIOPrefixSync: true } cpu
                && cpu.TrySyncTimeBeforeTimedMMIO() ? cpu : null;
        }

        private bool Enabled => (registers[Control / 4] & Enable) != 0;
        private uint DitherMode => (registers[Control / 4] & DitherModeMask) >> 2;
        private bool QuadratureEnabled => quadrature?.Enabled == true;
        private bool TimerEnabled => Enabled && !QuadratureEnabled;
        private bool CounterRunning => TimerEnabled && clockRunning &&
            (globalBase || (registers[Control / 4] & GlobalEnable) == 0) &&
            (!debugHalted || (registers[Control / 4] & DebugDisable) != 0);
        private uint StatusValue => registers[Status / 4] |
            (fault.Flags << 8) |
            (quadrature?.Overflow == true ? QuadratureOverflow : 0) |
            (quadrature?.CountingDown == true ? QuadratureDirection : 0);
        private bool InternalClock => (registers[Control / 4] & ExternalClock) == 0;
        private uint Prescaler => ((registers[Control / 4] & ClockPrescale) >> 8) + 1;
        private uint RegisterLoad => (registers[Sync / 4] >> 6) & 3;
        private uint CounterLoad => (registers[Sync / 4] >> 10) & 3;
        private uint MaskLoad => (registers[Sync / 4] >> 14) & 3;
        private bool HasMidpointEvent => CounterLoad == 1 ||
            ((registers[Sync / 4] & LoadReady) != 0 && (RegisterLoad == 2 || MaskLoad == 2));
        private bool HasModulusLoadEvent => (registers[Sync / 4] & LoadReady) != 0 &&
            (RegisterLoad == 1 || MaskLoad == 1);
        private bool UsesPwmTrigger => (registers[OutputTrigger / 4] & TriggerPwm) != 0;
        private uint Count()
        {
            var remaining = timer.Value;
            if(counterCyclesPerTick != 1)
            {
                remaining = (remaining + counterCyclesPerTick - 1) / counterCyclesPerTick;
            }
            if(batchedPeriod != 0)
            {
                remaining = (remaining - 1) % batchedPeriod + 1;
            }
            return (uint)(end - remaining) & counterMask;
        }
        private ulong ElapsedTicks() => ticksAtStart + ElapsedSourceCycles() / counterCyclesPerTick;

        private ulong ElapsedSourceCycles()
        {
            var remaining = timer.GetValueAndLimit(out var limit);
            return limit - remaining;
        }

        private void UpdateClock()
        {
            var (sourceFrequency, divider) = clocks.FastBusClock(clockIndex);
            var previousDivider = fastBusDivider;
            if(InternalClock && divider != previousDivider)
            {
                Schedule(Count(), newBusDivider: divider);
            }
            else
            {
                EndOverflowBatch();
            }
            fastBusDivider = divider;
            var wasRunning = clockRunning;
            clockRunning = sourceFrequency != 0;
            quadrature?.SetClock(sourceFrequency, divider);
            fault.SetClock(sourceFrequency, divider);
            pairedPwm.SetClock(sourceFrequency, divider);
            if(!clockRunning)
            {
                StopTriggerOutputs();
            }
            else
            {
                if(timer.Frequency != sourceFrequency)
                {
                    timer.SetFrequency(sourceFrequency);
                }
                UpdatePulseClock(initialPulse, sourceFrequency, previousDivider);
                UpdatePulseClock(matchPulse, sourceFrequency, previousDivider);
            }
            if(wasRunning != clockRunning)
            {
                ResetCaptureInputs();
            }
            UpdateCaptureClock(sourceFrequency, divider);
            UpdateCounterClock();
            UpdatePwmOutputs(Count());
            PublishDuty();
        }

        private void UpdateCounterClock() => timer.Enabled = CounterRunning && InternalClock;

        private void Schedule(uint count, uint? newBusDivider = null, bool restartPrescaler = false)
        {
            var elapsedCycles = ElapsedSourceCycles();
            ticksAtStart += elapsedCycles / counterCyclesPerTick;
            var phase = elapsedCycles % counterCyclesPerTick;
            var divider = newBusDivider ?? fastBusDivider;
            if(restartPrescaler)
            {
                phase = 0;
                timer.RestartPhase();
            }
            else if(newBusDivider.HasValue)
            {
                // Keep the bus cycles the eTMR prescaler has already seen.
                phase = phase / fastBusDivider * divider;
                timer.RestartPhase();
            }
            counterCyclesPerTick = InternalClock ? (ulong)divider * Prescaler : 1;
            modulusWrapPending &= count == intervalStart;
            ScheduleInterval(count, 0, phase);
        }

        private void ScheduleInterval(uint count, ulong expiredInterval, ulong phase = 0)
        {
            batchedPeriod = 0;
            var modulus = ActiveModulus;
            var lastCount = count <= modulus ? modulus : counterMask;
            // Loading a new MOD changes the register on the match tick. The old
            // period still wraps after that tick, even if the new MOD is higher.
            var wrap = (ulong)(modulusWrapPending ? count : lastCount) + 1;
            end = NextMatch(count, wrap);
            atMatch = end != wrap;
            intervalStart = count;
            var interval = end - intervalStart;
            // LimitTimer has already reloaded the elapsed interval before calling Advance.
            if(interval != expiredInterval)
            {
                timer.SetNextInterval(interval * counterCyclesPerTick, phase);
            }
        }

        private void OnCounterExpiry()
        {
            // A reset or CNT write in an earlier callback replaces the interval, but
            // the clock source may already have queued this periodic timer's old wrap.
            if(counterReloadedAt != machine.ClockSource.CurrentValue.Ticks)
            {
                Advance();
            }
        }

        private void Advance()
        {
            if(batchedPeriod != 0)
            {
                ticksAtStart += batchedPeriod * OverflowBatchSize;
                return;
            }
            var previousStart = intervalStart;
            var previousLimit = end - previousStart;
            ticksAtStart += previousLimit;
            if(atMatch)
            {
                var position = (uint)end;
                var matches = TriggerMatches(position);
                var compareEvents = ApplyComparisons(position);
                var released = EndPwmInitializationAtMatch(position);
                var recovered = RecoverFault(position);
                var changed = SynchronizeCounterMatches(ref position);
                ScheduleInterval(position, previousLimit);
                if(!DriveTriggerOutputs(matches, position))
                {
                    return;
                }
                DispatchChannelEvents(compareEvents);
                if(changed || recovered || released)
                {
                    PublishDuty();
                }
                return;
            }
            registers[Status / 4] |= Overflow;
            var wrappingAfterReload = modulusWrapPending;
            modulusWrapPending = false;
            var initial = registers[Initial / 4];
            var ditherChanged = BeginDitherCycle();
            var initialMatches = TriggerMatches(initial);
            var initialComparisons = ApplyComparisons(initial);
            var pwmInitializationEnded = EndPwmInitializationAtMatch(initial);
            var recoveredAtInitial = RecoverFault(initial);
            var reloaded = SynchronizeCounterMatches(ref initial);
            if(wrappingAfterReload || reloaded || ditherChanged || previousStart != initial ||
                HasMidpointEvent || HasModulusLoadEvent || HasOutputMatches || faultRecovery != 0)
            {
                ScheduleInterval(initial, previousLimit);
            }
            // With a whole period scheduled as one interval, there are no intervening pad edges.
            var publishPads = previousStart != initial || reloaded || ditherChanged || recoveredAtInitial ||
                pwmInitializationEnded || initialComparisons != 0 || PwmPairMask != 0;
            if(!DriveTriggerOutputs(initialMatches, initial, publishPads))
            {
                return;
            }
            UpdateInterrupt();
            DispatchChannelDma(initialComparisons);
            if(reloaded || ditherChanged || recoveredAtInitial || pwmInitializationEnded)
            {
                PublishDuty();
            }
            if(previousStart == initial && !reloaded && !ditherChanged && !recoveredAtInitial)
            {
                TryBatchOverflows(initial);
            }
        }

        private void TryBatchOverflows(uint initial)
        {
            // The first wrap has set the sticky flag. Batch later wraps only when they
            // cannot reload state, drive an output edge, or round the counter clock.
            if(!CounterRunning || !InternalClock || HasOutputMatches || HasMidpointEvent ||
                faultRecovery != 0 || (DitherMode != 0 && pwmChannels != 0) || (registers[Sync / 4] & LoadReady) != 0 ||
                (registers[Status / 4] & Overflow) == 0 || initial != registers[Initial / 4] ||
                end != (ulong)ActiveModulus + 1)
            {
                return;
            }
            var channels = RoutedPwmChannels & ~registers[ChannelMask / 4];
            while(channels != 0)
            {
                var channel = BitOperations.TrailingZeroCount(channels);
                channels &= channels - 1;
                if(!UsesSoftwarePwm(channel) &&
                    registers[ChannelRegister(channel) + 1] != ActiveValue1(channel))
                {
                    return;
                }
            }
            var period = end - initial;
            var periodCycles = period * counterCyclesPerTick;
            if(periodCycles > ulong.MaxValue / TimeInterval.TicksPerSecond)
            {
                return;
            }
            var frequency = timer.Frequency;
            var scaled = periodCycles * TimeInterval.TicksPerSecond;
            if(scaled % frequency != 0 || scaled / frequency > uint.MaxValue / OverflowBatchSize)
            {
                return;
            }
            batchedPeriod = period;
            timer.SetNextInterval(periodCycles * OverflowBatchSize);
        }

        private void EndOverflowBatch()
        {
            if(batchedPeriod != 0)
            {
                Schedule(Count());
            }
        }

        private bool BeginDitherCycle()
        {
            var mode = DitherMode;
            if(mode == 0)
            {
                return false;
            }
            if(pwmChannels != 0)
            {
                return dither.BeginCycle(mode, registers[DitherModulus / 4]);
            }
            // DITHMD applies to PWM operation. Close the current period before dropping its offset.
            var periodChanged = dither.PeriodOffset != 0;
            dither.Reset();
            return periodChanged;
        }

        private uint ReadEdgeDitherConfig(int channel) => registers[ChannelRegister(channel) + ChannelDitherValue / 4];
        private uint ActiveModulus => AddDitherOffset(registers[Modulus / 4], dither.PeriodOffset);

        private uint ActiveValue1(int channel)
        {
            var index = ChannelRegister(channel);
            var value = registers[index + 2];
            return (registers[index] & ChannelMode) == PwmMode ? AddDitherOffset(value, dither.EdgeOffset(channel)) : value;
        }

        private uint AddDitherOffset(uint value, uint offset) =>
            offset == 0 ? value : (uint)Math.Min((ulong)value + offset, counterMask);

        private uint RoutedPwmChannels => routedOutputs & pwmChannels;
        private bool HasOutputMatches => UsesPwmTrigger || (registers[OutputTrigger / 4] & 7u) != 0 ||
            (channelTriggers | compareChannels | PwmPairMask | pwmInitialHolds) != 0;

        private ulong NextMatch(uint count, ulong next)
        {
            var output = registers[OutputTrigger / 4];
            var pwmOutputs = RoutedPwmChannels | pwmInitialHolds;
            if(HasMidpointEvent || faultRecovery == 1 || (!UsesPwmTrigger && (output & TriggerMiddle) != 0))
            {
                IncludeMatch(registers[Middle / 4], count, ref next);
            }
            if(faultRecovery == 2 || HasModulusLoadEvent)
            {
                IncludeMatch(ActiveModulus, count, ref next);
            }
            if(UsesPwmTrigger)
            {
                pwmOutputs |= 1u << (int)((output >> 8) & 7);
            }
            else
            {
                if((output & TriggerModulus) != 0)
                {
                    IncludeMatch(ActiveModulus, count, ref next);
                }
                if((output & TriggerInitial) != 0)
                {
                    IncludeMatch(registers[Initial / 4], count, ref next);
                }
            }
            while(pwmOutputs != 0)
            {
                var channel = BitOperations.TrailingZeroCount(pwmOutputs);
                pwmOutputs &= pwmOutputs - 1;
                var holdsInitial = (pwmInitialHolds & (1u << channel)) != 0;
                if(holdsInitial || (!IsPairedPwm(channel) && !IsMasked(channel)))
                {
                    IncludePwmMatches(channel, count, ref next, includeCoincidentEdges: holdsInitial);
                }
            }
            var pairs = PwmPairMask;
            for(var pair = 0; pairs >> pair != 0; pair++)
            {
                if((pairs & (1u << pair)) == 0)
                {
                    continue;
                }
                var even = pair * 2;
                IncludePwmMatches(even, count, ref next);
                if(!IsComplementaryPwm(even) || IsDoubleSwitchPwm(even))
                {
                    IncludePwmMatches(even + 1, count, ref next);
                }
            }
            var selected = compareChannels | (UsesPwmTrigger ? 0 : channelTriggers);
            for(var channel = 0; selected >> channel != 0; channel++)
            {
                var bit = 1u << channel;
                if((selected & bit) == 0)
                {
                    continue;
                }
                var index = (ChannelBase + channel * ChannelStride) / 4;
                var control = registers[index];
                if((compareChannels & bit) != 0 || (control & TriggerValue0) != 0)
                {
                    IncludeMatch(registers[index + 1], count, ref next);
                }
                if((compareChannels & bit) != 0 || (control & TriggerValue1) != 0)
                {
                    IncludeMatch(ActiveValue1(channel), count, ref next);
                }
            }
            return next;
        }

        private static void IncludeMatch(uint match, uint count, ref ulong next)
        {
            if(count < match && match < next)
            {
                next = match;
            }
        }

        private void IncludePwmMatches(int channel, uint count, ref ulong next, bool includeCoincidentEdges = false)
        {
            if(PwmEdges(channel, out var first, out var second, out _) &&
                (first != second || includeCoincidentEdges) && !UsesSoftwarePwm(channel))
            {
                IncludeMatch(first, count, ref next);
                IncludeMatch(second, count, ref next);
            }
        }

        private uint TriggerMatches(uint count)
        {
            if(!HasOutputMatches || UsesPwmTrigger)
            {
                return 0;
            }
            var value = registers[OutputTrigger / 4];
            var matches = count == registers[Initial / 4] ? value & TriggerInitial : 0;
            if(count == registers[Middle / 4])
            {
                matches |= value & TriggerMiddle;
            }
            if(count == ActiveModulus)
            {
                matches |= value & TriggerModulus;
            }
            for(var channel = 0; channelTriggers >> channel != 0; channel++)
            {
                if((channelTriggers & (1u << channel)) == 0)
                {
                    continue;
                }
                var index = (ChannelBase + channel * ChannelStride) / 4;
                var control = registers[index];
                if(((control & TriggerValue0) != 0 && count == registers[index + 1]) ||
                   ((control & TriggerValue1) != 0 && count == ActiveValue1(channel)))
                {
                    matches |= TriggerChannel;
                }
            }
            return matches;
        }

        private YuntuCycleTimer CreatePulseTimer(string name, GPIO output)
        {
            var pulse = new YuntuCycleTimer(machine.ClockSource, this, name, limit: 1, workMode: WorkMode.OneShot);
            pulse.LimitReached += () =>
            {
                // A match on the same tick can extend the pulse or hand the output to PWM.
                if(!pulse.Enabled && !UsesPwmTrigger)
                {
                    output.Unset();
                }
            };
            return pulse;
        }

        private void UpdatePulseClock(YuntuCycleTimer pulse, ulong sourceFrequency, uint previousDivider)
        {
            if(fastBusDivider != previousDivider && pulse.Enabled)
            {
                var remainingBusCycles = (pulse.Value + previousDivider - 1) / previousDivider;
                pulse.RestartPhase();
                pulse.SetNextInterval(remainingBusCycles * fastBusDivider);
            }
            if(pulse.Frequency != sourceFrequency)
            {
                pulse.SetFrequency(sourceFrequency);
            }
        }

        private bool DriveTriggerOutputs(uint matches, uint count, bool publishPads = true)
        {
            // A routed pad or trigger can reset the peripheral while the current match is being published.
            var generation = resetGeneration;
            UpdatePwmOutputs(count, publishPads, counterEdge: true);
            if(generation != resetGeneration)
            {
                return false;
            }
            if(matches == 0 || UsesPwmTrigger)
            {
                return true;
            }
            var configuration = registers[OutputTrigger / 4];
            var width = ((configuration >> 16) & 0xff) + 1;
            var frequency = (configuration >> 12) & 0xf;
            if((matches & TriggerInitial) != 0)
            {
                SendPulse(InitTrigger, initialPulse, width, frequency, ref initialTriggerCycles);
            }
            if(generation == resetGeneration && (matches & (TriggerChannel | TriggerMiddle | TriggerModulus)) != 0)
            {
                SendPulse(ExtTrigger, matchPulse, width, frequency, ref matchTriggerCycles);
            }
            return generation == resetGeneration;
        }

        private void SendPulse(GPIO output, YuntuCycleTimer pulse, uint width, uint frequency, ref uint cycles)
        {
            if(cycles++ < frequency)
            {
                return;
            }
            cycles = 0;
            var duration = (ulong)width * fastBusDivider;
            // An internal match can be delivered on a nanosecond after its source-clock edge.
            var offset = InternalClock ? timer.CycleOffset : 0;
            if(offset != 0)
            {
                pulse.StartOneShot(duration, offset);
            }
            else
            {
                pulse.StartOneShot(duration);
            }
            output.Set();
        }

        private void UpdatePwmTrigger(uint count)
        {
            if(UsesPwmTrigger)
            {
                var channel = (int)((registers[OutputTrigger / 4] >> 8) & 7);
                ExtTrigger.Set(clockRunning &&
                    PwmEdges(channel, out _, out _, out _) && OutputHigh(channel, count));
            }
        }

        private void StopTriggerOutputs()
        {
            initialPulse.Enabled = matchPulse.Enabled = false;
            InitTrigger.Unset();
            ExtTrigger.Unset();
        }

        private bool SynchronizeCounterMatches(ref uint position)
        {
            // Both comparators see the count at the edge, even when MID reloads the counter.
            var matchCount = position;
            var matchesModulus = matchCount == ActiveModulus;
            var loadedAtMidpoint = matchCount == registers[Middle / 4] && Synchronize(LoadEvent.Midpoint, ref position);
            var loadedAtModulus = matchesModulus && Synchronize(LoadEvent.Modulus, ref position);
            modulusWrapPending = loadedAtModulus && position == matchCount;
            return loadedAtMidpoint || loadedAtModulus;
        }

        private bool Synchronize(LoadEvent source, ref uint position)
        {
            var sync = registers[Sync / 4];
            var loadRegisters = IsLoadEvent(RegisterLoad, sync >> 4, source);
            var loadMask = MaskLoad == 0 ? loadRegisters : IsLoadEvent(MaskLoad, sync >> 12, source);
            var registersLoaded = false;
            if((sync & LoadReady) != 0 && (loadRegisters || loadMask) &&
               reloadCycles++ >= ((sync >> 24) & 0xf))
            {
                reloadCycles = 0;
                if(loadRegisters)
                {
                    ReloadRegisters();
                }
                if(loadMask)
                {
                    registers[ChannelMask / 4] = buffered[ChannelMask / 4];
                }
                registers[Sync / 4] &= ~LoadReady;
                registers[Status / 4] |= Reloaded;
                registersLoaded = true;
            }
            var loadCounter = (CounterLoad == 0 && loadRegisters && registersLoaded) ||
                (CounterLoad == 1 && source == LoadEvent.Midpoint) ||
                (CounterLoad == 2 && IsLoadEvent(3, sync >> 8, source));
            if(loadCounter && source != LoadEvent.Modulus)
            {
                position = registers[Initial / 4];
            }
            return registersLoaded || loadCounter;
        }

        private static bool IsLoadEvent(uint mode, uint triggerSelect, LoadEvent source)
        {
            switch(mode)
            {
                case 1:
                    return source == LoadEvent.Modulus;
                case 2:
                    return source == LoadEvent.Midpoint;
                case 3:
                    return (source == LoadEvent.Software && (triggerSelect & 1) != 0) ||
                        (source == LoadEvent.Hardware && (triggerSelect & 2) != 0);
                default:
                    return false;
            }
        }

        private void ReloadRegisters()
        {
            registers[Initial / 4] = buffered[Initial / 4];
            registers[Modulus / 4] = buffered[Modulus / 4];
            registers[Middle / 4] = buffered[Middle / 4];
            for(var channel = 0; channel < ChannelCount; channel++)
            {
                var control = ChannelBase / 4 + channel * ChannelStride / 4;
                if((registers[control] & ChannelLoad) != 0)
                {
                    registers[control + 1] = buffered[control + 1];
                    registers[control + 2] = buffered[control + 2];
                }
            }
        }

        private uint ApplyComparisons(uint count)
        {
            var matches = 0u;
            for(var channel = 0; compareChannels >> channel != 0; channel++)
            {
                var bit = 1u << channel;
                if((compareChannels & bit) == 0)
                {
                    continue;
                }
                var index = (ChannelBase + channel * ChannelStride) / 4;
                var control = registers[index];
                if(count == registers[index + 1])
                {
                    ApplyCompareOutput(bit, (control >> 12) & 3);
                    matches |= bit;
                }
                if(count == registers[index + 2])
                {
                    ApplyCompareOutput(bit, (control >> 14) & 3);
                    matches |= bit;
                }
            }
            registers[Status / 4] |= matches;
            return matches;
        }

        private void ApplyCompareOutput(uint channel, uint action)
        {
            switch(action)
            {
                case 0: channelOutputLatch &= ~channel; break;
                case 1: channelOutputLatch |= channel; break;
                case 2: channelOutputLatch ^= channel; break;
            }
        }

        private bool EndPwmInitializationAtMatch(uint count)
        {
            // CHINIT applies until a counter match, even when VAL0 and VAL1 coincide.
            var previous = pwmInitialHolds;
            for(var remaining = previous; remaining != 0; remaining &= remaining - 1)
            {
                var channel = BitOperations.TrailingZeroCount(remaining);
                if(count == registers[ChannelRegister(channel) + 1] || count == ActiveValue1(channel))
                {
                    pwmInitialHolds &= ~(1u << channel);
                }
            }
            return previous != pwmInitialHolds;
        }

        private void DispatchChannelEvents(uint matches)
        {
            if(matches == 0)
            {
                return;
            }
            UpdateInterrupt();
            DispatchChannelDma(matches);
        }

        private void DispatchChannelDma(uint matches)
        {
            var dmaEvents = matches & dmaChannels;
            if(separateDmaChannels)
            {
                for(var channel = 0; dmaEvents >> channel != 0; channel++)
                {
                    if((dmaEvents & (1u << channel)) != 0)
                    {
                        dma.PulseRequest(dmaRequest + channel);
                    }
                }
            }
            else if(dmaEvents != 0)
            {
                dma.PulseRequest(dmaRequest);
            }
        }

        public void SetCaptureInput(int channel, bool high)
        {
            if((uint)channel >= ChannelCount)
            {
                throw new ArgumentOutOfRangeException(nameof(channel));
            }
            var bit = 1u << channel;
            if(((captureInputs & bit) != 0) == high)
            {
                return;
            }
            captureInputs ^= bit;
            var control = registers[ChannelRegister(channel)];
            if(!TimerEnabled || !clockRunning || (control & ChannelMode) != CaptureMode)
            {
                ResetCaptureInput(channel);
                return;
            }
            var filter = captureFilters[channel];
            if(filter != null)
            {
                filter.Enabled = false;
            }
            if(((qualifiedInputs & bit) != 0) == high)
            {
                return;
            }
            var filterCycles = ((control >> 20) & 15) * ((control >> 16) & 15);
            if(filterCycles == 0)
            {
                QualifyCaptureInput(channel);
                return;
            }
            if(filter == null)
            {
                filter = new YuntuCycleTimer(machine.ClockSource, this, $"capture filter {channel}",
                    limit: 1, workMode: WorkMode.OneShot);
                filter.SetFrequency(captureClockFrequency);
                filter.LimitReached += () =>
                {
                    // An earlier callback on the same tick may have armed a new filtering interval.
                    if(!captureFilters[channel].Enabled)
                    {
                        QualifyCaptureInput(channel);
                    }
                };
                captureFilters[channel] = filter;
            }
            filter.StartOneShot((ulong)filterCycles * captureClockDivider);
        }

        private void UpdateCaptureClock(ulong frequency, uint divider)
        {
            if(frequency == captureClockFrequency && divider == captureClockDivider)
            {
                return;
            }
            foreach(var filter in captureFilters)
            {
                if(filter == null)
                {
                    continue;
                }
                if(filter.Enabled && divider != captureClockDivider)
                {
                    // Keep completed bus cycles and start the next divided cycle at the new ratio.
                    var remainingBusCycles = (filter.Value + captureClockDivider - 1) / captureClockDivider;
                    filter.RestartPhase();
                    filter.SetNextInterval(remainingBusCycles * divider);
                }
                if(frequency != 0 && filter.Frequency != frequency)
                {
                    filter.SetFrequency(frequency);
                }
            }
            captureClockFrequency = frequency;
            captureClockDivider = divider;
        }

        private void QualifyCaptureInput(int channel)
        {
            var bit = 1u << channel;
            if(((qualifiedInputs ^ captureInputs) & bit) == 0)
            {
                return;
            }
            qualifiedInputs = (qualifiedInputs & ~bit) | (captureInputs & bit);
            var high = (qualifiedInputs & bit) != 0;
            var index = ChannelRegister(channel);
            var edges = (registers[index] >> 24) & 3;
            if(edges == 0)
            {
                return;
            }
            var now = ElapsedTicks();
            if((measuringInputs & bit) != 0)
            {
                // The ME0 SDK reconstructs the width as CNTN * MOD + CNTV.
                var period = Math.Max(1u, registers[Modulus / 4]);
                var width = now - captureTicks[channel];
                var result = index + (high ? NegativePulsePeriods : PositivePulsePeriods) / 4;
                registers[result] = (uint)(width / period) & 0xff;
                registers[result + 1] = (uint)(width % period);
                registers[Status / 4] |= bit << (high ? 24 : 16);
            }
            measuringInputs |= bit;
            captureTicks[channel] = now;
            if((edges & (high ? 1u : 2u)) == 0)
            {
                return;
            }
            registers[index + CaptureValue / 4] = Count();
            registers[Status / 4] |= bit;
            DispatchChannelEvents(bit);
        }

        private void ResetCaptureInputs()
        {
            for(var channel = 0; channel < ChannelCount; channel++)
            {
                ResetCaptureInput(channel);
            }
        }

        private void ResetCaptureInput(int channel)
        {
            var bit = 1u << channel;
            qualifiedInputs = (qualifiedInputs & ~bit) | (captureInputs & bit);
            measuringInputs &= ~bit;
            var filter = captureFilters[channel];
            if(filter != null)
            {
                filter.Enabled = false;
            }
        }

        private void UpdateInterrupt()
        {
            var asserted = StatusValue & registers[InterruptEnable / 4];
            IRQ.Set((asserted & (QuadratureEnabled ? QuadratureOverflow : Overflow)) != 0);
            FaultIRQ.Set(!QuadratureEnabled && fault.Flags != 0 &&
                (registers[InterruptEnable / 4] & FaultInterruptEnable) != 0);
            var channelIrqs = QuadratureEnabled ? 0 : asserted & ~dmaChannels;
            for(var pair = 0; pair < ChannelCount / 2; pair++)
            {
                Connections[pair].Set((channelIrqs & (3u << (pair * 2))) != 0);
            }
        }

        private void FaultChanged()
        {
            var count = Count();
            if(faultRecovery != fault.RecoveryOpportunity)
            {
                faultRecovery = fault.RecoveryOpportunity;
                Schedule(count);
            }
            UpdateInterrupt();
            UpdatePwmOutputs(count);
            PublishDuty();
        }

        private bool RecoverFault(uint count)
        {
            if(faultRecovery == 0 || !fault.RecoverAt(count == registers[Middle / 4], count == ActiveModulus))
            {
                return false;
            }
            faultRecovery = 0;
            return true;
        }

        private bool PwmEdges(int channel, out uint first, out uint second, out bool inverted)
        {
            var control = ChannelBase / 4 + channel * ChannelStride / 4;
            first = registers[control + 1];
            second = ActiveValue1(channel);
            inverted = ((registers[control] & ChannelInvert) != 0) ^
                ((registers[control] & PwmSourceMask) == InvertedPwm);
            return TimerEnabled && (registers[control] & ChannelMode) == PwmMode;
        }

        private uint PwmPairMask
        {
            get
            {
                var control = registers[Control / 4];
                return ((control >> 16) | (control >> 24)) & 0xf;
            }
        }

        private bool IsPairedPwm(int channel) => (PwmPairMask & (1u << (channel / 2))) != 0;
        private bool IsComplementaryPwm(int channel) =>
            (registers[Control / 4] & (Complementary01 << (channel / 2))) != 0;
        private bool IsDoubleSwitchPwm(int channel) =>
            (registers[Control / 4] & (DoubleSwitch01 << (channel / 2))) != 0;
        private bool PinInverted(int channel) => (registers[ChannelRegister(channel)] & ChannelInvert) != 0;
        private uint PwmDeadTime(int channel) => IsComplementaryPwm(channel)
            ? registers[ChannelRegister(channel) + ChannelDeadTime / 4] : 0;

        private void UpdatePwmOutputs(uint count, bool publishPads = true, bool counterEdge = false)
        {
            var requested = 0u;
            var pairs = PwmPairMask;
            for(var pair = 0; pairs >> pair != 0; pair++)
            {
                if((pairs & (1u << pair)) == 0)
                {
                    continue;
                }
                var even = pair * 2;
                if(PairedPwmRequest(even, count)) requested |= 1u << even;
                if(PairedPwmRequest(even + 1, count)) requested |= 1u << (even + 1);
            }
            var offset = requested != 0 && counterEdge && InternalClock ? timer.CycleOffset : 0;
            pairedPwm.Drive(requested, offset);
            UpdatePwmTrigger(count);
            if(publishPads)
            {
                PublishPadOutputs(count);
            }
        }

        private void PairedOutputChanged()
        {
            var count = Count();
            UpdatePwmTrigger(count);
            PublishPadOutputs(count);
            if(!CounterRunning || !InternalClock)
            {
                PublishDuty();
            }
        }

        private bool PairedPwmRequest(int channel, uint count)
        {
            if(!PwmEdges(channel, out _, out _, out _))
            {
                return false;
            }
            var odd = (channel & 1) != 0;
            if(odd && !IsComplementaryPwm(channel))
            {
                return PwmGeneratorHigh(channel, count);
            }
            var even = channel & ~1;
            if(!PwmEdges(even, out _, out _, out _))
            {
                return false;
            }
            var high = PwmGeneratorHigh(even, count);
            if(IsDoubleSwitchPwm(channel) && PwmEdges(even + 1, out _, out _, out _))
            {
                high ^= PwmGeneratorHigh(even + 1, count);
            }
            return high ^ odd;
        }

        private bool PwmGeneratorHigh(int channel, uint count)
        {
            var index = ChannelRegister(channel);
            var source = registers[index] & PwmSourceMask;
            if(source == SoftwarePwm)
            {
                return (registers[ChannelSoftwareValue / 4] & (1u << channel)) != 0;
            }
            return CompareWindow(registers[index + 1], ActiveValue1(channel), count) ^ (source == InvertedPwm);
        }

        private bool CompareWindow(uint first, uint second, uint count) => first <= second
            ? count >= first && count < second
            : first <= ActiveModulus && (count >= first || count < second);

        private bool OutputHigh(int channel, uint count)
        {
            if(QuadratureEnabled)
            {
                return false;
            }
            var bit = 1u << channel;
            var mode = registers[ChannelRegister(channel)] & ChannelMode;
            if(mode == CaptureMode)
            {
                return (qualifiedInputs & bit) != 0;
            }
            if((compareChannels & bit) != 0)
            {
                var control = registers[(ChannelBase + channel * ChannelStride) / 4];
                return ((channelOutputLatch & bit) != 0) ^ ((control & ChannelInvert) != 0);
            }
            if(!PwmEdges(channel, out var first, out var second, out var inverted))
            {
                return (registers[ChannelInitial / 4] & bit) != 0;
            }
            if(fault.ForcesPWM)
            {
                return FaultValueHigh(channel);
            }
            if(IsMasked(channel))
            {
                return MaskHigh(channel);
            }
            if(IsPairedPwm(channel))
            {
                return ((pairedPwm.Levels & bit) != 0) ^ PinInverted(channel);
            }
            if((pwmInitialHolds & bit) != 0)
            {
                return ((channelOutputLatch & bit) != 0) ^ PinInverted(channel);
            }
            if(UsesSoftwarePwm(channel))
            {
                return ((registers[ChannelSoftwareValue / 4] & (1u << channel)) != 0) ^ inverted;
            }
            return CompareWindow(first, second, count) ^ inverted;
        }

        private bool? PadOutput(int channel, uint count)
        {
            var mode = registers[ChannelRegister(channel)] & ChannelMode;
            if(QuadratureEnabled || (mode != PwmMode && mode != CompareMode))
            {
                return null;
            }
            if(mode == PwmMode && TimerEnabled && fault.ForcesPWM)
            {
                return DecodePadValue(FaultValue(channel));
            }
            if(mode == PwmMode && TimerEnabled && IsMasked(channel))
            {
                return DecodePadValue(MaskValue(channel));
            }
            return OutputHigh(channel, count);
        }

        private static bool? DecodePadValue(uint value) => value < 2 ? (bool?)(value == 1) : null;

        private void PublishPadOutputs(uint count)
        {
            for(var channel = 0; routedOutputs >> channel != 0; channel++)
            {
                if((routedOutputs & (1u << channel)) == 0)
                {
                    continue;
                }
                var level = PadOutput(channel, count);
                if(level != lastPadOutput[channel])
                {
                    lastPadOutput[channel] = level;
                    PadOutputChanged?.Invoke(channel, level);
                }
            }
        }

        private void PublishDuty()
        {
            if(DutyChanged == null)
            {
                return;
            }
            for(var channel = 0; channel < ChannelCount; channel++)
            {
                var level = GetDuty(channel);
                if(level != lastDuty[channel])
                {
                    lastDuty[channel] = level;
                    DutyChanged(channel, level);
                }
            }
        }

        public byte GetDuty(int channel)
        {
            if(!PwmEdges(channel, out var first, out var second, out var inverted))
            {
                return 0;
            }
            if(fault.ForcesPWM)
            {
                return FaultValueHigh(channel) ? byte.MaxValue : (byte)0;
            }
            if(IsMasked(channel))
            {
                return MaskHigh(channel) ? byte.MaxValue : (byte)0;
            }
            if(!CounterRunning || !InternalClock)
            {
                return OutputHigh(channel, Count()) ? byte.MaxValue : (byte)0;
            }
            if(IsPairedPwm(channel))
            {
                return GetPairedDuty(channel);
            }
            if((pwmInitialHolds & (1u << channel)) != 0 || UsesSoftwarePwm(channel))
            {
                return OutputHigh(channel, Count()) ? byte.MaxValue : (byte)0;
            }
            var start = registers[Initial / 4];
            var modulus = ActiveModulus;
            var period = modulus >= start ? (ulong)modulus - start + 1 : 1;
            ulong high = 0;
            if(start <= modulus && first <= modulus)
            {
                var from = Math.Max(first, start);
                var to = Math.Min(Math.Max(second, start), (ulong)modulus + 1);
                high = first <= second ? to - from : period - (from - to);
            }
            if(inverted)
            {
                high = period - high;
            }
            return (byte)((high * byte.MaxValue + period / 2) / period);
        }

        private byte GetPairedDuty(int channel)
        {
            var initial = registers[Initial / 4];
            var modulus = ActiveModulus;
            if(initial > modulus)
            {
                return OutputHigh(channel, Count()) ? byte.MaxValue : (byte)0;
            }
            var period = ((ulong)modulus - initial + 1) * Prescaler;
            var evenChannel = channel & ~1;
            var even = ChannelRegister(evenChannel);
            var odd = even + ChannelStride / 4;
            var edges = new[] { (ulong)initial, registers[even + 1], ActiveValue1(evenChannel),
                registers[odd + 1], ActiveValue1(evenChannel + 1), (ulong)modulus + 1 };
            Array.Sort(edges);
            ulong high = 0, pulse = 0, firstPulse = 0;
            var delay = PwmDeadTime(channel);
            var sawLow = false;
            for(var i = 0; i < edges.Length - 1; i++)
            {
                var start = Math.Max(edges[i], initial);
                var end = Math.Min(edges[i + 1], (ulong)modulus + 1);
                if(start >= end)
                {
                    continue;
                }
                if(PairedPwmRequest(channel, (uint)start))
                {
                    pulse += (end - start) * Prescaler;
                    continue;
                }
                if(sawLow)
                {
                    high += pulse > delay ? pulse - delay : 0;
                }
                else
                {
                    firstPulse = pulse;
                    sawLow = true;
                }
                pulse = 0;
            }
            // A pulse can span the wrap at MOD, so apply dead time to its full width once.
            pulse += firstPulse;
            high = sawLow ? high + (pulse > delay ? pulse - delay : 0) : period;
            if(PinInverted(channel))
            {
                high = period - high;
            }
            return (byte)((high * byte.MaxValue + period / 2) / period);
        }

        private bool IsMasked(int channel) => (registers[ChannelMask / 4] & (1u << channel)) != 0;

        private uint MaskValue(int channel) => (registers[ChannelMask / 4] >> (16 + 2 * channel)) & 3;
        private uint FaultValue(int channel) => (registers[ChannelFaultValue / 4] >> (2 * channel)) & 3;
        private bool MaskHigh(int channel) => MaskValue(channel) == 1;
        private bool FaultValueHigh(int channel) => FaultValue(channel) == 1;

        private bool UsesSoftwarePwm(int channel) =>
            (registers[(ChannelBase + channel * ChannelStride) / 4] & PwmSourceMask) == SoftwarePwm;

        private bool IsRegister(long offset) => (offset & 3) == 0 && offset >= 0 &&
            (offset <= FaultControl || (offset >= ChannelBase && offset < Size &&
                (offset & (ChannelStride - 1)) <= NegativePulsePeriods + sizeof(uint)));

        private static bool IsCompare(long offset) => offset >= ChannelBase &&
            ((offset & 0x3f) == 4 || (offset & 0x3f) == 8);

        private static bool IsChannelControl(long offset) => offset >= ChannelBase && (offset & 0x3f) == 0;

        private static bool IsCaptureResult(long offset) => offset >= ChannelBase &&
            (offset & 0x3f) >= CaptureValue && (offset & 0x3f) <= NegativePulsePeriods + 4;

        private static int ChannelRegister(int channel) => (ChannelBase + channel * ChannelStride) / 4;

        private readonly IMachine machine;
        private readonly YuntuIPC clocks;
        private readonly int clockIndex;
        private readonly YuntuDMA dma;
        private readonly int dmaRequest;
        private readonly bool separateDmaChannels;
        private readonly bool mirrorOddOutputReadback;
        private readonly uint counterMask;
        private readonly YuntuCycleTimer timer;
        private readonly YuntuCycleTimer initialPulse;
        private readonly YuntuCycleTimer matchPulse;
        private readonly YuntuETMRQuadrature quadrature;
        private readonly YuntuETMRFault fault;
        private readonly YuntuETMRDeadTime pairedPwm;
        private readonly YuntuETMRDither dither;
        private bool clockRunning, debugHalted, globalBase;
        private readonly uint[] registers = new uint[0x268 / 4];
        private readonly uint[] buffered = new uint[0x268 / 4];
        private readonly byte[] lastDuty = new byte[ChannelCount];
        private readonly bool?[] lastPadOutput = new bool?[ChannelCount];
        private readonly YuntuCycleTimer[] captureFilters = new YuntuCycleTimer[ChannelCount];
        private readonly ulong[] captureTicks = new ulong[ChannelCount];
        private ulong captureClockFrequency;
        private uint captureClockDivider = 1;
        private uint fastBusDivider;
        private ulong counterCyclesPerTick;
        private ulong end;
        private uint intervalStart;
        private ulong ticksAtStart;
        private uint resetGeneration;
        private ulong counterReloadedAt;
        private uint reloadCycles;
        private uint triggerLevels;
        private uint initialTriggerCycles;
        private uint matchTriggerCycles;
        private uint channelTriggers;
        private uint clockInputPhase;
        private uint compareChannels;
        private uint channelOutputLatch;
        private uint pwmChannels, pwmInitialHolds;
        private uint routedOutputs;
        private uint dmaChannels;
        private uint captureInputs;
        private uint qualifiedInputs;
        private uint measuringInputs;
        private uint faultRecovery;
        private bool atMatch, modulusWrapPending;
        private ulong batchedPeriod;

        private enum LoadEvent { Modulus, Midpoint, Software, Hardware }

        private const int Status = 0x0;
        private const int IoStatus = 0x4;
        private const int Counter = 0x8;
        private const int QuadratureCount = 0xc;
        private const int Control = 0x10;
        private const int Sync = 0x14;
        private const int OutputTrigger = 0x18;
        private const int InterruptEnable = 0x1c;
        private const int ChannelInitial = 0x20;
        private const int ChannelSoftwareValue = 0x24;
        private const int ChannelMask = 0x28;
        private const int ChannelFaultValue = 0x2c;
        private const int Initial = 0x30;
        private const int Modulus = 0x34;
        private const int DitherModulus = 0x38;
        private const int Middle = 0x3c;
        private const int QuadratureControl = 0x40;
        private const int QuadratureInitial = 0x44;
        private const int QuadratureModulus = 0x48;
        private const int FaultControl = 0x4c;
        private const int ChannelBase = 0x80;
        private const int ChannelStride = 0x40;
        private const int ChannelCount = 8;
        private const uint OddChannels = 0xaa;
        private const int ChannelDitherValue = 0xc;
        private const int ChannelDeadTime = 0x10;
        private const int CaptureValue = 0x14;
        private const int PositivePulsePeriods = 0x18;
        private const int NegativePulsePeriods = 0x20;
        private const int DebugHaltInput = 3;
        private const int GlobalBaseInput = 4;
        private const uint Enable = 1;
        private const uint GlobalEnable = 1u << 1;
        private const uint DitherModeMask = 3 << 2;
        private const uint DitherConfigurationMask = 0x7f1f;
        private const uint ExternalClock = 1 << 4;
        private const uint ClockPrescale = 0x7fu << 8;
        private const uint DebugDisable = 1u << 15;
        private const uint DoubleSwitch01 = 1u << 16;
        private const uint Complementary01 = 1u << 24;
        private const uint ControlMask = 0x8f0fff1f;
        private const uint LoadReady = 1;
        private const uint ClearLoad = 1 << 1;
        private const uint CounterInit = 1 << 2;
        private const uint SoftwareTrigger = 1 << 16;
        private const uint TriggerEnable = 1 << 17;
        private const uint GlobalBaseEnable = 1u << 31;
        private const uint SyncConfigurationMask = 0x8f0efff4;
        private const uint Reloaded = 1 << 12;
        private const uint Overflow = 1 << 13;
        private const ulong OverflowBatchSize = 64;
        private const uint QuadratureOverflow = 1 << 14;
        private const uint QuadratureDirection = 1 << 15;
        private const uint FaultFlags = 0xfu << 8;
        private const uint FaultInterruptEnable = 1u << 8;
        private const uint InterruptEnableMask = 0x000061ff;
        private const uint ChannelMaskFields = 0xffff00ff;
        private const uint ChannelMode = 3;
        private const uint PwmMode = 1;
        private const uint CompareMode = 2;
        private const uint CaptureMode = 3;
        private const uint CaptureConfiguration = ChannelMode | 0x03ff0000;
        private const uint ChannelOutputInit = 1 << 4;
        private const uint ChannelInvert = 1 << 5;
        private const uint TriggerValue0 = 1 << 6;
        private const uint TriggerValue1 = 1 << 7;
        private const uint PwmSourceMask = 3 << 8;
        private const uint InvertedPwm = 1 << 8;
        private const uint SoftwarePwm = 2 << 8;
        private const uint ChannelLoad = 1 << 28;
        private const uint ChannelDma = 1 << 30;
        private const uint ChannelControlMask = 0x53fff3e3u | ChannelOutputInit;
        private const uint TriggerInitial = 1;
        private const uint TriggerMiddle = 1 << 1;
        private const uint TriggerModulus = 1 << 2;
        private const uint TriggerChannel = 1 << 3;
        private const uint TriggerPwm = 1 << 4;
        private const uint TriggerFrequency = 0xf << 12;
        private const uint OutputTriggerMask = 0x00fff717;
    }
}
