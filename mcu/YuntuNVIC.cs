using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Antmicro.Migrant;
using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Extensions;
using Antmicro.Renode.Peripherals.Bus;

namespace Antmicro.Renode.Peripherals.IRQControllers
{
    public sealed class YuntuNVIC : NVIC, IBytePeripheral, IWordPeripheral, IDoubleWordPeripheral, IGPIOReceiver
    {
        public YuntuNVIC(IMachine machine, ulong systickFrequency) : base(machine, systickFrequency, PriorityMask)
        {
            this.machine = machine;
        }

        internal static bool HasManagedDebugInterruptMask => setRenodeDebugInterruptMask != null;

        public byte ReadByte(long offset) => this.ReadByteUsingDoubleWord(offset);

        public ushort ReadWord(long offset) => this.ReadWordUsingDoubleWord(offset);

        public void WriteByte(long offset, byte value)
        {
            if((offset & ~3L) == ConfigurableFaultStatus)
            {
                // CFSR uses write-one-to-clear bits. Replaying the other bytes would clear their faults.
                WriteDoubleWord(ConfigurableFaultStatus, (uint)value << ((int)(offset & 3) * 8));
                return;
            }
            this.WriteByteUsingDoubleWord(offset, value);
        }

        public void WriteWord(long offset, ushort value)
        {
            if((offset & ~3L) == ConfigurableFaultStatus)
            {
                WriteDoubleWord(ConfigurableFaultStatus, (uint)value << ((int)(offset & 3) * 8));
                return;
            }
            this.WriteWordUsingDoubleWord(offset, value);
        }

        public new uint ReadDoubleWord(long offset)
        {
            return offset switch
            {
                InterruptControllerType => ExternalInterruptLines / 32 - 1,
                AuxiliaryControl => FPUExceptionOutputsDisabled ? DisableFPUExceptionOutputs : 0,
                Cpuid => CortexM33R0P4,
                InterruptControlState => ReadInterruptControlState(),
                SystemHandlerControlState => ReadSystemHandlerControlState(),
                HardFaultStatus => ReadHardFaultStatus(),
                DebugFaultStatus => debugFaultStatus,
                ProcessorFeature0 => 0x00000030,
                MemoryModelFeature2 => 0x01000000,
                InstructionSetAttributes4 => 0x01310132,
                DebugHaltingControlStatus => ReadDebugHaltingControlStatus(),
                DebugCoreRegisterSelect => 0,
                DebugCoreRegisterData => debugRegisterData,
                DebugMonitorControl => ReadDebugMonitorControl(),
                _ when IsUnimplementedInterruptRegister(offset) => 0,
                _ => base.ReadDoubleWord(offset),
            };
        }

