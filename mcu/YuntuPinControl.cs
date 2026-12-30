using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.Miscellaneous;

namespace Antmicro.Renode.Peripherals.GPIOPort
{
    public sealed class YuntuPinControl : IDoubleWordPeripheral, IKnownSize
    {
        public YuntuPinControl(IMachine machine, YuntuIPC clocks, int clockIndex)
        {
            this.machine = machine;
            this.clocks = clocks;
            this.clockIndex = clockIndex;
            clocks.Connect(clockIndex, updateClock: null, softwareReset: Reset);
        }

        public long Size => registers.Length * sizeof(uint);
        public event Action<int> FunctionChanged;
        public event Action<int> OutputFunctionChanged;
        internal event Action<int, bool> PadConfigurationChanged;

        internal void SynchronizePadWrite(int pin)
        {
            var mask = 1u << pin;
            SetPadWriteWatchpoint(pin, (synchronizedPins | filteredPins) | mask);
            synchronizedPins |= mask;
        }

        internal void SetFilteredPadWrite(int pin, bool enabled)
        {
            var mask = 1u << pin;
            var next = enabled ? filteredPins | mask : filteredPins & ~mask;
            SetPadWriteWatchpoint(pin, synchronizedPins | next);
            filteredPins = next;
        }

        private void SetPadWriteWatchpoint(int pin, uint nextTimedPins)
        {
            var mask = 1u << pin;
            var timedPins = synchronizedPins | filteredPins;
            if(((timedPins ^ nextTimedPins) & mask) == 0
                || (machine.TryGetByName("sysbus.cpu", out YuntuCortexM cpu) && cpu.SupportsMMIOPrefixSync))
            {
                return;
            }
            var bus = machine.SystemBus;
            foreach(var point in machine.GetPeripheralRegistrationPoints(bus, this))
            {
                if(point is BusRangeRegistration region && region.Offset == 0)
                {
                    var address = region.Range.StartAddress + (uint)pin * sizeof(uint);
                    if((nextTimedPins & mask) != 0)
                    {
                        bus.AddWatchpointHook(address, SysbusAccessWidth.DoubleWord, Access.Write, YuntuCortexM.BeforeTimedAccess);
                    }
                    else
                    {
                        bus.RemoveWatchpointHook(address, YuntuCortexM.BeforeTimedAccess);
                    }
                }
            }
        }

        public void Reset()
        {
            uint changed = 0;
            for(var pin = 0; pin < registers.Length; pin++)
            {
                if((registers[pin] & MuxMask) != 0)
                {
                    changed |= 1u << pin;
                }
            }
            Array.Clear(registers, 0, registers.Length);
            for(var pin = 0; pin < registers.Length; pin++)
            {
                var muxChanged = (changed & (1u << pin)) != 0;
                if(muxChanged)
                {
                    FunctionChanged?.Invoke(pin);
                }
                PadConfigurationChanged?.Invoke(pin, muxChanged);
                OutputFunctionChanged?.Invoke(pin);
            }
        }

        public uint ReadDoubleWord(long offset) => registers[offset / sizeof(uint)];

        public void WriteDoubleWord(long offset, uint value)
        {
            var pin = (int)(offset / sizeof(uint));
            var mask = 1u << pin;
            var changesPad = ((registers[pin] ^ value) & (MuxMask | PullMask)) != 0;
            TranslationCPU cpuToRestart = null;
            if(changesPad || ((synchronizedPins | filteredPins) & mask) != 0)
            {
                var bus = machine.GetSystemBus(this);
                if(bus.TryGetTransactionInitiator(out var initiator)
                    && initiator is YuntuCortexM cpu && cpu.TrySyncTimeBeforeTimedMMIO())
                {
                    cpuToRestart = cpu;
                }
                else if(changesPad && bus.TryGetCurrentCPU(out var currentCPU))
                {
                    currentCPU.SyncTime();
                    cpuToRestart = currentCPU as TranslationCPU;
                }
            }
            if(clocks.IsResetAsserted(clockIndex))
            {
                return;
            }
            var changed = registers[pin] ^ value;
            var padChanged = (changed & (MuxMask | PullMask)) != 0;
            registers[pin] = value & (MuxMask | PadControlMask);
            var muxChanged = (changed & MuxMask) != 0;
            if(muxChanged)
            {
                // Let peripherals settle their output for the new function before applying the drive.
                FunctionChanged?.Invoke(pin);
            }
            if(padChanged)
            {
                PadConfigurationChanged?.Invoke(pin, muxChanged);
            }
            if(muxChanged)
            {
                OutputFunctionChanged?.Invoke(pin);
            }
            if(padChanged)
            {
                cpuToRestart?.RequestTranslationBlockRestart(quiet: true);
            }
        }

        public uint SelectedFunction(int pin) => (registers[pin] & MuxMask) >> MuxShift;
        public bool IsSelected(int pin, uint function) => SelectedFunction(pin) == function;
        internal bool HasPull(int pin) => (registers[pin] & PullEnable) != 0;
        internal bool HasPullUp(int pin) => (registers[pin] & PullMask) == PullMask;

        private const int MuxShift = 8;
        private const uint MuxMask = 7u << MuxShift;
        private const uint PullEnable = 1u << 1;
        private const uint PullMask = 3;
        private const uint PadControlMask = 0x57;
        private readonly uint[] registers = new uint[32];
        private readonly IMachine machine;
        private readonly YuntuIPC clocks;
        private readonly int clockIndex;
        private uint synchronizedPins;
        private uint filteredPins;
    }
}
