using System;
using System.Runtime.InteropServices;
using Antmicro.Migrant;
using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.IRQControllers;
using Antmicro.Renode.Utilities.Binding;
using DWTDebugEventResult = Antmicro.Renode.Peripherals.IRQControllers.YuntuNVIC.DWTDebugEventResult;

namespace Antmicro.Renode.Peripherals.CPU
{
    public sealed class YuntuCortexM : CortexM
    {
        public YuntuCortexM(string cpuType, IMachine machine, NVIC nvic, uint? numberOfMPURegions = null)
            : base(cpuType, machine, nvic, numberOfMPURegions: numberOfMPURegions)
        {
            TlibSetNvicPriorityMask?.Invoke(YuntuNVIC.PriorityMask);
            ApplyBreakpointRouting();
            ApplyFPBBreakpoints();
            ConfigureArchitecturalDebug();
            ApplyLateArrival();
        }

        public GPIO DebugHalt { get; } = new GPIO();
        public GPIO ProcessorClockStopped { get; } = new GPIO();
        public override bool IsHalted
        {
            get => base.IsHalted;
            set
            {
                hostHalt = value;
                base.IsHalted = hostHalt || architecturalDebugHalt;
            }
        }
        internal event Action<uint> FPUExceptionFlagsChanged;
        internal event Func<uint, uint, DWTDebugEventResult> InstructionWatchpointsMatched;
        internal event Func<uint, uint, uint, uint, uint, DWTDebugEventResult> DataAccessCompleted;
        internal event Action<uint, uint> DWTExceptionTransition;

        internal void CheckPrivilegedPPBAccess(IBusPeripheral peripheral)
        {
            if(!IsPrivilegedPPBAccess(peripheral))
            {
                throw new BusAccessException(BusAccessError.GenericError);
            }
        }

        internal bool IsPrivilegedPPBAccess(IBusPeripheral peripheral)
        {
            if(!OnPossessedThread)
            {
                return true;
            }
            if(machine.GetSystemBus(peripheral).TryGetCurrentContextState<CortexM.ContextState>(out _, out var state))
            {
                return state.Privileged;
            }
            const uint unprivileged = 1;
            return CurrentException != 0 || ((uint)Control & unprivileged) == 0;
        }

        public override void Reset()
        {
            architecturalDebugHaltRequested = false;
            architecturalStepFinished = false;
            resumingWatchpoint = false;
            flashStores = null;
            flashRetry = null;
            if(timedAccess is { } pending)
            {
                SetTimingHooks(pending.Address, true);
                timedAccess = null;
            }
            base.Reset();
            SetArchitecturalDebugHalt(false);
        }

        public override ExecutionResult ExecuteInstructions(ulong instructionBudget, out ulong executedInstructions)
        {
            // Check the restored PC before entering TLib. Within a wide Thumb store
            // the exposed PC can already point at its second halfword.
            if(flashRetry is { } retry && CurrentException == retry.Exception && PC.RawValue != retry.PC)
            {
                flashRetry = null;
            }
            if(architecturalDebugHaltRequested)
            {
                // A virtual clock deadline can arrive while the core has stopped executing.
                executedInstructions = 0;
                return ExecutionResult.Interrupted;
            }
            if(TlibSetDebugStep == null || TlibConsumeDebugStepException == null ||
                NVIC is not YuntuNVIC { ArchitecturalStepActive: true } nvic)
            {
                if(resumingWatchpoint || flashRetry.HasValue || singleInstructionSRAMInjection)
                {
                    instructionBudget = Math.Min(instructionBudget, 1UL);
                }
                var result = timedAccess.HasValue
                    ? RetryTimedTransfer(instructionBudget, out executedInstructions)
                    : base.ExecuteInstructions(instructionBudget, out executedInstructions);
                resumingWatchpoint = result == ExecutionResult.StoppedAtWatchpoint && !SupportsMMIOPrefixSync;
                if(result == ExecutionResult.WaitingForInterrupt && executedInstructions != 0 && !InDebugMode
                    && !neverWaitForInterrupt && !NVIC.Lockup.IsSet && !NVIC.InSleep.IsSet && !NVIC.InDeepSleep.IsSet
                    && TlibIsWfi?.Invoke() == 1)
                {
                    // Report the retired instructions, then let TLib publish WFI entry before skipping idle time.
                    return ExecutionResult.Ok;
                }
                return result;
            }

            TlibSetDebugStep(1);
            try
            {
                var result = base.ExecuteInstructions(Math.Min(instructionBudget, 1UL), out executedInstructions);
                var steppedIntoException = TlibConsumeDebugStepException() != 0;
                var retired = executedInstructions != 0 && result is ExecutionResult.Ok or ExecutionResult.Interrupted;
                var enteredLockup = result == ExecutionResult.WaitingForInterrupt && nvic.Lockup.IsSet;
                architecturalStepFinished = steppedIntoException || (!architecturalDebugHaltRequested && (retired || enteredLockup));
                return result;
            }
            finally
            {
                TlibSetDebugStep(0);
            }
        }