        public new void WriteDoubleWord(long offset, uint value)
        {
            if(offset == AuxiliaryControl)
            {
                var disable = (value & DisableFPUExceptionOutputs) != 0;
                if(disable != FPUExceptionOutputsDisabled)
                {
                    FPUExceptionOutputsDisabled = disable;
                    FPUExceptionOutputControlChanged?.Invoke();
                }
                return;
            }
            if(offset is ProcessorFeature0 or MemoryModelFeature2 or InstructionSetAttributes4 ||
                IsUnimplementedInterruptRegister(offset))
            {
                return;
            }
            if(offset == SystemHandlerPriority3)
            {
                WriteInternalPriorities(this, DebugMonitorVector, false, value & 0xFFFF00FF, false);
                return;
            }
            if(offset == HardFaultStatus)
            {
                if((value & HardFaultDebugEvent) != 0)
                {
                    hardFaultDebugEvent = false;
                }
                base.WriteDoubleWord(offset, value & ~HardFaultDebugEvent);
                return;
            }
            if(offset == DebugFaultStatus)
            {
                debugFaultStatus &= ~value;
                return;
            }
            if(offset == DebugHaltingControlStatus)
            {
                WriteDebugHaltingControlStatus(value);
                return;
            }
            if(offset == DebugCoreRegisterSelect)
            {
                WriteDebugCoreRegisterSelect(value);
                return;
            }
            if(offset == DebugCoreRegisterData)
            {
                debugRegisterData = value;
                return;
            }
            if(offset == DebugMonitorControl)
            {
                var traceWasEnabled = DebugTraceEnabled;
                // Renode's normal write path also runs the DWT's DEMCR hook.
                base.WriteDoubleWord(offset, value);
                debugColdControl = value & ColdDebugControlMask;
                DebugMonitorEnabled = (value & MonitorEnable) != 0;
                debugMonitorRequest = (value & MonitorRequest) != 0;
                if((value & MonitorPending) != 0)
                {
                    SetPendingIRQ(DebugMonitorVector);
                }
                else if(DebugMonitorPending)
                {
                    ClearExceptionPending(this, DebugMonitorVector);
                    FindPendingInterrupt();
                }
                if(traceWasEnabled != DebugTraceEnabled)
                {
                    DebugTraceStateChanged?.Invoke();
                }
                return;
            }
            if(offset == SoftwareTriggerInterrupt)
            {
                value &= SoftwareInterruptIdMask;
                if(value >= ExternalInterruptLines)
                {
                    return;
                }
            }
            base.WriteDoubleWord(offset, value);
            if(offset == SystemHandlerControlState ||
                (offset == InterruptControlState && (value & ClearSystemPendingMask) != 0))
            {
                // The base registers can clear pending exceptions without refreshing the signals to the core.
                FindPendingInterrupt();
            }
        }

        public new void OnGPIO(int number, bool value)
        {
            if(InPowerDown || (uint)number >= ExternalInterruptLines)
            {
                return;
            }
            base.OnGPIO(number, value);
            if(value)
            {
                ExternalIRQAsserted?.Invoke(number);
            }
        }

        internal bool InPowerDown { get; set; }
        internal bool FPUExceptionOutputsDisabled { get; private set; }
        internal bool DebugTraceEnabled => (debugColdControl & TraceEnable) != 0;
        internal bool DebugMonitorEnabled { get; private set; }
        internal bool DWTHaltingDebugEnabled => dwtHaltingSupported && haltingDebugEnabled;
        internal bool ArchitecturalDebugHalted => debugHalted;
        internal bool ArchitecturalStepActive => debugStepActive && !debugHaltRequested;
        internal event Action DWTHaltingDebugChanged;
        internal event Action DebugTraceStateChanged;
        internal event Action ArchitecturalDebugExited;
        internal event Action FPUExceptionOutputControlChanged;
        internal event Action<int> ExternalIRQAsserted;

        public new void Reset()
        {
            var interruptsWereMasked = DebugInterruptsMasked;
            var dwtHaltingWasEnabled = DWTHaltingDebugEnabled;
            base.Reset();
            // CIM resets its source masks in the same machine reset.
            FPUExceptionOutputsDisabled = false;
            DebugMonitorEnabled = false;
            debugMonitorRequest = false;
            hardFaultDebugEvent = false;
            debugHalted = false;
            debugHaltRequested = false;
            debugStepActive = false;
            debugHaltingStickyStatus = ResetSticky;
            debugRegisterData = 0;
            debugRegisterTransferInProgress = false;
            lastObservedInstructions = 0;
            var softwareReset = softwareResetInProgress?.Invoke() == true;
            if(!softwareReset)
            {
                debugColdControl = 0;
                debugFaultStatus = 0;
                haltingDebugEnabled = false;
                debugStepEnabled = false;
                debugInterruptMaskEnabled = false;
            }
            RefreshDebugInterruptMask(interruptsWereMasked);
            resetVectorCatchArmed = softwareReset && haltingDebugEnabled && (debugColdControl & ResetVectorCatch) != 0;
            NotifyDWTHaltingChange(dwtHaltingWasEnabled);
        }

        internal void AttachSoftwareResetProbe(Func<bool> isSoftwareResetInProgress)
            => softwareResetInProgress = isSoftwareResetInProgress;

