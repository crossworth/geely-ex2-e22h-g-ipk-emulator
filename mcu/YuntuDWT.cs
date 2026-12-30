using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.IRQControllers;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;
using DWTDebugEventResult = Antmicro.Renode.Peripherals.IRQControllers.YuntuNVIC.DWTDebugEventResult;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    public sealed class YuntuDWT : IDoubleWordPeripheral, IKnownSize, IGPIOReceiver, IDisposable
    {
        public YuntuDWT(IMachine machine, YuntuNVIC nvic, YuntuSystemClock clock, YuntuCortexM cpu, YuntuResetController resetController, YuntuITM itm)
        {
            this.machine = machine;
            this.nvic = nvic;
            this.clock = clock;
            this.cpu = cpu;
            this.resetController = resetController;
            this.itm = itm;
            nvic.AttachSoftwareResetProbe(IsSoftwareResetInProgress);
            cycleMatchTimer = new LimitTimer(machine.ClockSource, TimeInterval.TicksPerSecond, this, "DWT cycle deadline",
                workMode: WorkMode.OneShot, eventEnabled: true);
            cycleMatchTimer.LimitReached += OnCycleMatchDeadline;
            sleepOverflowTimer = new LimitTimer(machine.ClockSource, TimeInterval.TicksPerSecond, this, "DWT sleep overflow",
                workMode: WorkMode.OneShot, eventEnabled: true);
            sleepOverflowTimer.LimitReached += UpdateSleepOverflowTrace;
            itm.HardwareTraceStateChanged += UpdateHardwareTraceRouting;
            itm.SynchronizationStateChanged += UpdateCycleTraceRouting;
            itm.TraceObservationChanged += UpdateHardwareTraceRouting;
            nvic.RegisterCollection.AddBeforeWriteHook(DebugMonitorControl, WriteDebugMonitorControl);
            clock.ClockChanged += UpdateFrequency;
            nvic.DWTHaltingDebugChanged += UpdateHaltingDebug;
            cpu.InstructionWatchpointsMatched += OnInstructionWatchpointsMatched;
            cpu.DataAccessCompleted += OnDataAccessCompleted;
            cpu.DWTExceptionTransition += itm.EmitExceptionTrace;
            Reset();
        }

        public long Size => 0x1000;
        public GPIO CycleMatch { get; } = new GPIO();

        public void SynchronizeTimedAccesses()
        {
            var bus = machine.SystemBus;
            // Renode ends the CPU block at a watched MMIO instruction before synchronizing its cycles.
            foreach(var point in machine.GetPeripheralRegistrationPoints(bus, this))
            {
                if(point is BusRangeRegistration region && region.Offset == 0)
                {
                    bus.AddWatchpointHook(region.Range.StartAddress + Control, SysbusAccessWidth.DoubleWord, Access.Write, BeforeTimedAccess);
                    bus.AddWatchpointHook(region.Range.StartAddress + CycleCount, SysbusAccessWidth.DoubleWord, Access.ReadAndWrite, BeforeTimedAccess);
                    bus.AddWatchpointHook(region.Range.StartAddress + SleepCount, SysbusAccessWidth.DoubleWord, Access.ReadAndWrite, BeforeTimedAccess);
                    bus.AddWatchpointHook(region.Range.StartAddress + FirstComparator, SysbusAccessWidth.DoubleWord, Access.Write, BeforeTimedAccess);
                    bus.AddWatchpointHook(region.Range.StartAddress + FirstComparator + FunctionOffset, SysbusAccessWidth.DoubleWord, Access.ReadAndWrite, BeforeTimedAccess);
                }
            }
            foreach(var point in machine.GetPeripheralRegistrationPoints(bus, nvic))
            {
                if(point is BusRangeRegistration region && region.Offset == 0)
                {
                    bus.AddWatchpointHook(region.Range.StartAddress + DebugMonitorControl, SysbusAccessWidth.DoubleWord, Access.Write, BeforeTimedAccess);
                }
            }
        }

        public void Reset()
        {
            haltingDebugEnabled = nvic.DWTHaltingDebugEnabled;
            if(IsSoftwareResetInProgress())
            {
                AdvanceCounters();
                debugControl = nvic.DebugTraceEnabled ? TraceEnable : 0;
                cycleRate = clock.CoreBusRate;
                cycleMatchTimer.Reset();
                sleepOverflowTimer.Reset();
                ScheduleCycleDeadline();
                ScheduleSleepOverflow();
                UpdateExceptionTraceRouting();
                UpdateWatchpoints();
                return;
            }
            cycleCount = 0;
            phase = 0;
            cycleCounterEnabled = false;
            periodicTraceControl = 0;
            postCount = 0;
            postTraceArmed = syncTraceArmed = false;
            sleepCount = 0;
            sleepPhase = 0;
            sleepCounterEnabled = false;
            exceptionTraceEnabled = false;
            debugControl = 0;
            updatedAt = machine.ClockSource.CurrentValue.Ticks;
            cycleRate = clock.CoreBusRate;
            Array.Clear(comparatorValues);
            Array.Clear(comparatorFunctions);
            cycleMatchTimer.Reset();
            sleepOverflowTimer.Reset();
            sleepOverflowArmed = false;
            UpdateExceptionTraceRouting();
            UpdateWatchpoints();
        }

        public void Dispose()
        {
            clock.ClockChanged -= UpdateFrequency;
            nvic.DWTHaltingDebugChanged -= UpdateHaltingDebug;
            nvic.RegisterCollection.RemoveBeforeWriteHook(DebugMonitorControl);
            cycleMatchTimer.LimitReached -= OnCycleMatchDeadline;
            sleepOverflowTimer.LimitReached -= UpdateSleepOverflowTrace;
            itm.HardwareTraceStateChanged -= UpdateHardwareTraceRouting;
            itm.SynchronizationStateChanged -= UpdateCycleTraceRouting;
            itm.TraceObservationChanged -= UpdateHardwareTraceRouting;
            cpu.InstructionWatchpointsMatched -= OnInstructionWatchpointsMatched;
            cpu.DataAccessCompleted -= OnDataAccessCompleted;
            cpu.DWTExceptionTransition -= itm.EmitExceptionTrace;
        }

        public void OnGPIO(int number, bool value)
        {
            switch(number)
            {
                case 0 when processorStopped != value:
                    AdvanceCounters();
                    processorStopped = value;
                    ScheduleCycleDeadline();
                    ScheduleSleepOverflow();
                    break;
                case 1 when sleeping != value:
                    if(cpu.OnPossessedThread && ((sleepCounterEnabled && TraceEnabled) ||
                        (postTraceArmed && (periodicTraceControl & PCSampleEnable) != 0)))
                    {
                        cpu.SyncTime();
                    }
                    AdvanceCounters();
                    sleeping = value;
                    ScheduleSleepOverflow();
                    break;
            }
        }

        public uint ReadDoubleWord(long offset)
        {
            cpu.CheckPrivilegedPPBAccess(this);
            if(offset >= FirstComparator && offset < ComparatorEnd)
            {
                var index = (offset - FirstComparator) / ComparatorStride;
                switch((offset - FirstComparator) % ComparatorStride)
                {
                    case 0: return comparatorValues[index];
                    case FunctionOffset:
                        if(index == 0)
                        {
                            SyncTime();
                            AdvanceCounters();
                        }
                        var function = ComparatorIDs[index] | comparatorFunctions[index];
                        comparatorFunctions[index] &= ~Matched;
                        return function;
                    default: return 0;
                }
            }

            switch(offset)
            {
                case Control: return FullDWT | periodicTraceControl | (cycleCounterEnabled ? CycleCounterEnable : 0) |
                    (sleepCounterEnabled ? SleepEventEnable : 0) | (exceptionTraceEnabled ? ExceptionTraceEnable : 0);
                case CycleCount:
                    SyncTime();
                    AdvanceCounters();
                    return cycleCount;
                case SleepCount:
                    SyncTime();
                    AdvanceCounters();
                    return sleepCount;
                case DeviceArchitecture: return ArchitectureID;
                case 0xFD0: return 0x04;
                case 0xFE0: return 0x21;
                case 0xFE4: return 0xBD;
                case 0xFE8: return 0x0B;
                case 0xFF0: return 0x0D;
                case 0xFF4: return 0x90;
                case 0xFF8: return 0x05;
                case 0xFFC: return 0xB1;
                default: return 0;
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            cpu.CheckPrivilegedPPBAccess(this);
            if(offset >= FirstComparator && offset < ComparatorEnd)
            {
                var index = (offset - FirstComparator) / ComparatorStride;
                var register = (offset - FirstComparator) % ComparatorStride;
                if(register != 0 && register != FunctionOffset)
                {
                    return;
                }
                if(index == 0)
                {
                    SyncTime();
                    AdvanceCounters();
                }
                if(register == 0)
                {
                    comparatorValues[index] = value;
                }
                else
                {
                    comparatorFunctions[index] = (comparatorFunctions[index] & Matched) | (value & FunctionWritable);
                }
                if(index == 0)
                {
                    ScheduleCycleDeadline();
                }
                UpdateWatchpoints();
                return;
            }

            switch(offset)
            {
                case Control:
                    SyncTime();
                    AdvanceCounters();
                    WritePeriodicTraceControl(value);
                    cycleCounterEnabled = (value & CycleCounterEnable) != 0;
                    var sleepEnabled = (value & SleepEventEnable) != 0;
                    if(sleepEnabled && !sleepCounterEnabled)
                    {
                        sleepCount = 0;
                        sleepPhase = 0;
                    }
                    sleepCounterEnabled = sleepEnabled;
                    exceptionTraceEnabled = (value & ExceptionTraceEnable) != 0;
                    ScheduleCycleDeadline();
                    ScheduleSleepOverflow();
                    UpdateExceptionTraceRouting();
                    break;
                case SleepCount:
                    SyncTime();
                    AdvanceCounters();
                    sleepCount = (byte)value;
                    ScheduleSleepOverflow();
                    break;
                case CycleCount:
                    SyncTime();
                    AdvanceCounters();
                    var changedBits = cycleCount ^ value;
                    cycleCount = value;
                    if(CounterRunning)
                    {
                        if(syncTraceArmed && (changedBits & SynchronizationTapBit) != 0)
                        {
                            itm.EmitSynchronization();
                        }
                        if(PostCounterEnabled && (changedBits & PostTapBit) != 0)
                        {
                            AdvancePostCounter(1);
                        }
                    }
                    if(CycleCompareEnabled && cycleCount == comparatorValues[0])
                    {
                        SetCycleMatched();
                    }
                    ScheduleCycleDeadline();
                    break;
            }
        }

        private uint? WriteDebugMonitorControl(long offset, uint value)
        {
            var control = value & (TraceEnable | MonitorEnable);
            if(debugControl != control)
            {
                SyncTime();
                AdvanceCounters();
                debugControl = control;
                ScheduleCycleDeadline();
                ScheduleSleepOverflow();
                UpdateExceptionTraceRouting();
                UpdateWatchpoints();
            }
            return value;
        }

        private void UpdateHaltingDebug()
        {
            AdvanceCounters();
            haltingDebugEnabled = nvic.DWTHaltingDebugEnabled;
            ScheduleCycleDeadline();
            UpdateWatchpoints();
        }

        private void UpdateFrequency()
        {
            AdvanceCounters();
            cycleRate = clock.CoreBusRate;
            ScheduleCycleDeadline();
            ScheduleSleepOverflow();
        }

        private void AdvanceCounters()
        {
            var now = machine.ClockSource.CurrentValue.Ticks;
            var ticks = now - updatedAt;
            updatedAt = now;
            if(ticks == 0)
            {
                return;
            }
            if(SleepCounterRunning)
            {
                var count = sleepCount + YuntuSystemClock.AdvanceCoreCycles(ticks, cycleRate, ref sleepPhase);
                sleepCount = unchecked((byte)count);
                if(sleepOverflowArmed)
                {
                    for(var wraps = count >> SleepCounterBits; wraps != 0; wraps--)
                    {
                        itm.EmitCounterOverflow(SleepOverflowEvent);
                    }
                }
            }
            if(!CounterRunning)
            {
                return;
            }
            var cycles = YuntuSystemClock.AdvanceCoreCycles(ticks, cycleRate, ref phase);
            var previousCycleCount = cycleCount;
            var matches = CycleCompareEnabled && cycles >= CyclesToMatch;
            cycleCount = unchecked(cycleCount + (uint)cycles);
            if(matches)
            {
                SetCycleMatched();
            }
            if(syncTraceArmed)
            {
                for(var transitions = CountTapTransitions(previousCycleCount, cycles, SynchronizationTapBit); transitions != 0; transitions--)
                {
                    itm.EmitSynchronization();
                }
            }
            if(PostCounterEnabled)
            {
                AdvancePostCounter(CountTapTransitions(previousCycleCount, cycles, PostTapBit));
            }
        }

        private void ScheduleCycleDeadline()
        {
            var running = CounterRunning;
            // The countdown advances even when nobody is consuming the trace.
            postTraceArmed = running && PostCounterEnabled && itm.NeedsHardwareSourcePackets;
            syncTraceArmed = running && SynchronizationTapBit != 0 && itm.SynchronizationEnabled && itm.TraceObserved;
            var distance = running && CycleCompareEnabled ? CyclesToMatch : ulong.MaxValue;
            if(postTraceArmed)
            {
                distance = Math.Min(distance, CyclesToTapTransition(PostTapBit) + (ulong)postCount * PostTapBit);
            }
            if(syncTraceArmed)
            {
                distance = Math.Min(distance, CyclesToTapTransition(SynchronizationTapBit));
            }
            var enabled = distance != ulong.MaxValue;
            if(enabled)
            {
                cycleMatchTimer.Value = YuntuSystemClock.TicksUntilCoreCycles(distance, cycleRate, phase);
            }
            cycleMatchTimer.Enabled = enabled;
        }

        private void OnCycleMatchDeadline()
        {
            AdvanceCounters();
            ScheduleCycleDeadline();
        }

        private void UpdateSleepOverflowTrace()
        {
            AdvanceCounters();
            ScheduleSleepOverflow();
        }

        private void UpdateHardwareTraceRouting()
        {
            UpdateSleepOverflowTrace();
            ScheduleCycleDeadline();
            UpdateExceptionTraceRouting();
        }

        private void UpdateCycleTraceRouting()
        {
            AdvanceCounters();
            ScheduleCycleDeadline();
        }

        private void WritePeriodicTraceControl(uint value)
        {
            var wasEnabled = PostCounterEnabled;
            var previousPostInit = periodicTraceControl & PostInitMask;
            periodicTraceControl = value & PeriodicTraceControlMask;
            if(wasEnabled)
            {
                periodicTraceControl = (periodicTraceControl & ~PostInitMask) | previousPostInit;
            }
            else if(PostCounterEnabled)
            {
                postCount = previousPostInit >> PostInitShift;
            }
        }

        private void AdvancePostCounter(UInt128 transitions)
        {
            if(transitions <= postCount)
            {
                postCount -= (uint)transitions;
                return;
            }
            var postPreset = (periodicTraceControl & PostPresetMask) >> PostPresetShift;
            var remaining = transitions - postCount - 1;
            postCount = postPreset - (uint)(remaining % (postPreset + 1));
            if(!postTraceArmed)
            {
                return;
            }
            for(var events = 1 + remaining / (postPreset + 1); events != 0; events--)
            {
                if((periodicTraceControl & PCSampleEnable) == 0)
                {
                    itm.EmitCounterOverflow(CycleEvent);
                }
                else if(sleeping)
                {
                    itm.EmitPeriodicSleepSample();
                }
                else
                {
                    itm.EmitPeriodicPCSample((uint)cpu.PC.RawValue);
                }
            }
        }

        private ulong CyclesToTapTransition(uint tapBit) => tapBit - (cycleCount & (tapBit - 1));

        private static UInt128 CountTapTransitions(uint previous, UInt128 cycles, uint tapBit)
            => ((previous & (tapBit - 1)) + cycles) / tapBit;

        private void UpdateExceptionTraceRouting()
            => cpu.ConfigureDWTExceptionTrace(exceptionTraceEnabled && TraceEnabled && itm.HardwareTraceEnabled);

        private void ScheduleSleepOverflow()
        {
            sleepOverflowArmed = SleepCounterRunning && itm.NeedsHardwareSourcePackets;
            if(sleepOverflowArmed)
            {
                sleepOverflowTimer.Value = YuntuSystemClock.TicksUntilCoreCycles((1ul << SleepCounterBits) - sleepCount,
                    cycleRate, sleepPhase);
            }
            sleepOverflowTimer.Enabled = sleepOverflowArmed;
        }

        private void SetCycleMatched()
        {
            comparatorFunctions[0] |= Matched;
            if(CycleAction == DebugEvent && nvic.RouteDWTDebugEvent() == DWTDebugEventResult.Halt)
            {
                cpu.HaltForDWTCycleMatch();
            }
            else if(CycleAction == TraceMatch)
            {
                itm.EmitDataTraceMatch(0);
            }
            else if(CycleAction == TraceDetails && itm.HardwareTraceEnabled)
            {
                itm.EmitDataTracePC(0, (uint)cpu.PC.RawValue);
            }
            CycleMatch.Set(true);
            CycleMatch.Set(false);
        }

        private void UpdateWatchpoints()
        {
            Span<(uint First, uint Last)> ranges = stackalloc (uint, uint)[ComparatorCount];
            ranges.Fill((1, 0));
            if(TraceEnabled)
            {
                for(var index = 0; index < ComparatorCount; index++)
                {
                    var function = comparatorFunctions[index];
                    var first = comparatorValues[index];
                    if(!IsInstructionComparator(index, InstructionAddress) || !ActionPermitted(function) || (first & 1) != 0)
                    {
                        continue;
                    }

                    var last = first;
                    var upper = FindRangeLimit(index, InstructionAddressLimit);
                    if(upper != NoComparator)
                    {
                        last = comparatorValues[upper];
                        if(!IsInstructionComparator(upper, InstructionAddressLimit) || last <= first || (last & 1) != 0)
                        {
                            continue;
                        }
                    }
                    ranges[index] = (first, last);
                }
            }
            cpu.ConfigureInstructionWatchpoints(ranges);
            var dataWatchpointArmed = false;
            if(TraceEnabled)
            {
                for(var index = 0; index < ComparatorCount; index++)
                {
                    var function = comparatorFunctions[index];
                    var mode = function & MatchType;
                    dataWatchpointArmed |= DataActionPermitted(function, mode) &&
                        (IsDataAddressMode(mode) || (IsDataValueMode(mode) && (ComparatorIDs[index] & CanMatchDataValue) != 0));
                }
            }
            cpu.ConfigureDataWatchpoints(dataWatchpointArmed);
        }

        private bool IsInstructionComparator(int index, uint mode)
            => (ComparatorIDs[index] & CanMatchInstruction) != 0 &&
                (comparatorFunctions[index] & (MatchType | DataValueSize)) == (mode | Halfword);

        private DWTDebugEventResult OnInstructionWatchpointsMatched(uint matches, uint instructionPC)
        {
            var result = RecordMatches(matches);
            if(!itm.HardwareTraceEnabled)
            {
                return result;
            }
            int? pcComparator = null, matchComparator = null;
            for(var index = 0; index < ComparatorCount; index++)
            {
                if((matches & (1u << index)) == 0)
                {
                    continue;
                }
                var action = comparatorFunctions[index] & Action;
                if(action == TraceMatch)
                {
                    matchComparator ??= index;
                }
                else if(action == 0)
                {
                    var upper = FindRangeLimit(index, InstructionAddressLimit);
                    if(upper != NoComparator && (comparatorFunctions[upper] & Action) == TraceDetails)
                    {
                        pcComparator ??= upper;
                    }
                }
            }
            if(pcComparator.HasValue && instructionPC != YuntuCortexM.NoDWTInstructionPC)
            {
                itm.EmitDataTracePC(pcComparator.Value, instructionPC);
            }
            if(matchComparator.HasValue)
            {
                itm.EmitDataTraceMatch(matchComparator.Value);
            }
            return result;
        }

        private DWTDebugEventResult RecordMatches(uint matches, uint accessFlags = 0)
        {
            if(matches == 0)
            {
                return DWTDebugEventResult.None;
            }
            var debugEvent = false;
            for(var index = 0; index < ComparatorCount; index++)
            {
                if((matches & (1u << index)) != 0)
                {
                    comparatorFunctions[index] |= Matched;
                    debugEvent |= (comparatorFunctions[index] & Action) == DebugEvent;
                }
            }
            if(!debugEvent)
            {
                return DWTDebugEventResult.None;
            }
            // Bit 31 carries Renode's secure-bank marker so the vector still fits in the flags word.
            var acknowledgedException = (int)((accessFlags & ~AccessSecureException) >> AccessExceptionShift);
            if((accessFlags & AccessSecureException) != 0)
            {
                acknowledgedException |= BankedSecureException;
            }
            return nvic.RouteDWTDebugEvent(acknowledgedException, (accessFlags & AccessLazyFP) != 0,
                (accessFlags & AccessMonitorReady) != 0);
        }

        private bool ActionPermitted(uint function)
            => (function & Action) != DebugEvent || haltingDebugEnabled || (debugControl & MonitorEnable) != 0;

        private DWTDebugEventResult OnDataAccessCompleted(uint address, uint value, uint bytes, uint accessFlags, uint instructionPC)
        {
            var write = (accessFlags & AccessWrite) != 0;
            var trace = itm.HardwareTraceEnabled;
            if((address & (bytes - 1)) == 0)
            {
                var alignedMatches = DataMatches(address, value, bytes, write);
                var result = RecordMatches(alignedMatches, accessFlags);
                if(trace && alignedMatches != 0)
                {
                    EmitDataAccessTrace(alignedMatches, address, value, bytes, write, instructionPC);
                }
                return result;
            }
            // Arm permits unaligned accesses to be compared as a sequence of byte accesses.
            uint matches = 0;
            for(var offset = 0u; offset < bytes; offset++)
            {
                var byteAddress = address + offset;
                var byteValue = (byte)(value >> (int)(8 * offset));
                var byteMatches = DataMatches(byteAddress, byteValue, 1, write);
                matches |= byteMatches;
                if(trace && byteMatches != 0)
                {
                    EmitDataAccessTrace(byteMatches, byteAddress, byteValue, 1, write, instructionPC);
                }
            }
            return RecordMatches(matches, accessFlags);
        }

        private void EmitDataAccessTrace(uint matches, uint address, uint value, uint bytes, bool write, uint instructionPC)
        {
            // RRHNF and IMJXG: each packet type is emitted once, using the lowest matching comparator.
            int? pcComparator = null, matchComparator = null, addressComparator = null, valueComparator = null;
            for(var index = 0; index < ComparatorCount; index++)
            {
                if((matches & (1u << index)) == 0)
                {
                    continue;
                }
                var function = comparatorFunctions[index];
                var action = function & Action;
                var mode = function & MatchType;
                if(mode < DataAddressWithValue && action == TraceMatch)
                {
                    matchComparator ??= index;
                }
                if(IsDataAddressMode(mode))
                {
                    if(action == TraceDetails)
                    {
                        pcComparator ??= index;
                    }
                    if(mode >= DataAddressWithValue)
                    {
                        valueComparator ??= index;
                    }
                    var upper = FindRangeLimit(index, DataAddressLimit);
                    if(upper != NoComparator && (comparatorFunctions[upper] & Action) == TraceDetails &&
                        (mode >= DataAddressWithValue || action is 0 or TraceDetails))
                    {
                        addressComparator ??= upper;
                    }
                }
            }

            // RBSRR: PC, address match, address, value match, then value.
            var matchIsAddress = matchComparator.HasValue && IsDataAddressMode(comparatorFunctions[matchComparator.Value] & MatchType);
            if(pcComparator.HasValue && instructionPC != YuntuCortexM.NoDWTInstructionPC)
            {
                itm.EmitDataTracePC(pcComparator.Value, instructionPC);
            }
            if(matchIsAddress)
            {
                itm.EmitDataTraceMatch(matchComparator.Value);
            }
            if(addressComparator.HasValue)
            {
                itm.EmitDataTraceAddress(addressComparator.Value, address);
            }
            if(matchComparator.HasValue && !matchIsAddress)
            {
                itm.EmitDataTraceMatch(matchComparator.Value);
            }
            if(valueComparator.HasValue)
            {
                itm.EmitDataTraceValue(valueComparator.Value, value, bytes, write);
            }
        }

        private uint DataMatches(uint address, uint value, uint bytes, bool write)
        {
            uint matches = 0;
            for(var index = 0; index < ComparatorCount; index++)
            {
                var function = comparatorFunctions[index];
                var mode = function & MatchType;
                var size = ComparatorSize(function);
                if(size > 4 || !DataActionPermitted(function, mode))
                {
                    continue;
                }

                if(IsDataAddressMode(mode) && DirectionMatches(mode, write) && DataAddressMatches(index, size, address, bytes))
                {
                    matches |= 1u << index;
                }
                else if(IsDataValueMode(mode) && (ComparatorIDs[index] & CanMatchDataValue) != 0 && size <= bytes)
                {
                    var match = mode == LinkedDataValue
                        ? (matches & (1u << (index - 1))) != 0 && ComparatorSize(comparatorFunctions[index - 1]) == size &&
                            DataValueMatches(comparatorValues[index], value, size, comparatorValues[index - 1] - address, size)
                        : DirectionMatches(mode, write) && DataValueMatches(comparatorValues[index], value, bytes, 0, size);
                    if(match)
                    {
                        matches |= 1u << index;
                    }
                }
            }
            return matches;
        }

        private bool DataAddressMatches(int index, uint size, uint address, uint bytes)
        {
            var first = comparatorValues[index];
            if((first & (size - 1)) != 0)
            {
                return false;
            }
            var last = first + size - 1;
            var upper = FindRangeLimit(index, DataAddressLimit);
            if(upper != NoComparator)
            {
                last = comparatorValues[upper];
                if(size != 1 || ComparatorSize(comparatorFunctions[upper]) != 1 || last <= first ||
                    (comparatorFunctions[upper] & Action) == DebugEvent)
                {
                    return false;
                }
            }
            return address <= last && (ulong)address + bytes > first;
        }

        private int FindRangeLimit(int index, uint mode)
        {
            var upper = index + 1;
            return upper < ComparatorCount && (ComparatorIDs[upper] & CanLink) != 0 &&
                (comparatorFunctions[upper] & MatchType) == mode ? upper : NoComparator;
        }

        private static bool DataValueMatches(uint expected, uint value, uint bytes, uint offset, uint size)
        {
            var mask = uint.MaxValue >> (int)(32 - 8 * size);
            var lane = expected & mask;
            var replicated = size switch { 1 => lane * 0x01010101, 2 => lane * 0x00010001, _ => lane };
            if(replicated != expected)
            {
                return false;
            }
            for(var end = offset + bytes; offset < end; offset += size)
            {
                if(((value >> (int)(8 * offset)) & mask) == lane)
                {
                    return true;
                }
            }
            return false;
        }

        private static uint ComparatorSize(uint function) => 1u << (int)((function & DataValueSize) >> 10);
        private static bool IsDataAddressMode(uint mode) => mode is >= DataAddress and <= DataAddressRead or >= DataAddressWithValue and <= DataAddressWithValueRead;
        private static bool IsDataValueMode(uint mode) => mode is >= DataValue and <= LinkedDataValue;
        private static bool DirectionMatches(uint mode, bool write) => (mode & 3) is 0 || (mode & 3) == (write ? 1u : 2u);
        private bool DataActionPermitted(uint function, uint mode)
            => ActionPermitted(function) && (mode < DataAddressWithValue || (function & Action) >= 0x20) &&
                (!IsDataValueMode(mode) || (function & Action) != Action);

        private bool IsSoftwareResetInProgress() => resetController.IsSoftwareResetInProgress;

        private bool TraceEnabled => (debugControl & TraceEnable) != 0;
        private bool CounterRunning => cycleCounterEnabled && TraceEnabled && !processorStopped && cycleRate != 0;
        private bool PostCounterEnabled => (periodicTraceControl & (PCSampleEnable | CycleEventEnable)) != 0;
        private uint PostTapBit => (periodicTraceControl & CycleTap) != 0 ? 1u << 10 : 1u << 6;
        private uint SynchronizationTapBit => ((periodicTraceControl & SyncTapMask) >> SyncTapShift) switch
        {
            1 => 1u << 24,
            2 => 1u << 26,
            3 => 1u << 28,
            _ => 0,
        };
        private bool SleepCounterRunning => sleeping && sleepCounterEnabled && TraceEnabled && !processorStopped && cycleRate != 0;
        private uint CycleAction => comparatorFunctions[0] & Action;
        private bool CycleCompareEnabled => TraceEnabled && (comparatorFunctions[0] & MatchType) == CycleMatchMode &&
            ActionPermitted(comparatorFunctions[0]);

        private ulong CyclesToMatch
        {
            get
            {
                var distance = unchecked(comparatorValues[0] - cycleCount);
                return distance == 0 ? 1ul << 32 : distance;
            }
        }

        private void SyncTime()
        {
            if(machine.GetSystemBus(this).TryGetCurrentCPU(out var cpu))
            {
                cpu.SyncTime();
            }
        }

        private static void BeforeTimedAccess(ICpuSupportingGdb cpu, ulong address, SysbusAccessWidth width, ulong value) { }

        private bool haltingDebugEnabled;

        private const long Control = 0x0, CycleCount = 0x4, SleepCount = 0x10, DeviceArchitecture = 0xFBC;
        private const long FirstComparator = 0x20, ComparatorStride = 0x10, FunctionOffset = 0x8;
        private const int ComparatorCount = 4;
        private const int NoComparator = -1;
        private const long ComparatorEnd = FirstComparator + ComparatorCount * ComparatorStride;
        private const long DebugMonitorControl = 0xDFC;
        private const uint FullDWT = 0x40000000, ArchitectureID = 0x47701A02;
        private const uint CycleCounterEnable = 1, TraceEnable = 1u << 24, MonitorEnable = 1u << 16;
        private const uint SleepEventEnable = 1u << 19, ExceptionTraceEnable = 1u << 16;
        private const uint CycleEventEnable = 1u << 22, PCSampleEnable = 1u << 12, CycleTap = 1u << 9;
        private const int SyncTapShift = 10, PostInitShift = 5, PostPresetShift = 1;
        private const uint SyncTapMask = 3u << SyncTapShift, PostInitMask = 0xFu << PostInitShift, PostPresetMask = 0xFu << PostPresetShift;
        private const uint PeriodicTraceControlMask = CycleEventEnable | PCSampleEnable | SyncTapMask | CycleTap | PostInitMask | PostPresetMask;
        private const int SleepCounterBits = 8;
        private const byte SleepOverflowEvent = 1 << 2, CycleEvent = 1 << 5;
        private const uint MatchType = 0xF, Action = 0x30, DebugEvent = 0x10, DataValueSize = 0xC00, Halfword = 1u << 10;
        private const uint TraceMatch = 0x20, TraceDetails = 0x30;
        private const uint CycleMatchMode = 1, InstructionAddress = 2, InstructionAddressLimit = 3, Matched = 1u << 24;
        private const uint DataAddress = 4, DataAddressRead = 6, DataAddressLimit = 7, DataValue = 8, LinkedDataValue = 11;
        private const uint DataAddressWithValue = 12, DataAddressWithValueRead = 14;
        private const uint CanMatchInstruction = 1u << 28, CanMatchDataValue = 1u << 29, CanLink = 1u << 31;
        private const uint AccessWrite = 1u, AccessLazyFP = 1u << 1, AccessMonitorReady = 1u << 2;
        private const uint AccessSecureException = 1u << 31;
        private const int AccessExceptionShift = 8, BankedSecureException = 1 << 30;
        private const uint FunctionWritable = DataValueSize | Action | MatchType;
        private static readonly uint[] ComparatorIDs = { 0x58000000, 0xD0000000, 0x50000000, 0xF0000000 };
        private readonly IMachine machine;
        private readonly YuntuNVIC nvic;
        private readonly YuntuSystemClock clock;
        private readonly YuntuCortexM cpu;
        private readonly YuntuResetController resetController;
        private readonly YuntuITM itm;
        private readonly LimitTimer cycleMatchTimer;
        private readonly LimitTimer sleepOverflowTimer;
        private readonly uint[] comparatorValues = new uint[ComparatorCount];
        private readonly uint[] comparatorFunctions = new uint[ComparatorCount];
        private ulong updatedAt;
        private UInt128 cycleRate, phase, sleepPhase;
        private uint cycleCount, debugControl, periodicTraceControl, postCount;
        private byte sleepCount;
        private bool cycleCounterEnabled, processorStopped, sleepCounterEnabled, sleeping, sleepOverflowArmed, exceptionTraceEnabled;
        private bool postTraceArmed, syncTraceArmed;
    }
}