        public string GetRuntimeCapabilities()
        {
            var yuntuNvic = NVIC is YuntuNVIC;
            return $"IPK_RENODE_CAPABILITIES flash_write_traps={AsFlag(TlibSetMappedWritesViaIo != null)} " +
                $"dwt_instruction_match={AsFlag(DWTInstructionCallbackSetter != null && TlibSetDwtInstructionRange != null)} " +
                $"dwt_data_watchpoints={AsFlag(DWTDataCallbackSetter != null)} " +
                $"bkpt_exception={AsFlag(yuntuNvic && TlibSetBreakpointExceptionCallback != null)} " +
                $"fpb={AsFlag(yuntuNvic && TlibSetFpbComparator != null && TlibSetFpbMatchCallback != null)} " +
                $"fpu_exception_flags={AsFlag(TlibConfigureFpuExceptionReporting != null)} " +
                $"managed_nvic_debug_mask={AsFlag(yuntuNvic && YuntuNVIC.HasManagedDebugInterruptMask)} " +
                $"architectural_debug_halt={AsFlag(yuntuNvic && TlibSetVectorCatchCallback != null)} " +
                $"mmio_prefix_sync={AsFlag(SupportsMMIOPrefixSync)}";

            static int AsFlag(bool available) => available ? 1 : 0;
        }

        public bool TrySetMappedWritesViaIo(ulong address, ulong size)
        {
            if(TlibSetMappedWritesViaIo == null)
            {
                return false;
            }
            TlibSetMappedWritesViaIo(address, size);
            FlushTlb();
            return true;
        }

        internal bool SupportsMMIOPrefixSync => TlibAccountMmioInstructionPrefix != null;
        private uint CurrentException => (uint)CPSR & ExceptionNumberMask;

        internal void SynchronizeFlashStores(ulong size)
        {
            flashStoreLimit = size;
        }

        // Stock TLib can only stop before the whole instruction. Stop before the first
        // bus write so a later STM word cannot replay the ones already staged by EFM.
        // NativeBinder selects this export before the non-virtual TranslationCPU method.
        [Export]
        private new void WriteDoubleWordToBus(ulong offset, ulong value, ulong cpuState)
        {
            if(offset < flashStoreLimit && OnPossessedThread)
            {
                if(!SupportsMMIOPrefixSync && !resumingWatchpoint)
                {
                    TlibRequestTranslationBlockInterrupt(1);
                    return;
                }
                // STM transfers words in ascending order. Renode retries the entire instruction
                // but only cancels the watched store. The earlier words already reached EFM.
                var first = flashStores is { } stores && stores.Last + sizeof(uint) == offset ? stores.First : offset;
                flashStores = (first, offset);
                if(flashRetry is { } retry && CurrentException == retry.Exception)
                {
                    if(offset >= retry.First && offset < retry.Watched)
                    {
                        return;
                    }
                    flashRetry = null;
                }
            }
            base.WriteDoubleWordToBus(offset, value, cpuState);
        }

        internal void SetSRAMInjectionActive(bool active)
        {
            // Stock TLib cannot distinguish translated loads from exception stack and
            // vector reads. Retrying those or part of an LDM could repeat ECC effects.
            var limit = active && !SupportsMMIOPrefixSync;
            if(limit && !singleInstructionSRAMInjection && !resumingWatchpoint && OnPossessedThread)
            {
                RequestTranslationBlockRestart(quiet: true);
            }
            singleInstructionSRAMInjection = limit;
        }