        internal void AttachArchitecturalDebug(Action<bool> setDebugHalted, Func<ulong> executedInstructions,
            Func<uint, uint?> readDebugRegister, Action<uint, uint> writeDebugRegister, bool dwtHaltingSupported = false)
        {
            var dwtHaltingWasEnabled = DWTHaltingDebugEnabled;
            this.setDebugHalted = setDebugHalted;
            this.executedInstructions = executedInstructions;
            this.readDebugRegister = readDebugRegister;
            this.writeDebugRegister = writeDebugRegister;
            this.dwtHaltingSupported = dwtHaltingSupported && setDebugHalted != null;
            lastObservedInstructions = executedInstructions();
            NotifyDWTHaltingChange(dwtHaltingWasEnabled);
        }

        internal bool TryHaltForVectorCatch(uint vector, uint causeMask)
        {
            if(vector == ResetVector)
            {
                if(!resetVectorCatchArmed)
                {
                    return false;
                }
                resetVectorCatchArmed = false;
                causeMask &= ResetVectorCatch;
            }
            else
            {
                if(vector is < HardFaultVector or > UsageFaultVector)
                {
                    return false;
                }
                causeMask &= VectorCatchMask & ~ResetVectorCatch;
            }
            if(!CanEnterDebugState)
            {
                return false;
            }
            if(vector == HardFaultVector)
            {
                // VectorCatchDebug() tests both sticky HFSR causes at exception entry.
                var status = ReadHardFaultStatus();
                causeMask = 0;
                if((status & (HardFaultForced | HardFaultDebugEvent)) != 0)
                {
                    causeMask |= HardErrorVectorCatch;
                }
                if((status & HardFaultVectorTable) != 0)
                {
                    causeMask |= InterruptErrorVectorCatch;
                }
            }
            if((debugColdControl & causeMask) == 0)
            {
                return false;
            }
            EnterDebugState(VectorCatch);
            return true;
        }

        internal uint RouteBreakpointException()
        {
            if(CanEnterDebugState)
            {
                EnterDebugState(Breakpoint);
                return uint.MaxValue;
            }
            debugFaultStatus |= Breakpoint;
            if(DebugMonitorEnabled && CanExceptionPreempt(this, DebugMonitorVector, null))
            {
                SetPendingIRQ(DebugMonitorVector);
                return DebugMonitorVector;
            }
            if(!CanExceptionPreempt(this, HardFaultVector, null))
            {
                return 0; // Neither handler can preempt. The core enters Lockup.
            }
            // Breakpoint escalation records DEBUGEVT independently of FORCED.
            hardFaultDebugEvent = true;
            SetPendingIRQ(HardFaultVector);
            return HardFaultVector;
        }

        internal uint RouteFPBBreakpoint()
        {
            if(CanEnterDebugState)
            {
                EnterDebugState(Breakpoint);
                return uint.MaxValue;
            }
            if(debugHalted || !DebugMonitorEnabled || !CanExceptionPreempt(this, DebugMonitorVector, null))
            {
                return 0;
            }
            debugFaultStatus |= Breakpoint;
            SetPendingIRQ(DebugMonitorVector);
            return DebugMonitorVector;
        }

        internal void CompleteArchitecturalStep()
        {
            if(ArchitecturalStepActive)
            {
                EnterDebugState(HaltedEvent);
            }
        }

        internal bool IsDWTMonitorReady(int acknowledgedException)
            => !haltingDebugEnabled && !debugHalted && DebugMonitorEnabled && CanDWTDebugMonitorPreempt(acknowledgedException);

        internal uint TakeLateArrivingException(int originalException)
        {
            // Use the same lock as FindPendingInterrupt and AcknowledgeIRQ for the entire replacement.
            var irqStates = irqStateLock ??= irqStatesField.GetValue(this);
            lock(irqStates)
            {
                if(!GetActiveExceptionStack(this).TryPeek(out var active) || active != originalException ||
                    FindPendingInterrupt() is not int candidate || !CanExceptionPreempt(this, candidate, null))
                {
                    return 0;
                }

                RestoreAcknowledgedException(this, originalException);
                return (uint)AcknowledgeIRQ().Value;
            }
        }

