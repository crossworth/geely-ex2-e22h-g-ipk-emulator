using System;
using System.Collections.Generic;
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    public sealed class YuntuTriggerMux : IDoubleWordPeripheral, IKnownSize, IGPIOReceiver, INumberedGPIOOutput
    {
        public YuntuTriggerMux(IMachine machine, YuntuIPC clocks, int clockIndex)
        {
            this.machine = machine;
            this.clocks = clocks;
            this.clockIndex = clockIndex;
            var connections = new Dictionary<int, IGPIO>();
            for(var output = 0; output < selections.Length * 4; output++)
            {
                connections.Add(output, new GPIO());
            }
            Connections = connections;
            levels[SupplyHigh] = true;
            clocks.Connect(clockIndex, UpdateRoutes, Reset);
        }

        public long Size => selections.Length * 4;
        public IReadOnlyDictionary<int, IGPIO> Connections { get; }

        public void SynchronizeRouteWrites()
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
                    for(var index = 0; index < selections.Length; index++)
                    {
                        bus.AddWatchpointHook(region.Range.StartAddress + (uint)index * 4, SysbusAccessWidth.DoubleWord,
                            Access.Write, YuntuCortexM.BeforeTimedAccess);
                    }
                }
            }
        }

        public void Reset()
        {
            Array.Clear(selections, 0, selections.Length);
            UpdateRoutes();
        }

        public uint ReadDoubleWord(long offset)
        {
            clocks.CheckGuestBusClockAccess(this, clockIndex);
            return selections[offset / 4];
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            var bus = machine.GetSystemBus(this);
            bus.TryGetCurrentCPU(out var cpu);
            var synchronized = cpu is YuntuCortexM { SupportsMMIOPrefixSync: true } yuntuCpu
                && offset % sizeof(uint) == 0
                && bus.TryGetTransactionInitiator(out var initiator) && ReferenceEquals(initiator, yuntuCpu)
                && yuntuCpu.TrySyncTimeBeforeTimedMMIO();
            clocks.CheckGuestBusClockAccess(this, clockIndex);
            var index = (int)(offset / 4);
            if((selections[index] & Lock) != 0 || clocks.IsResetAsserted(clockIndex))
            {
                return;
            }
            if(!synchronized)
            {
                cpu?.SyncTime();
            }
            selections[index] = value & (Lock | SelectMask);
            var outputChanged = false;
            for(var lane = 0; lane < 4; lane++)
            {
                var source = Source(index, lane);
                var output = Connections[index * 4 + lane];
                var level = active && levels[source];
                outputChanged |= output.IsSet != level;
                output.Set(level);
            }
            if(outputChanged && cpu is TranslationCPU translatingCPU)
            {
                // The completed write can introduce a deadline in a downstream peripheral.
                translatingCPU.RequestTranslationBlockRestart(quiet: true);
            }
        }

        public void OnGPIO(int number, bool value)
        {
            if(number <= SupplyHigh || number >= levels.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(number));
            }
            if(levels[number] == value)
            {
                return;
            }
            levels[number] = value;
            if(!active)
            {
                return;
            }
            for(var index = 0; index < selections.Length; index++)
            {
                if(selections[index] == 0)
                {
                    continue;
                }
                for(var lane = 0; lane < 4; lane++)
                {
                    if(Source(index, lane) == number)
                    {
                        // A routed pin may synchronously change the source again.
                        Connections[index * 4 + lane].Set(active && levels[number]);
                    }
                }
            }
        }

        private void UpdateRoutes()
        {
            // Signal routing remains available in DeepSleep and Standby with the IPC gate enabled.
            active = clocks.ClockEnabled(clockIndex) && !clocks.IsPowerDown;
            for(var index = 0; index < selections.Length; index++)
            {
                for(var lane = 0; lane < 4; lane++)
                {
                    Connections[index * 4 + lane].Set(active && levels[Source(index, lane)]);
                }
            }
        }

        private uint Source(int register, int lane) => (selections[register] >> (8 * lane)) & 0x7f;

        private const uint Lock = 1u << 31, SelectMask = 0x7f7f7f7f;
        private const int SupplyHigh = 1;
        private readonly IMachine machine;
        private readonly YuntuIPC clocks;
        private readonly int clockIndex;
        private readonly uint[] selections = new uint[32];
        private readonly bool[] levels = new bool[128];
        private bool active;
    }
}