        internal bool DeferFlashCollision(IBusController bus, long? wordReadAddress = null)
        {
            if(!OnPossessedThread || !bus.TryGetTransactionInitiator(out var source) || source != this)
            {
                return false;
            }
            if(SupportsMMIOPrefixSync)
            {
                TrySyncTimeBeforeTimedMMIO();
                return false;
            }
            // A debugger watchpoint at this address may already have stopped the same
            // instruction. Retrying it twice would re-arm the watchpoint indefinitely.
            if(resumingWatchpoint)
            {
                return false;
            }
            if(wordReadAddress.HasValue)
            {
                // Stock TLib uses a data read for exception entry, outside the translated
                // instruction stream. Never replay a possible vector fetch as an LDR.
                var exception = CurrentException;
                if(exception != 0 && wordReadAddress.Value == VectorTableOffset + sizeof(uint) * exception)
                {
                    return false;
                }
            }
            // Stock TLib can stop before the faulting instruction, just like a watchpoint.
            // Only a collision needs this boundary, not every word of both flash arrays.
            TlibRequestTranslationBlockInterrupt(1);
            return true;
        }

        internal static YuntuCortexM SyncTimedAccess(IBusController bus)
        {
            if(!bus.TryGetTransactionInitiator(out var initiator) || initiator is not YuntuCortexM cpu || !cpu.OnPossessedThread)
            {
                return null;
            }
            if(!cpu.TrySyncTimeBeforeTimedMMIO())
            {
                cpu.SyncTime();
            }
            return cpu;
        }

        // Stock Renode retries a watched access at a block boundary, making the elapsed instructions visible to SyncTime.
        internal static void InstallTimedAccessHooks<T>(IMachine machine, T peripheral, Func<long, Access> getAccess,
            Func<long, SysbusAccessWidth> narrowWidths = null)
            where T : IBusPeripheral, IKnownSize
        {
            if(machine["sysbus.cpu"] is YuntuCortexM { SupportsMMIOPrefixSync: true })
            {
                return;
            }
            var bus = machine.SystemBus;
            foreach(var point in machine.GetPeripheralRegistrationPoints(bus, peripheral))
            {
                if(point is not BusRangeRegistration region || region.Offset != 0)
                {
                    continue;
                }
                for(var offset = 0; offset < peripheral.Size; offset += sizeof(uint))
                {
                    var access = getAccess(offset);
                    var address = region.Range.StartAddress + (uint)offset;
                    if(access == 0 || !region.Range.Contains(address))
                    {
                        continue;
                    }
                    var narrow = narrowWidths?.Invoke(offset) ?? 0;
                    bus.AddWatchpointHook(address, SysbusAccessWidth.DoubleWord | narrow, access, BeforeTimedAccess);
                    for(uint lane = 1; narrow != 0 && lane < sizeof(uint) && region.Range.Contains(address + lane); lane++)
                    {
                        var widths = lane == 2 ? narrow : narrow & SysbusAccessWidth.Byte;
                        if(widths != 0)
                        {
                            bus.AddWatchpointHook(address + lane, widths, access, BeforeTimedAccess);
                        }
                    }
                }
            }
        }

        internal static void BeforeTimedAccess(ICpuSupportingGdb cpu, ulong address, SysbusAccessWidth width, ulong value)
        {
            if(cpu is YuntuCortexM { OnPossessedThread: true } core)
            {
                core.timedAccess = (address, width);
            }
        }

        private ExecutionResult RetryTimedTransfer(ulong budget, out ulong executed)
        {
            var (address, width) = timedAccess.Value;
            timedAccess = null;
            // A second watchpoint in LDM/STM would replay every earlier word. Only silence
            // our timing hooks, and only for one instruction. VLDM/VSTM can span S0..S31.
            const int maxWords = 32;
            var words = width == SysbusAccessWidth.DoubleWord ? maxWords : 1;
            try
            {
                for(var word = 1; word < words; word++)
                {
                    SetTimingHooks(address + (uint)word * sizeof(uint), false);
                }
                return base.ExecuteInstructions(Math.Min(budget, 1UL), out executed);
            }
            finally
            {
                // Renode re-arms each visited address. Restore the others even on a fault or halt.
                for(var word = 0; word < words; word++)
                {
                    SetTimingHooks(address + (uint)word * sizeof(uint), true);
                }
            }
        }