        private bool TryPendDWTDebugMonitor(int acknowledgedException, bool lazyFP, bool monitorReady)
        {
            if(debugHalted || !DebugMonitorEnabled || !(lazyFP ? monitorReady : CanDWTDebugMonitorPreempt(acknowledgedException)))
            {
                return false;
            }
            debugFaultStatus |= DWTTrap;
            SetPendingIRQ(DebugMonitorVector);
            return true;
        }

        internal DWTDebugEventResult RouteDWTDebugEvent(int acknowledgedException = 0, bool lazyFP = false, bool monitorReady = false)
        {
            if(DWTHaltingDebugEnabled && CanEnterDebugState)
            {
                EnterDebugState(DWTTrap);
                return DWTDebugEventResult.Halt;
            }
            return TryPendDWTDebugMonitor(acknowledgedException, lazyFP, monitorReady)
                ? DWTDebugEventResult.DebugMonitor : DWTDebugEventResult.None;
        }

        private bool CanDWTDebugMonitorPreempt(int acknowledgedException)
            => acknowledgedException == 0 ? CanExceptionPreempt(this, DebugMonitorVector, null)
                : CanExceptionPreemptBeforeOriginal(this, DebugMonitorVector, acknowledgedException);

        internal void SetExternalNMI(bool asserted)
        {
            if(!InPowerDown || !asserted)
            {
                base.OnGPIO(NMIInput, asserted);
            }
        }

        private uint ReadInterruptControlState()
        {
            // FindPendingInterrupt filters by preemption and drives IRQ. Reading ICSR must only observe the queue.
            var irqStates = irqStateLock ??= irqStatesField.GetValue(this);
            lock(irqStates)
            {
                var active = GetActiveExceptionStack(this);
                var value = active.TryPeek(out var current) ? (uint)current : 0u;
                if(active.Count <= 1)
                {
                    value |= ReturnToBase;
                }
                var pending = 0;
                foreach(var vector in GetPendingInterrupts())
                {
                    if(vector >= FirstExternalVector + ExternalInterruptLines)
                    {
                        continue;
                    }
                    if(vector >= FirstExternalVector)
                    {
                        value |= ExternalInterruptPending;
                        var irq = vector - FirstExternalVector;
                        var enabled = base.ReadDoubleWord(SetEnable + irq / 32 * sizeof(uint));
                        if((enabled & (1u << (irq % 32))) == 0)
                        {
                            continue;
                        }
                    }
                    else
                    {
                        value |= vector switch
                        {
                            NMIVector => 1u << 31,
                            PendSVVector => 1u << 28,
                            SysTickVector => 1u << 26,
                            _ => 0u,
                        };
                    }
                    if(DebugInterruptsMasked && vector >= PendSVVector)
                    {
                        continue;
                    }
                    // An active vector can be pending again, but cannot preempt itself on debug exit.
                    if(debugHalted && (!Lockup.IsSet || vector == NMIVector) && CanExceptionPreempt(this, vector, null))
                    {
                        value |= InterruptPreempt;
                    }
                    if(pending == 0 || HasHigherPriority(this, vector, pending))
                    {
                        pending = vector;
                    }
                }
                return value | (uint)pending << 12;
            }
        }

        private uint ReadDebugMonitorControl()
        {
            var value = debugColdControl;
            if(DebugMonitorEnabled)
            {
                value |= MonitorEnable;
            }
            if(DebugMonitorPending)
            {
                value |= MonitorPending;
            }
            if(debugMonitorRequest)
            {
                value |= MonitorRequest;
            }
            return value;
        }

        private uint ReadHardFaultStatus()
            => (base.ReadDoubleWord(HardFaultStatus) & ~HardFaultDebugEvent) | (hardFaultDebugEvent ? HardFaultDebugEvent : 0);

