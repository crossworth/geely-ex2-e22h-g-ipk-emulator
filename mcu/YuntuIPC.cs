using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    public sealed class YuntuIPC : IDoubleWordPeripheral, IKnownSize
    {
        public YuntuIPC(IMachine machine, YuntuSystemClock systemClock)
        {
            this.machine = machine;
            this.systemClock = systemClock;
            systemClock.ClockChanged += UpdateClocks;
        }

        public long Size => RegisterCount * 4;

        internal bool IsPowerDown => systemClock.IsPowerDown;
        internal bool IsStandby => systemClock.PowerMode == YuntuPowerMode.Standby;

        // A completion can trigger another peripheral on the same clock edge.
        internal event Action ClocksUpdated;

        public void SynchronizeClockWrites()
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
                    for(var index = 0; index < RegisterCount; index++)
                    {
                        if(clockChanged[index] != null || resetAsserted[index] != null)
                        {
                            bus.AddWatchpointHook(region.Range.StartAddress + (uint)index * 4, SysbusAccessWidth.DoubleWord,
                                Access.Write, YuntuCortexM.BeforeTimedAccess);
                        }
                    }
                }
            }
        }

        public void Reset()
        {
            Array.Clear(registers, 0, registers.Length);
            UpdateClocks();
        }

        public uint ReadDoubleWord(long offset) => registers[offset / 4];

        public void WriteDoubleWord(long offset, uint value)
        {
            var index = (int)(offset / 4);
            value &= Writable;
            var bus = machine.GetSystemBus(this);
            var hasConsumer = clockChanged[index] != null || resetAsserted[index] != null;
            var timedCpu = hasConsumer && bus.TryGetTransactionInitiator(out var initiator)
                && initiator is YuntuCortexM yuntuCpu && yuntuCpu.TrySyncTimeBeforeTimedMMIO() ? yuntuCpu : null;
            // Clock callbacks invoked by synchronization can also modify the register.
            var old = registers[index];
            if(value == old)
            {
                return;
            }
            var assertingReset = (old & ResetAsserted) == 0 && (value & ResetAsserted) != 0;
            var hasCallback = clockChanged[index] != null || (assertingReset && resetAsserted[index] != null);
            var cpu = hasCallback ? timedCpu ?? (bus.TryGetCurrentCPU(out var currentCPU) ? currentCPU : null) : null;
            if(timedCpu == null)
            {
                cpu?.SyncTime();
            }
            registers[index] = value;
            if(assertingReset)
            {
                resetAsserted[index]?.Invoke();
            }
            clockChanged[index]?.Invoke();
            ClocksUpdated?.Invoke();
            if(cpu is TranslationCPU translatingCPU)
            {
                // A peripheral can schedule a new deadline while applying the clock or reset change.
                translatingCPU.RequestTranslationBlockRestart(quiet: true);
            }
        }

        public void Connect(int index, Action updateClock, Action softwareReset = null)
        {
            clockChanged[index] += updateClock;
            resetAsserted[index] += softwareReset;
        }

        public ulong CoreBusFrequency(int index) => ClockEnabled(index) ? systemClock.CoreBusFrequency : 0;

        internal (ulong Frequency, uint Divider) CoreBusClock(int index)
        {
            var (frequency, divider) = systemClock.CoreBusClock;
            return (ClockEnabled(index) ? frequency : 0, divider);
        }

        public ulong FastBusFrequency(int index) => ClockEnabled(index) ? systemClock.FastBusFrequency : 0;
        public ulong SlowBusFrequency(int index) => ClockEnabled(index) ? systemClock.SlowBusFrequency : 0;

        internal (ulong Frequency, uint Divider) FastBusClock(int index)
        {
            var (frequency, divider) = systemClock.FastBusClock;
            return (ClockEnabled(index) ? frequency : 0, divider);
        }

        internal (ulong Frequency, uint Divider) SlowBusClock(int index)
        {
            var (frequency, divider) = systemClock.SlowBusClock;
            return (ClockEnabled(index) ? frequency : 0, divider);
        }

        public ulong FunctionalFrequency(int index)
        {
            var (sourceFrequency, divider) = FunctionalClock(index);
            return sourceFrequency / divider;
        }

        public ulong SourceFrequency(int source) => systemClock.SourceFrequency(source);

        public bool IsResetAsserted(int index) => (registers[index] & ResetAsserted) != 0;

        internal bool ClockEnabled(int index) => (registers[index] & (Enable | ResetAsserted)) == Enable;

        internal void CheckGuestBusClockAccess(IBusPeripheral peripheral, int index)
        {
            // The ME0 IP clock control table specifies a fault for guest accesses with CLKEN off.
            if((registers[index] & (Enable | ResetAsserted)) == 0
                && machine.GetSystemBus(peripheral).TryGetTransactionInitiator(out var initiator)
                && initiator is ICPU cpu && cpu.OnPossessedThread)
            {
                throw new BusAccessException(BusAccessError.GenericError);
            }
        }

        internal (ulong SourceFrequency, uint Divider) FunctionalClock(int index)
        {
            var control = registers[index];
            var sourceFrequency = ClockEnabled(index) && !IsPowerDown
                ? systemClock.SourceFrequency((int)((control >> 8) & 7)) : 0;
            return (sourceFrequency, ((control >> 16) & 0xf) + 1);
        }

        internal (ulong Frequency, uint Divider) FunctionalClockRatio(int index)
        {
            var control = registers[index];
            var (frequency, divider) = systemClock.SourceClockRatio((int)((control >> 8) & 7));
            return (ClockEnabled(index) && !IsPowerDown ? frequency : 0,
                divider * (((control >> 16) & 0xf) + 1));
        }

        private void UpdateClocks()
        {
            foreach(var update in clockChanged)
            {
                update?.Invoke();
            }
            ClocksUpdated?.Invoke();
        }

        private const int RegisterCount = 128;
        private const uint Enable = 1, ResetAsserted = 2, Writable = 0x000f0703;
        private readonly IMachine machine;
        private readonly YuntuSystemClock systemClock;
        private readonly uint[] registers = new uint[RegisterCount];
        private readonly Action[] clockChanged = new Action[RegisterCount];
        private readonly Action[] resetAsserted = new Action[RegisterCount];
    }
}