        private void SetTimingHooks(ulong address, bool enabled)
        {
            SetHooks(Access.Read);
            SetHooks(Access.Write);

            void SetHooks(Access access)
            {
                if(!machine.SystemBus.TryGetWatchpointsAt(address, access, out var hooks))
                {
                    return;
                }
                foreach(var hook in hooks)
                {
                    if(hook.Enabled != enabled && hook.ContainsAction(BeforeTimedAccess))
                    {
                        hook.Enabled = enabled;
                    }
                }
            }
        }

        internal void InstallPeripheralHooks(Action install)
        {
            if(SupportsMMIOPrefixSync)
            {
                return;
            }
            if(OnPossessedThread)
            {
                // Changing the watched pages inside an IPC store can invalidate TLib's executing block.
                pendingPeripheralHooks += install;
                return;
            }
            install();
        }

        internal bool TrySyncTimeBeforeTimedMMIO()
        {
            if(!OnPossessedThread || TlibAccountMmioInstructionPrefix?.Invoke() != 1)
            {
                return false;
            }
            SyncTime();
            return true;
        }

        protected override void UpdateRequestedHaltedState()
        {
            base.UpdateRequestedHaltedState();
            DebugHalt.Set(IsHalted || HaltedByDebugger);
            ProcessorClockStopped.Set(!Clocked || HaltedByDebugger || architecturalDebugHalt);
            // A deferred enable loses the first grant after a halt. Non-blocking single-step
            // must still wait for Step(), and changing a latched handle would block.
            if(!HasAnyHaltingCondition && (!IsSingleStepMode || IsSingleStepBlocking)
                && TimeHandle is { Enabled: false } handle
                && (!handle.SourceSideActive || machine.LocalTimeSource.IsOnSyncPhaseThread))
            {
                handle.Enabled = true;
            }
        }

        protected override void AfterLoad(IntPtr statePtr)
        {
            base.AfterLoad(statePtr);
            TlibSetNvicPriorityMask?.Invoke(YuntuNVIC.PriorityMask);
            ConfigureFPUExceptionReporting(reportFPUExceptions);
            ApplyInstructionWatchpoints();
            ApplyDataWatchpoints();
            ApplyDWTExceptionTrace();
            ApplyBreakpointRouting();
            ApplyFPBBreakpoints();
            ConfigureArchitecturalDebug();
            ApplyLateArrival();
        }

        protected override void OnResume()
        {
            reportActiveOnExecution = true;
            base.OnResume();
        }

        protected override void OnLeavingResetState()
        {
            base.OnLeavingResetState();
            reportActiveOnExecution = true;
            if(EmulationState == EmulationCPUState.Running)
            {
                TlibScheduleResetVectorCatch?.Invoke();
            }
        }

        protected override bool ExecutionFinished(ExecutionResult result)
        {
            if(result == ExecutionResult.StoppedAtWatchpoint && flashStores is { } stores && stores.First < stores.Last
                && machine.SystemBus.TryGetWatchpointsAt(stores.Last, Access.Write, out var hooks)
                && hooks.Exists(hook => !hook.Enabled))
            {
                // A pending IRQ can run before the interrupted store resumes.
                flashRetry = (PC.RawValue, CurrentException, stores.First, stores.Last);
            }
            flashStores = null;
            if(pendingPeripheralHooks is { } install)
            {
                pendingPeripheralHooks = null;
                install();
            }
            if(reportActiveOnExecution)
            {
                reportActiveOnExecution = false;
                // After a halt or reset the time source can still be waiting for an already active CPU.
                if(TimeHandle is { SinkSideActive: true } handle)
                {
                    handle.TimeSource.ReportHandleActive();
                }
            }
            if(architecturalStepFinished)
            {
                architecturalStepFinished = false;
                architecturalDebugHaltRequested = false;
                ((YuntuNVIC)NVIC).CompleteArchitecturalStep();
                SetArchitecturalDebugHalt(true);
                return true;
            }
            if(architecturalDebugHaltRequested)
            {
                architecturalDebugHaltRequested = false;
                SetArchitecturalDebugHalt(true);
                return true;
            }
            return base.ExecutionFinished(result);
        }