        private uint ReadDebugHaltingControlStatus()
        {
            var value = debugHaltingStickyStatus;
            debugHaltingStickyStatus = 0;
            if(haltingDebugEnabled)
            {
                value |= HaltingDebugEnable;
                if(debugHaltRequested)
                {
                    value |= HaltRequest;
                }
                if(debugStepEnabled)
                {
                    value |= StepEnable;
                }
                if(DebugInterruptsMasked)
                {
                    value |= MaskInterrupts;
                }
            }
            else
            {
                value &= ~RestartSticky;
            }
            if(debugHalted)
            {
                value |= Halted;
                if(!debugRegisterTransferInProgress)
                {
                    value |= RegisterReady;
                }
            }
            else
            {
                if(InSleep.IsSet)
                {
                    value |= Sleeping;
                }
                if(Lockup.IsSet && !IsGuestDebugAccess)
                {
                    value |= LockedUp;
                }
            }
            var instructions = executedInstructions?.Invoke() ?? 0;
            if(instructions > lastObservedInstructions)
            {
                value |= RetireSticky;
            }
            lastObservedInstructions = instructions;
            return value;
        }

        private void WriteDebugCoreRegisterSelect(uint value)
        {
            if(!debugHalted || debugRegisterTransferInProgress || IsGuestDebugAccess)
            {
                return;
            }
            var selector = value & DebugRegisterSelectorMask;
            debugRegisterTransferInProgress = true;
            try
            {
                if((value & DebugRegisterWrite) != 0)
                {
                    writeDebugRegister?.Invoke(selector, debugRegisterData);
                }
                else
                {
                    debugRegisterData = readDebugRegister?.Invoke(selector) ?? debugRegisterData;
                }
            }
            finally
            {
                debugRegisterTransferInProgress = false;
            }
        }

        private void WriteDebugHaltingControlStatus(uint value)
        {
            if((value >> 16) != DebugKey)
            {
                return;
            }
            var fromGuest = IsGuestDebugAccess;
            if(!fromGuest)
            {
                var interruptsWereMasked = DebugInterruptsMasked;
                var dwtHaltingWasEnabled = DWTHaltingDebugEnabled;
                haltingDebugEnabled = (value & HaltingDebugEnable) != 0;
                if(!haltingDebugEnabled)
                {
                    debugStepEnabled = debugStepActive = false;
                    debugInterruptMaskEnabled = false;
                }
                else if(debugHalted && debugHaltRequested)
                {
                    debugStepEnabled = (value & StepEnable) != 0;
                    // Changing C_MASKINTS and leaving Debug state require separate writes.
                    if((value & HaltRequest) != 0 && setRenodeDebugInterruptMask != null)
                    {
                        debugInterruptMaskEnabled = (value & MaskInterrupts) != 0;
                    }
                }
                RefreshDebugInterruptMask(interruptsWereMasked);
                NotifyDWTHaltingChange(dwtHaltingWasEnabled);
            }
            var halt = setDebugHalted != null && haltingDebugEnabled && (value & HaltRequest) != 0;
            if(halt && !debugHaltRequested)
            {
                debugFaultStatus |= HaltedEvent;
            }
            debugHaltRequested = halt;
            if(fromGuest && debugHaltRequested != debugHalted)
            {
                machine.LocalTimeSource.ExecuteInNearestSyncedState(_ => ApplyDebugHaltRequest());
            }
            else
            {
                ApplyDebugHaltRequest();
            }
        }

        private void ApplyDebugHaltRequest()
        {
            if(debugHalted == debugHaltRequested)
            {
                return;
            }
            debugHalted = debugHaltRequested;
            debugStepActive = !debugHalted && haltingDebugEnabled && debugStepEnabled;
            if(!debugHalted)
            {
                debugHaltingStickyStatus |= RestartSticky;
            }
            setDebugHalted?.Invoke(debugHalted);
            if(!debugHalted)
            {
                ArchitecturalDebugExited?.Invoke();
            }
        }

        private void RefreshDebugInterruptMask(bool interruptsWereMasked)
        {
            var masked = DebugInterruptsMasked;
            if(masked != interruptsWereMasked)
            {
                setRenodeDebugInterruptMask?.Invoke(this, masked);
            }
        }

