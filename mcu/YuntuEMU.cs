using System;
using System.Numerics;
using Antmicro.Migrant.Hooks;
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    public sealed class YuntuEMU : IDoubleWordPeripheral, IKnownSize, IDisposable
    {
        public YuntuEMU(IMachine machine, YuntuCortexM cpu, YuntuIPC clocks, int clockIndex,
            YuntuResetController resetController = null)
        {
            this.machine = machine;
            this.cpu = cpu;
            this.clocks = clocks;
            this.clockIndex = clockIndex;
            this.resetController = resetController;
            pageSize = cpu.PageSize;
            trappedPages = new bool[SramSize / pageSize];
            clocks.Connect(clockIndex, UpdateInjection, Reset);
            machine.MachineReset += OnMachineReset;
        }

        public long Size => 0x12c;
        public GPIO IRQ { get; } = new GPIO();

        public void SynchronizeTimedAccesses() => YuntuCortexM.InstallTimedAccessHooks(machine, this, GetTimedAccess);

        private static Access GetTimedAccess(long offset) => offset switch
        {
            < InjectionEnd => Access.Write,
            // Capture the first word of an LDM/STM that also touches flags or error counters.
            >= ErrorInterruptEnable => Access.ReadAndWrite,
            _ => 0,
        };

        private void PrepareAccess(long offset, Access access)
        {
            if((GetTimedAccess(offset) & access) != 0)
            {
                YuntuCortexM.SyncTimedAccess(machine.GetSystemBus(this));
            }
            clocks.CheckGuestBusClockAccess(this, clockIndex);
        }

        public void Reset()
        {
            globalEnable = false;
            channelEnable = 0;
            interruptEnable = 0;
            Array.Clear(channels, 0, channels.Length);
            UpdateInjection();
            UpdateIRQ();
        }

        public void Dispose()
        {
            machine.MachineReset -= OnMachineReset;
            EmulationManager.Instance.EmulationChanged -= RestoreInjectionMaps;
        }

        public uint ReadDoubleWord(long offset)
        {
            PrepareAccess(offset, Access.Read);
            switch(offset)
            {
                case GlobalControl: return globalEnable ? 1u : 0;
                case ChannelControl: return channelEnable;
                case ErrorInterruptEnable: return interruptEnable;
                case ErrorInterruptFlags: return interruptFlags;
            }
            if(offset >= InjectionBase && offset < InjectionEnd)
            {
                var channel = channels[(offset - InjectionBase) / ChannelStride];
                switch(offset % ChannelStride)
                {
                    case 0: return channel.InjectionAddress;
                    case 4: return channel.CheckMask;
                    case 8: return channel.DataMask;
                }
            }
            if(offset >= InfoBase && offset < Size)
            {
                var channel = channels[(offset - InfoBase) / ChannelStride];
                switch(offset % ChannelStride)
                {
                    case 0: return channel.ErrorAddress;
                    case 4: return channel.ErrorSyndrome;
                    case 8: return channel.CorrectableCount;
                }
            }
            return 0;
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            PrepareAccess(offset, Access.Write);
            if(clocks.IsResetAsserted(clockIndex))
            {
                return;
            }
            switch(offset)
            {
                case GlobalControl:
                    globalEnable = (value & 1) != 0;
                    UpdateInjection();
                    return;
                case ChannelControl:
                    channelEnable = value & ChannelMask;
                    UpdateInjection();
                    return;
                case ErrorInterruptEnable:
                    interruptEnable = value & InterruptMask;
                    UpdateIRQ();
                    return;
                case ErrorInterruptFlags:
                    interruptFlags &= ~value;
                    UpdateIRQ();
                    return;
                case InfoBase + 8:
                case InfoBase + ChannelStride + 8:
                    if(value == 0)
                    {
                        channels[(offset - InfoBase) / ChannelStride].CorrectableCount = 0;
                    }
                    return;
            }
            if(offset < InjectionBase || offset >= InjectionEnd)
            {
                return;
            }
            var index = (int)((offset - InjectionBase) / ChannelStride);
            ref var channel = ref channels[index];
            switch(offset % ChannelStride)
            {
                case 0: channel.InjectionAddress = value; break;
                case 4: channel.CheckMask = value & 0x7f; break;
                case 8: channel.DataMask = value; break;
                default: return;
            }
            channelEnable &= ~(1u << index);
            DecodeInjection(ref channel);
            UpdateInjection();
        }

        internal bool InjectionActive => activeChannels != 0;

        internal uint ReadErrorMask(long wordOffset)
        {
            if(cpu.SupportsMMIOPrefixSync && cpu.OnPossessedThread &&
                machine.GetSystemBus(this).TryGetTransactionInitiator(out var source) && source == cpu)
            {
                cpu.TrySyncTimeBeforeTimedMMIO();
            }
            var bank = (int)(wordOffset / BankSize);
            if((activeChannels & (1u << bank)) == 0)
            {
                return 0;
            }
            ref var channel = ref channels[bank];
            var address = SramBase + (uint)wordOffset;
            if(channel.InjectionAddress != 0 && (channel.InjectionAddress & ~3u) != address)
            {
                return 0;
            }
            // A different valid codeword changes the returned data without raising an ECC event.
            if(channel.InjectionSyndrome == 0)
            {
                return channel.DataMask;
            }
            channel.ErrorAddress = address;
            channel.ErrorSyndrome = channel.InjectionSyndrome;
            if(channel.Correctable)
            {
                if(channel.CorrectableCount < byte.MaxValue)
                {
                    channel.CorrectableCount++;
                }
                interruptFlags |= 1u << bank;
                UpdateIRQ();
                return channel.ReadDelta;
            }
            interruptFlags |= 1u << (16 + bank);
            UpdateIRQ();
            throw new BusAccessException(BusAccessError.GenericError);
        }

        private void UpdateInjection()
        {
            var nextChannels = globalEnable && clocks.ClockEnabled(clockIndex) ? channelEnable : 0;
            for(var bank = 0; bank < channels.Length; bank++)
            {
                if((channels[bank].CheckMask | channels[bank].DataMask) == 0)
                {
                    nextChannels &= ~(1u << bank);
                }
            }
            if((activeChannels | nextChannels) == 0)
            {
                return;
            }
            activeChannels = nextChannels;
            // PFlash can consume the stock TLib's page watch list. Use executable I/O flags instead,
            // and leave every unarmed SRAM page on the normal native memory path.
            var mappingChanged = false;
            var anyTrapped = false;
            for(var page = 0; page < trappedPages.Length; page++)
            {
                var offset = (uint)page * pageSize;
                var bank = offset / BankSize;
                var target = channels[bank].InjectionAddress;
                var address = SramBase + offset;
                var trap = (activeChannels & (1u << (int)bank)) != 0 &&
                    (target == 0 || (target >= address && target < address + pageSize));
                anyTrapped |= trap;
                if(trap == trappedPages[page])
                {
                    continue;
                }
                trappedPages[page] = trap;
                cpu.RegisterAccessFlags(address, pageSize, isIoMemory: trap);
                cpu.OrderTranslationBlocksInvalidation(new IntPtr(address), new IntPtr(address + pageSize), true);
                mappingChanged = true;
            }
            if(mappingChanged)
            {
                cpu.SetSRAMInjectionActive(anyTrapped);
                cpu.FlushTlb();
                cpu.InvalidateTranslationBlocks();
            }
        }

        [LatePostDeserialization]
        private void ScheduleMappingRestore()
        {
            if(InjectionActive)
            {
                // The CPU recreates its native RAM mappings during snapshot loading.
                EmulationManager.Instance.EmulationChanged += RestoreInjectionMaps;
            }
        }

        private void RestoreInjectionMaps()
        {
            var manager = EmulationManager.Instance;
            manager.EmulationChanged -= RestoreInjectionMaps;
            if(!manager.CurrentEmulation.TryGetMachineName(machine, out _))
            {
                return;
            }
            cpu.SetSRAMInjectionActive(Array.IndexOf(trappedPages, true) >= 0);
            for(var page = 0; page < trappedPages.Length; page++)
            {
                if(trappedPages[page])
                {
                    cpu.RegisterAccessFlags(SramBase + (uint)page * pageSize, pageSize, isIoMemory: true);
                }
            }
            cpu.FlushTlb();
        }

        private void UpdateIRQ() => IRQ.Set((interruptFlags & interruptEnable) != 0);

        private void OnMachineReset(IMachine _)
        {
            if(resetController?.WasPowerOnReset != false)
            {
                interruptFlags = 0;
                UpdateIRQ();
            }
        }

        private static void DecodeInjection(ref Channel channel)
        {
            // The ME05 check matrix is unavailable. Use a shortened extended Hamming SECDED code
            // with six position bits and one overall parity bit for the modeled syndrome.
            var positionSyndrome = channel.CheckMask & 0x3f;
            var oddParity = ((BitOperations.PopCount(channel.DataMask) + BitOperations.PopCount(channel.CheckMask)) & 1) != 0;
            var bit = 0;
            for(uint position = 1; position <= 38; position++)
            {
                if(BitOperations.IsPow2(position))
                {
                    continue;
                }
                if((channel.DataMask & (1u << bit++)) != 0)
                {
                    positionSyndrome ^= position;
                }
            }

            channel.InjectionSyndrome = positionSyndrome | (oddParity ? 0x40u : 0);
            channel.Correctable = oddParity && positionSyndrome <= 38;
            channel.ReadDelta = channel.DataMask;
            if(channel.Correctable && positionSyndrome != 0 && !BitOperations.IsPow2(positionSyndrome))
            {
                var dataBit = (int)positionSyndrome - BitOperations.Log2(positionSyndrome) - 2;
                channel.ReadDelta ^= 1u << dataBit;
            }
        }

        private struct Channel
        {
            public uint InjectionAddress, CheckMask, DataMask, InjectionSyndrome, ReadDelta;
            public uint ErrorAddress, ErrorSyndrome;
            public byte CorrectableCount;
            public bool Correctable;
        }

        internal const uint SramBase = 0x1fff0000, SramSize = 0x20000;
        private const uint BankSize = SramSize / 2, ChannelMask = 3, InterruptMask = 0x00030003;
        private const int GlobalControl = 0, ChannelControl = 4, InjectionBase = 0x10, InjectionEnd = 0x30;
        private const int ErrorInterruptEnable = 0x100, ErrorInterruptFlags = 0x104, InfoBase = 0x110, ChannelStride = 0x10;
        private readonly IMachine machine;
        private readonly YuntuCortexM cpu;
        private readonly YuntuIPC clocks;
        private readonly YuntuResetController resetController;
        private readonly int clockIndex;
        private readonly uint pageSize;
        private readonly bool[] trappedPages;
        private readonly Channel[] channels = new Channel[2];
        private uint channelEnable, activeChannels, interruptEnable, interruptFlags;
        private bool globalEnable;
    }
}