        private void ConfigureArchitecturalDebug()
        {
            if(NVIC is not YuntuNVIC nvic)
            {
                return;
            }
            if(TlibSetDwtMonitorReadyCallback != null)
            {
                queryDWTMonitorReady ??= originalException => nvic.IsDWTMonitorReady(originalException) ? 1u : 0u;
                TlibSetDwtMonitorReadyCallback(Marshal.GetFunctionPointerForDelegate(queryDWTMonitorReady));
            }
            if(TlibSetVectorCatchCallback == null)
            {
                return;
            }
            nvic.AttachArchitecturalDebug(SetArchitecturalDebugHalt, GetExecutedInstructionCount, ReadDebugRegister, WriteDebugRegister,
                dwtHaltingSupported: TlibRequestDwtHaltAfterInstruction != null);
            observeVectorCatch ??= (vector, causeMask) =>
            {
                // The native exception entry must finish and unwind before stopping the CPU.
                var halt = nvic.TryHaltForVectorCatch(vector, causeMask);
                architecturalDebugHaltRequested |= halt;
                return halt ? 1u : 0u;
            };
            TlibSetVectorCatchCallback(Marshal.GetFunctionPointerForDelegate(observeVectorCatch));
        }

        private void ApplyLateArrival()
        {
            if(TlibSetLateArrivalCallback != null && NVIC is YuntuNVIC nvic)
            {
                takeLateArrival ??= nvic.TakeLateArrivingException;
                TlibSetLateArrivalCallback(Marshal.GetFunctionPointerForDelegate(takeLateArrival));
            }
        }

        private uint? ReadDebugRegister(uint selector)
        {
            switch(selector)
            {
                case DebugPackedState:
                    return (uint)Control << 24 | (uint)FAULTMASK << 16 | (uint)BasePri << 8 | (uint)PRIMASK;
                case DebugMainStackLimit:
                case DebugProcessStackLimit:
                    return TlibGetDebugStackLimit?.Invoke(selector - DebugMainStackLimit);
                case DebugFPSCR:
                    return (uint)GetRegister((int)CortexMRegisters.FPSCR) & FPSCRImplementedMask;
                default:
                    return GetDebugRegister(selector) is CortexMRegisters register ? (uint)GetRegister((int)register) : null;
            }
        }

        private void WriteDebugRegister(uint selector, uint value)
        {
            switch(selector)
            {
                case DebugReturnAddress:
                    // DCRSR sets the next address independently of EPSR.T.
                    SetRegister((int)CortexMRegisters.PC, value & ~1u);
                    break;
                case DebugXPSR:
                    // A debug write updates APSR and EPSR. Leave the active exception intact.
                    SetRegister((int)CortexMRegisters.CPSR, (value & ~ExceptionNumberMask) | ((uint)CPSR & ExceptionNumberMask));
                    break;
                case DebugPackedState:
                    if(TlibSetDebugControl != null)
                    {
                        TlibSetDebugControl(value >> 24);
                        FAULTMASK = (value >> 16) & 1u;
                        BasePri = (value >> 8) & YuntuNVIC.PriorityMask;
                        PRIMASK = value & 1u;
                    }
                    break;
                case DebugMainStackLimit:
                case DebugProcessStackLimit:
                    TlibSetDebugStackLimit?.Invoke(selector - DebugMainStackLimit, value);
                    break;
                case DebugFPSCR:
                    SetRegister((int)CortexMRegisters.FPSCR, value & FPSCRImplementedMask);
                    break;
                default:
                    if(GetDebugRegister(selector) is CortexMRegisters register)
                    {
                        SetRegister((int)register, value);
                    }
                    break;
            }
        }

        private static CortexMRegisters? GetDebugRegister(uint selector) => selector switch
        {
            <= DebugReturnAddress => (CortexMRegisters)selector, // R0–R14 and the current instruction address.
            DebugXPSR => CortexMRegisters.CPSR,
            DebugMainStack => CortexMRegisters.MSPCURR,
            DebugProcessStack => CortexMRegisters.PSPCURR,
            >= DebugS0 and <= DebugS31 => CortexMRegisters.S0 + (int)(selector - DebugS0),
            _ => null,
        };

        private ulong GetExecutedInstructionCount() => ExecutedInstructions;

        private void SetArchitecturalDebugHalt(bool halted)
        {
            if(architecturalDebugHalt == halted)
            {
                return;
            }
            architecturalDebugHalt = halted;
            base.IsHalted = halted || hostHalt;
            ProcessorClockStopped.Set(!Clocked || HaltedByDebugger || halted);
        }