        private void NotifyDWTHaltingChange(bool dwtHaltingWasEnabled)
        {
            if(dwtHaltingWasEnabled != DWTHaltingDebugEnabled)
            {
                DWTHaltingDebugChanged?.Invoke();
            }
        }

        private void EnterDebugState(uint cause)
        {
            debugFaultStatus |= cause;
            debugHaltRequested = debugHalted = true;
            debugStepActive = false;
        }

        private uint ReadSystemHandlerControlState()
        {
            var value = base.ReadDoubleWord(SystemHandlerControlState) & ~MonitorActive;
            // Renode groups active bits in 32-bit windows starting at vector 16 plus eight times the offset.
            var exceptionStates = ReadActiveVectorWindow(this, -2, false);
            return (exceptionStates & (1u << DebugMonitorVector)) == 0 ? value : value | MonitorActive;
        }

        private bool DebugMonitorPending => GetPendingInterrupts().Contains(DebugMonitorVector);
        // External debug commands may carry a CPU bus context without being guest execution.
        private bool IsGuestDebugAccess => machine.GetSystemBus(this).TryGetCurrentCPU(out var cpu) && cpu.OnPossessedThread;
        private bool CanEnterDebugState => setDebugHalted != null && haltingDebugEnabled && !debugHalted;
        private bool DebugInterruptsMasked => haltingDebugEnabled && debugInterruptMaskEnabled;

        private static bool IsUnimplementedInterruptRegister(long offset)
            => IsUnimplementedBitmap(offset, SetEnable) || IsUnimplementedBitmap(offset, ClearEnable) ||
               IsUnimplementedBitmap(offset, SetPending) || IsUnimplementedBitmap(offset, ClearPending) ||
               IsUnimplementedBitmap(offset, Active) ||
               (offset >= PriorityBase + ExternalInterruptLines && offset < GenericPriorityEnd);

        private static bool IsUnimplementedBitmap(long offset, long firstRegister)
            => offset >= firstRegister + ExternalInterruptLines / 8 && offset < firstRegister + BitmapRegisterSpan;

        // Renode keeps these operations private. Reuse its active state, pending queue, and priority calculation.
        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "HandlePriorityWrite")]
        private static extern void WriteInternalPriorities(NVIC nvic, long offset, bool externalInterrupt, uint value, bool isSecure);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ClearPending")]
        private static extern void ClearExceptionPending(NVIC nvic, int interrupt);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "DoesAPreemptB")]
        private static extern bool HasHigherPriority(NVIC nvic, int candidate, int current);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "CanSynchronousExceptionBecomeActive")]
        private static extern bool CanExceptionPreempt(NVIC nvic, int interrupt, int? ignoredActiveException);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "CanSynchronousExceptionBecomeActiveBeforeOriginal")]
        private static extern bool CanExceptionPreemptBeforeOriginal(NVIC nvic, int interrupt, int originalException);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "GetActive")]
        private static extern uint ReadActiveVectorWindow(NVIC nvic, int offset, bool isSecure);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "activeIRQs")]
        private static extern ref Stack<int> GetActiveExceptionStack(NVIC nvic);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "RestoreAcknowledgedExceptionAsPending")]
        private static extern void RestoreAcknowledgedException(NVIC nvic, int originalException);

        private static readonly FieldInfo irqStatesField = typeof(NVIC).GetField("irqs", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly Action<NVIC, bool> setRenodeDebugInterruptMask = typeof(NVIC)
            .GetMethod("SetDebugInterruptMask", new[] { typeof(bool) })?.CreateDelegate<Action<NVIC, bool>>();

        private readonly IMachine machine;
        [Transient]
        private object irqStateLock;
        private Func<bool> softwareResetInProgress;
        private Action<bool> setDebugHalted;
        private Func<ulong> executedInstructions;
        private Func<uint, uint?> readDebugRegister;
        private Action<uint, uint> writeDebugRegister;
        private ulong lastObservedInstructions;
        // A software reset retains these bits without replaying a DEMCR write through the DWT hook.
        private uint debugColdControl, debugFaultStatus;
        private uint debugHaltingStickyStatus, debugRegisterData;
        private bool debugRegisterTransferInProgress;
        private bool debugMonitorRequest;
        private bool hardFaultDebugEvent;
        private bool haltingDebugEnabled, debugHalted, debugHaltRequested, resetVectorCatchArmed;
        private bool debugStepEnabled, debugStepActive;
        private bool debugInterruptMaskEnabled;
        private bool dwtHaltingSupported;

        private const long Cpuid = 0xD00, InterruptControlState = 0xD04, SystemHandlerPriority3 = 0xD20, SystemHandlerControlState = 0xD24;
        private const long ConfigurableFaultStatus = 0xD28, HardFaultStatus = 0xD2C, DebugFaultStatus = 0xD30;
        private const long DebugHaltingControlStatus = 0xDF0, DebugCoreRegisterSelect = 0xDF4;
        private const long DebugCoreRegisterData = 0xDF8, DebugMonitorControl = 0xDFC;
        private const long ProcessorFeature0 = 0xD40, MemoryModelFeature2 = 0xD58, InstructionSetAttributes4 = 0xD70;
        private const long InterruptControllerType = 0x004, AuxiliaryControl = 0x008;
        private const long SetEnable = 0x100, ClearEnable = 0x180, SetPending = 0x200, ClearPending = 0x280, Active = 0x300;
        private const long BitmapRegisterSpan = 0x40, PriorityBase = 0x400, GenericPriorityEnd = 0x7F0;
        private const long SoftwareTriggerInterrupt = 0xF00;
        private const uint CortexM33R0P4 = 0x410FD214;
        private const uint ReturnToBase = 1u << 11, ExternalInterruptPending = 1u << 22, InterruptPreempt = 1u << 23;
        private const uint ClearSystemPendingMask = (1u << 25) | (1u << 27) | (1u << 30);
        private const uint ExternalInterruptLines = 192;
        private const uint SoftwareInterruptIdMask = 0x1FF;
        private const uint DisableFPUExceptionOutputs = 1u << 10;
        private const uint HaltedEvent = 1u << 0, Breakpoint = 1u << 1, DWTTrap = 1u << 2, VectorCatch = 1u << 3;
        private const uint HardFaultVectorTable = 1u << 1, HardFaultForced = 1u << 30, HardFaultDebugEvent = 1u << 31;
        private const uint MonitorEnable = 1u << 16, MonitorPending = 1u << 17;
        private const uint MonitorActive = 1u << 8, MonitorRequest = 1u << 19;
        private const uint ResetVectorCatch = 1u << 0, InterruptErrorVectorCatch = 1u << 9, HardErrorVectorCatch = 1u << 10;
        private const uint VectorCatchMask = 0x000007F1;
        private const uint TraceEnable = 1u << 24, ColdDebugControlMask = TraceEnable | VectorCatchMask;
        private const uint DebugKey = 0xA05F, HaltingDebugEnable = 1u << 0, HaltRequest = 1u << 1, StepEnable = 1u << 2;
        private const uint MaskInterrupts = 1u << 3;
        private const uint RegisterReady = 1u << 16, Halted = 1u << 17, Sleeping = 1u << 18, LockedUp = 1u << 19;
        private const uint DebugRegisterSelectorMask = 0xFF, DebugRegisterWrite = 1u << 16;
        private const uint RetireSticky = 1u << 24, ResetSticky = 1u << 25, RestartSticky = 1u << 26;
        private const int NMIInput = -14, ResetVector = 1, NMIVector = 2, HardFaultVector = 3, UsageFaultVector = 6, DebugMonitorVector = 12;
        private const int PendSVVector = 14, SysTickVector = 15, FirstExternalVector = 16;
        internal const byte PriorityMask = 0xE0;

        internal enum DWTDebugEventResult : uint
        {
            None = 0,
            DebugMonitor = 1,
            Halt = 2,
        }
    }
}