        private void ApplyBreakpointRouting()
        {
            if(TlibSetBreakpointExceptionCallback == null || NVIC is not YuntuNVIC nvic)
            {
                return;
            }
            routeBreakpointException ??= () =>
            {
                var result = nvic.RouteBreakpointException();
                architecturalDebugHaltRequested |= result == HaltForBreakpoint;
                return result;
            };
            TlibSetBreakpointExceptionCallback(Marshal.GetFunctionPointerForDelegate(routeBreakpointException));
        }

        internal void ConfigureFPBBreakpoints(ReadOnlySpan<uint> comparators)
        {
            if(TlibSetFpbComparator == null || TlibSetFpbMatchCallback == null || comparators.SequenceEqual(fpbComparators))
            {
                return;
            }
            comparators.CopyTo(fpbComparators);
            ApplyFPBBreakpoints();
            RequestTranslationBlockRestart(quiet: true);
            RequestTranslationCacheClearing();
        }

        private void ApplyFPBBreakpoints()
        {
            if(TlibSetFpbComparator == null || TlibSetFpbMatchCallback == null || NVIC is not YuntuNVIC nvic)
            {
                return;
            }
            routeFPBBreakpoint ??= _ =>
            {
                var result = nvic.RouteFPBBreakpoint();
                architecturalDebugHaltRequested |= result == HaltForBreakpoint;
                return result;
            };
            for(var index = 0; index < fpbComparators.Length; index++)
            {
                TlibSetFpbComparator((uint)index, fpbComparators[index]);
            }
            TlibSetFpbMatchCallback(Marshal.GetFunctionPointerForDelegate(routeFPBBreakpoint));
        }

        internal void HaltForDWTCycleMatch()
        {
            if(OnPossessedThread)
            {
                architecturalDebugHaltRequested = true;
                TlibRequestDwtHaltAfterInstruction?.Invoke();
                return;
            }
            if(machine.IsPaused)
            {
                SetArchitecturalDebugHalt(true);
                return;
            }
            machine.LocalTimeSource.ExecuteInNearestSyncedState(_ =>
            {
                if(NVIC is YuntuNVIC { ArchitecturalDebugHalted: true })
                {
                    SetArchitecturalDebugHalt(true);
                }
            }, executeImmediately: true);
        }

        private uint ObserveDWTDebugAction(DWTDebugEventResult action)
        {
            architecturalDebugHaltRequested |= action == DWTDebugEventResult.Halt;
            return (uint)action;
        }

        internal void ConfigureInstructionWatchpoints(ReadOnlySpan<(uint First, uint Last)> ranges)
        {
            if(DWTInstructionCallbackSetter == null || TlibSetDwtInstructionRange == null ||
                ranges.SequenceEqual(instructionWatchpointRanges))
            {
                return;
            }
            instructionWatchpointRanges ??= new (uint First, uint Last)[ranges.Length];
            ranges.CopyTo(instructionWatchpointRanges);
            ApplyInstructionWatchpoints();
            // The current MMIO store must retire before executing more code under the new ranges.
            RequestTranslationBlockRestart(quiet: true);
            RequestTranslationCacheClearing();
        }

        private void ApplyInstructionWatchpoints()
        {
            var setCallback = DWTInstructionCallbackSetter;
            if(instructionWatchpointRanges == null || setCallback == null ||
                TlibSetDwtInstructionRange == null)
            {
                return;
            }
            var enabled = false;
            for(var index = 0; index < instructionWatchpointRanges.Length; index++)
            {
                var (first, last) = instructionWatchpointRanges[index];
                enabled |= first <= last;
                TlibSetDwtInstructionRange((uint)index, first, last);
            }
            setCallback(enabled ? Marshal.GetFunctionPointerForDelegate(DWTInstructionCallback) : IntPtr.Zero);
        }

        private Action<IntPtr> DWTInstructionCallbackSetter => TlibSetDwtInstructionTraceCallback ?? TlibSetDwtInstructionMatchCallback;

        private Delegate DWTInstructionCallback => TlibSetDwtInstructionTraceCallback != null
            ? (reportInstructionTrace ??= ReportDWTInstructionMatch)
            : (reportInstructionMatch ??= mask => ReportDWTInstructionMatch(mask, NoDWTInstructionPC));

        private uint ReportDWTInstructionMatch(uint mask, uint instructionPC)
            => ObserveDWTDebugAction(InstructionWatchpointsMatched?.Invoke(mask, instructionPC) ?? DWTDebugEventResult.None);

        internal void ConfigureDataWatchpoints(bool enabled)
        {
            if(reportDataAccesses == enabled || DWTDataCallbackSetter == null)
            {
                return;
            }
            reportDataAccesses = enabled;
            ApplyDataWatchpoints();
            RequestTranslationBlockRestart(quiet: true);
            RequestTranslationCacheClearing();
        }

        private void ApplyDataWatchpoints()
        {
            DWTDataCallbackSetter?.Invoke(reportDataAccesses ? Marshal.GetFunctionPointerForDelegate(DWTDataCallback) : IntPtr.Zero);
        }

        private Action<IntPtr> DWTDataCallbackSetter => TlibSetDwtDataTraceCallback ?? TlibSetDwtDataAccessCallback;

        private Delegate DWTDataCallback => TlibSetDwtDataTraceCallback != null
            ? (reportDataTrace ??= ReportDWTDataAccess)
            : (reportDataAccess ??= (address, value, bytes, flags) => ReportDWTDataAccess(address, value, bytes, flags, NoDWTInstructionPC));

        private uint ReportDWTDataAccess(uint address, uint value, uint bytes, uint flags, uint instructionPC)
            => ObserveDWTDebugAction(DataAccessCompleted?.Invoke(address, value, bytes, flags, instructionPC) ?? DWTDebugEventResult.None);

        internal void ConfigureDWTExceptionTrace(bool enabled)
        {
            if(reportDWTExceptions == enabled || TlibSetDwtExceptionTraceCallback == null)
            {
                return;
            }
            reportDWTExceptions = enabled;
            ApplyDWTExceptionTrace();
        }

        private void ApplyDWTExceptionTrace()
        {
            if(TlibSetDwtExceptionTraceCallback == null)
            {
                return;
            }
            if(reportDWTExceptions)
            {
                reportDWTException ??= PublishDWTExceptionTrace;
            }
            TlibSetDwtExceptionTraceCallback(reportDWTExceptions ? Marshal.GetFunctionPointerForDelegate(reportDWTException) : IntPtr.Zero);
        }

        private void PublishDWTExceptionTrace(uint kind, uint exception)
        {
            try
            {
                DWTExceptionTransition?.Invoke(kind, exception);
            }
            catch(Exception error)
            {
                // This callback is invoked directly by TLib, outside NativeBinder's export wrapper.
                this.Log(LogLevel.Error, "DWT exception trace consumer failed: {0}", error.Message);
            }
        }

        internal uint ConfigureFPUExceptionReporting(bool enabled)
        {
            var changed = reportFPUExceptions != enabled;
            reportFPUExceptions = enabled;
            if(TlibConfigureFpuExceptionReporting == null)
            {
                return 0;
            }
            if(enabled && reportFPUExceptionFlags == null)
            {
                reportFPUExceptionFlags = flags => FPUExceptionFlagsChanged?.Invoke(flags);
            }
            var callback = enabled ? Marshal.GetFunctionPointerForDelegate(reportFPUExceptionFlags) : IntPtr.Zero;
            var currentFlags = TlibConfigureFpuExceptionReporting(callback);
            if(changed)
            {
                RequestTranslationBlockRestart(quiet: true);
            }
            return currentFlags;
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void ReportFPUExceptionFlags(uint flags);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate uint ReportInstructionMatch(uint mask);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate uint ReportDataAccess(uint address, uint value, uint bytes, uint flags);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate uint ReportInstructionTrace(uint mask, uint instructionPC);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate uint ReportDataTrace(uint address, uint value, uint bytes, uint flags, uint instructionPC);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void ReportDWTException(uint kind, uint exception);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate uint QueryDWTMonitorReady(int originalException);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate uint TakeLateArrival(int originalException);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate uint RouteBreakpointException();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate uint RouteFPBBreakpoint(uint address);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate uint ObserveVectorCatch(uint vector, uint causeMask);

        [Transient]
        private ReportFPUExceptionFlags reportFPUExceptionFlags;
        [Transient]
        private ReportInstructionMatch reportInstructionMatch;
        [Transient]
        private ReportDataAccess reportDataAccess;
        [Transient]
        private ReportInstructionTrace reportInstructionTrace;
        [Transient]
        private ReportDataTrace reportDataTrace;
        [Transient]
        private ReportDWTException reportDWTException;
        [Transient]
        private QueryDWTMonitorReady queryDWTMonitorReady;
        [Transient]
        private TakeLateArrival takeLateArrival;
        [Transient]
        private RouteBreakpointException routeBreakpointException;
        [Transient]
        private ObserveVectorCatch observeVectorCatch;
        [Transient]
        private RouteFPBBreakpoint routeFPBBreakpoint;
        private readonly uint[] fpbComparators = new uint[FPBComparatorCount];
        internal const int FPBComparatorCount = 8;
        internal const uint NoDWTInstructionPC = uint.MaxValue;
        private bool reportFPUExceptions;
        private bool reportDataAccesses;
        private bool reportDWTExceptions;
        private const uint DebugReturnAddress = 15, DebugXPSR = 16, DebugMainStack = 17, DebugProcessStack = 18;
        private const uint DebugPackedState = 20, DebugMainStackLimit = 30, DebugProcessStackLimit = 31, DebugFPSCR = 33;
        private const uint DebugS0 = 64, DebugS31 = 95;
        private const uint ExceptionNumberMask = 0x1FF, FPSCRImplementedMask = 0xF7C0009F;
        private const uint HaltForBreakpoint = uint.MaxValue;
        private Action pendingPeripheralHooks;
        private ulong flashStoreLimit;
        private (ulong First, ulong Last)? flashStores;
        private (ulong PC, uint Exception, ulong First, ulong Watched)? flashRetry;
        private bool resumingWatchpoint, singleInstructionSRAMInjection;
        private (ulong Address, SysbusAccessWidth Width)? timedAccess;
        private bool reportActiveOnExecution;
        private bool hostHalt, architecturalDebugHalt, architecturalDebugHaltRequested, architecturalStepFinished;
        private (uint First, uint Last)[] instructionWatchpointRanges;

        [Import(Optional = true)]
        private readonly Func<int> TlibIsWfi;

        [Import(Optional = true)]
        private readonly Action<ulong, ulong> TlibSetMappedWritesViaIo;

        [Import(Optional = true)]
        private readonly Func<int> TlibAccountMmioInstructionPrefix;

        [Import(Optional = true)]
        private readonly Action<uint> TlibSetNvicPriorityMask;

        [Import(Optional = true)]
        private readonly Func<IntPtr, uint> TlibConfigureFpuExceptionReporting;

        [Import(Optional = true)]
        private readonly Action<IntPtr> TlibSetDwtInstructionMatchCallback;

        [Import(Optional = true)]
        private readonly Action<IntPtr> TlibSetDwtInstructionTraceCallback;

        [Import(Optional = true)]
        private readonly Action<uint, uint, uint> TlibSetDwtInstructionRange;

        [Import(Optional = true)]
        private readonly Action<IntPtr> TlibSetDwtDataAccessCallback;

        [Import(Optional = true)]
        private readonly Action<IntPtr> TlibSetDwtDataTraceCallback;

        [Import(Optional = true)]
        private readonly Action<IntPtr> TlibSetDwtExceptionTraceCallback;

        [Import(Optional = true)]
        private readonly Action<IntPtr> TlibSetDwtMonitorReadyCallback;

        [Import(Optional = true)]
        private readonly Action<IntPtr> TlibSetLateArrivalCallback;

        [Import(Optional = true)]
        private readonly Action<IntPtr> TlibSetBreakpointExceptionCallback;

        [Import(Optional = true)]
        private readonly Action<IntPtr> TlibSetFpbMatchCallback;

        [Import(Optional = true)]
        private readonly Action<uint, uint> TlibSetFpbComparator;

        [Import(Optional = true)]
        private readonly Action<IntPtr> TlibSetVectorCatchCallback;

        [Import(Optional = true)]
        private readonly Action TlibRequestDwtHaltAfterInstruction;

        [Import(Optional = true)]
        private readonly Action<uint> TlibSetDebugStep;

        [Import(Optional = true)]
        private readonly Func<uint> TlibConsumeDebugStepException;

        [Import(Optional = true)]
        private readonly Action<uint> TlibSetDebugControl;

        [Import(Optional = true)]
        private readonly Func<uint, uint> TlibGetDebugStackLimit;

        [Import(Optional = true)]
        private readonly Action<uint, uint> TlibSetDebugStackLimit;

        [Import(Optional = true)]
        private readonly Action TlibScheduleResetVectorCatch;
    }
}
