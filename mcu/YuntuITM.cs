using System;
using Antmicro.Migrant;
using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.IRQControllers;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;
using Antmicro.Renode.Utilities;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    public sealed class YuntuITM : IDoubleWordPeripheral, IWordPeripheral, IBytePeripheral, IKnownSize, IGPIOReceiver, IDisposable
    {
        public YuntuITM(IMachine machine, YuntuCortexM cpu, YuntuNVIC nvic, YuntuSystemClock clock, YuntuResetController resetController)
        {
            this.machine = machine;
            this.cpu = cpu;
            this.nvic = nvic;
            this.clock = clock;
            this.resetController = resetController;
            timestampTimer = new LimitTimer(machine.ClockSource, TimeInterval.TicksPerSecond, this, "ITM local timestamp",
                workMode: WorkMode.OneShot, eventEnabled: true);
            timestampTimer.LimitReached += OnTimestampDeadline;
            nvic.DebugTraceStateChanged += OnDebugTraceStateChanged;
            nvic.ArchitecturalDebugExited += EmitSynchronization;
            clock.ClockChanged += UpdateTimestampClock;
            UpdateTimestampClock();
        }

        public void Dispose()
        {
            nvic.DebugTraceStateChanged -= OnDebugTraceStateChanged;
            nvic.ArchitecturalDebugExited -= EmitSynchronization;
            clock.ClockChanged -= UpdateTimestampClock;
            timestampTimer.LimitReached -= OnTimestampDeadline;
        }

        public event Action<byte[]> TracePacket
        {
            add
            {
                var wasObserved = TraceObserved;
                if(!wasObserved)
                {
                    AdvanceTimestamp();
                }
                tracePacket += value;
                if(!wasObserved && TraceObserved)
                {
                    ScheduleTimestamp();
                    TraceObservationChanged?.Invoke();
                }
            }
            remove
            {
                var wasObserved = TraceObserved;
                tracePacket -= value;
                if(wasObserved && !TraceObserved)
                {
                    ScheduleTimestamp();
                    TraceObservationChanged?.Invoke();
                }
            }
        }

        public long Size => 0x1000;

        internal event Action HardwareTraceStateChanged;
        internal event Action SynchronizationStateChanged;
        internal event Action TraceObservationChanged;

        internal bool HardwareTraceEnabled => (traceControl & (ITMEnable | DWTEnable)) == (ITMEnable | DWTEnable);
        internal bool NeedsHardwareSourcePackets => HardwareTraceEnabled && (TraceObserved || timestampRunning);
        internal bool SynchronizationEnabled => (traceControl & (ITMEnable | SyncEnable)) == (ITMEnable | SyncEnable);
        internal bool TraceObserved => tracePacket != null;

        public void SynchronizeTimestampControl()
        {
            var bus = machine.SystemBus;
            foreach(var point in machine.GetPeripheralRegistrationPoints(bus, this))
            {
                if(point is BusRangeRegistration region && region.Offset == 0)
                {
                    bus.AddWatchpointHook(region.Range.StartAddress + TraceControl, SysbusAccessWidth.DoubleWord, Access.Write, BeforeTimedWrite);
                }
            }
        }

        public uint ReadDoubleWord(long offset)
        {
            if(TryGetPort(offset, out var port))
            {
                return ReadPortStatus(port);
            }

            return offset switch
            {
                TraceEnable => portEnables,
                TracePrivilege => privilegeMask,
                TraceControl => traceControl,
                0xFBC => 0x47701A01, // ITM_DEVARCH
                0xFCC => 0x43,       // ITM_DEVTYPE
                0xFD0 => 0x04,       // ITM_PIDR4
                0xFE0 => 0x21,       // ITM_PIDR0
                0xFE4 => 0xBD,       // ITM_PIDR1
                0xFE8 => 0x0B,       // ITM_PIDR2
                0xFF0 => 0x0D,       // ITM_CIDR0
                0xFF4 => 0x90,       // ITM_CIDR1
                0xFF8 => 0x05,       // ITM_CIDR2
                0xFFC => 0xB1,       // ITM_CIDR3
                _ => 0,
            };
        }

        public ushort ReadWord(long offset) => TryGetPort(offset, out var port) ? (ushort)ReadPortStatus(port) : (ushort)0;

        public byte ReadByte(long offset) => TryGetPort(offset, out var port) ? (byte)ReadPortStatus(port) : (byte)0;

        public void WriteDoubleWord(long offset, uint value)
        {
            if(TryGetPort(offset, out var port))
            {
                WritePort(port, value, sizeof(uint));
                return;
            }

            switch(offset)
            {
                case TraceEnable:
                    if(cpu.IsPrivilegedPPBAccess(this))
                    {
                        portEnables = value;
                        break;
                    }

                    for(var group = 0; group < PortGroupCount; group++)
                    {
                        if((privilegeMask & (1u << group)) == 0)
                        {
                            var groupMask = 0xFFu << (group * PortsPerGroup);
                            portEnables = (portEnables & ~groupMask) | (value & groupMask);
                        }
                    }
                    break;
                case TracePrivilege when cpu.IsPrivilegedPPBAccess(this):
                    privilegeMask = value & ((1u << PortGroupCount) - 1);
                    break;
                case TraceControl when cpu.IsPrivilegedPPBAccess(this):
                    if(((traceControl | value) & TimestampEnable) != 0)
                    {
                        SyncGuestTime();
                    }
                    SetTraceControl(value & TraceControlMask);
                    break;
            }
        }

        public void WriteWord(long offset, ushort value)
        {
            if(TryGetPort(offset, out var port))
            {
                WritePort(port, value, sizeof(ushort));
            }
        }

        public void WriteByte(long offset, byte value)
        {
            if(TryGetPort(offset, out var port))
            {
                WritePort(port, value, sizeof(byte));
            }
        }

        public void Reset()
        {
            if(resetController.IsSoftwareResetInProgress)
            {
                return;
            }

            portEnables = 0;
            privilegeMask = 0;
            SetTraceControl(0);
        }

        public void OnGPIO(int number, bool value)
        {
            if(number == 0 && processorClockStopped != value)
            {
                processorClockStopped = value;
                UpdateTimestampClock();
            }
        }

        internal void EmitCounterOverflow(byte eventMask)
        {
            var payload = (byte)(eventMask & EventCounterPayloadMask);
            if(payload != 0)
            {
                EmitHardwareSourcePacket(EventCounterHeader, payload, sizeof(byte));
            }
        }

        internal void EmitExceptionTrace(uint kind, uint exception)
        {
            var payload = (kind << 12) | (exception & 0x1FFu);
            EmitHardwareSourcePacket(ExceptionTraceHeader, payload, sizeof(ushort));
        }

        internal void EmitDataTracePC(int comparator, uint pc)
        {
            // The long format carries the whole address. Its low bit distinguishes PC from Match.
            EmitDataTrace(comparator, DataTracePC, pc & ~1u, sizeof(uint));
        }

        internal void EmitDataTraceAddress(int comparator, uint address)
            => EmitDataTrace(comparator, DataTraceAddress, address, sizeof(uint));

        internal void EmitDataTraceValue(int comparator, uint value, uint bytes, bool write)
        {
            if(bytes is sizeof(byte) or sizeof(ushort) or sizeof(uint))
            {
                var header = DataTraceValue | (write ? DataTraceWrite : 0);
                EmitDataTrace(comparator, header, value, (int)bytes);
            }
        }

        internal void EmitDataTraceMatch(int comparator)
            => EmitDataTrace(comparator, DataTracePC, 1, sizeof(byte));

        internal void EmitPeriodicPCSample(uint pc)
            => EmitHardwareSourcePacket(PeriodicPCSample, pc, sizeof(uint));

        internal void EmitPeriodicSleepSample()
            => EmitHardwareSourcePacket(PeriodicPCSample, 0, sizeof(byte));

        internal void EmitSynchronization()
        {
            var sink = tracePacket;
            if(sink != null && SynchronizationEnabled && nvic.DebugTraceEnabled)
            {
                PublishTracePacket(sink, new byte[] { 0, 0, 0, 0, 0, 0x80 });
            }
        }

        private void EmitDataTrace(int comparator, int header, uint payload, int bytes)
        {
            if((uint)comparator < 4)
            {
                EmitHardwareSourcePacket(header | (comparator << 4), payload, bytes);
            }
        }

        private void EmitHardwareSourcePacket(int header, uint payload, int bytes)
        {
            if(HardwareTraceEnabled && nvic.DebugTraceEnabled)
            {
                EmitSourcePacket(header, payload, bytes);
            }
        }

        private void EmitSourcePacket(int header, uint payload, int bytes)
        {
            uint delta = 0;
            if(timestampRunning && timestampRate != 0)
            {
                AdvanceTimestamp();
                delta = timestampCount;
                timestampCount = 0;
                ScheduleTimestamp();
            }

            var sink = tracePacket;
            if(sink != null)
            {
                PublishTracePacket(sink, EncodeSourcePacket(header, payload, bytes));
                if(delta != 0)
                {
                    PublishTracePacket(sink, EncodeLocalTimestamp(delta));
                }
            }
        }

        private void PublishTracePacket(Action<byte[]> sink, byte[] packet)
        {
            try
            {
                sink(packet);
            }
            catch(Exception error)
            {
                // Observers can be invoked inside a native tlib callback during guest execution.
                this.Log(LogLevel.Error, "Trace consumer failed: {0}", error.Message);
            }
        }

        private void SetTraceControl(uint value)
        {
            var wasHardwareTraceEnabled = HardwareTraceEnabled;
            var neededHardwareSourcePackets = NeedsHardwareSourcePackets;
            var wasSynchronizationEnabled = SynchronizationEnabled;
            traceControl = value;
            UpdateTimestampClock();
            if(wasSynchronizationEnabled != SynchronizationEnabled)
            {
                EmitSynchronization();
                SynchronizationStateChanged?.Invoke();
            }
            if(wasHardwareTraceEnabled != HardwareTraceEnabled || neededHardwareSourcePackets != NeedsHardwareSourcePackets)
            {
                HardwareTraceStateChanged?.Invoke();
            }
        }

        private uint ReadPortStatus(int port) => IsPortEnabled(port) ? StimulusReady : StimulusDisabled;

        private bool IsPortEnabled(int port) => nvic.DebugTraceEnabled && (traceControl & ITMEnable) != 0 && (portEnables & (1u << port)) != 0;

        private void WritePort(int port, uint value, int size)
        {
            if(!IsPortEnabled(port) ||
                ((privilegeMask & (1u << (port / PortsPerGroup))) != 0 && !cpu.IsPrivilegedPPBAccess(this)))
            {
                return;
            }

            if(timestampRunning)
            {
                SyncGuestTime();
            }
            EmitSourcePacket(port << 3, value, size);
        }

        private void SyncGuestTime()
        {
            if(cpu.OnPossessedThread)
            {
                cpu.SyncTime();
            }
        }

        private void OnDebugTraceStateChanged()
        {
            var neededHardwareSourcePackets = NeedsHardwareSourcePackets;
            UpdateTimestampClock();
            if(neededHardwareSourcePackets != NeedsHardwareSourcePackets)
            {
                HardwareTraceStateChanged?.Invoke();
            }
            EmitSynchronization();
        }

        private void UpdateTimestampClock()
        {
            AdvanceTimestamp();
            var enabled = nvic.DebugTraceEnabled && (traceControl & (ITMEnable | TimestampEnable | AsyncTimestampEnable))
                == (ITMEnable | TimestampEnable);
            if(enabled != timestampRunning)
            {
                timestampCount = 0;
                timestampPhase = 0;
                SynchronizeTimestampStimulus(enabled);
            }
            timestampRunning = enabled;
            timestampRate = processorClockStopped ? 0 : clock.CoreBusRate;
            ScheduleTimestamp();
        }

        private void SynchronizeTimestampStimulus(bool enabled)
        {
            var bus = machine.SystemBus;
            foreach(var point in machine.GetPeripheralRegistrationPoints(bus, this))
            {
                if(point is not BusRangeRegistration region || region.Offset != 0)
                {
                    continue;
                }
                var start = region.Range.StartAddress;
                const SysbusAccessWidth widths = SysbusAccessWidth.Byte | SysbusAccessWidth.Word | SysbusAccessWidth.DoubleWord;
                for(var port = 0; port < PortCount; port++)
                {
                    var address = start + (uint)port * sizeof(uint);
                    if(enabled)
                    {
                        bus.AddWatchpointHook(address, widths, Access.Write, BeforeTimedWrite);
                    }
                    else
                    {
                        bus.RemoveWatchpointHook(address, BeforeTimedWrite);
                    }
                }
            }
            if(cpu.OnPossessedThread)
            {
                cpu.RequestReturn();
            }
        }

        // Renode retries watched MMIO at a block boundary so SyncTime can see prior instruction progress.
        private static void BeforeTimedWrite(ICpuSupportingGdb cpu, ulong address, SysbusAccessWidth width, ulong value) { }

        private void OnTimestampDeadline()
        {
            AdvanceTimestamp();
            ScheduleTimestamp();
        }

        private void AdvanceTimestamp()
        {
            var now = machine.ClockSource.CurrentValue.Ticks;
            var ticks = now - timestampUpdatedAt;
            timestampUpdatedAt = now;
            if(!timestampRunning || timestampRate == 0 || ticks == 0)
            {
                return;
            }

            var count = timestampCount + YuntuSystemClock.AdvanceCoreCycles(ticks, timestampRate, ref timestampPhase);
            timestampCount = (uint)(count % TimestampInterval);
            var sink = tracePacket;
            if(sink != null)
            {
                for(var intervals = count / TimestampInterval; intervals != 0; intervals--)
                {
                    PublishTracePacket(sink, EncodeLocalTimestamp(TimestampInterval));
                }
            }
        }

        private void ScheduleTimestamp()
        {
            var enabled = timestampRunning && timestampRate != 0 && TraceObserved;
            if(enabled)
            {
                var deadline = YuntuSystemClock.TicksUntilCoreCycles(TimestampInterval - timestampCount, timestampRate, timestampPhase);
                if(!timestampTimer.Enabled || timestampTimer.Value != deadline)
                {
                    timestampTimer.Value = deadline;
                }
            }
            if(timestampTimer.Enabled != enabled)
            {
                timestampTimer.Enabled = enabled;
            }
        }

        private static byte[] EncodeLocalTimestamp(uint delta)
        {
            if(delta is >= 1 and <= 6)
            {
                return new[] { (byte)(delta << 4) };
            }

            var packet = new byte[delta < (1u << 7) ? 2 : delta < (1u << 14) ? 3 : 4];
            packet[0] = 0xC0;
            for(var index = 1; index < packet.Length; index++)
            {
                var chunk = delta & 0x7F;
                delta >>= 7;
                packet[index] = (byte)(chunk | (delta == 0 ? 0u : 0x80u));
            }
            return packet;
        }

        private static byte[] EncodeSourcePacket(int header, uint payload, int bytes)
        {
            var packet = new byte[bytes + 1];
            var sizeCode = bytes == sizeof(uint) ? 3 : bytes;
            packet[0] = (byte)(header | sizeCode);
            for(var index = 0; index < bytes; index++)
            {
                packet[index + 1] = (byte)(payload >> (index * 8));
            }
            return packet;
        }

        private static bool TryGetPort(long offset, out int port)
        {
            port = (int)(offset / sizeof(uint));
            return offset >= 0 && offset < PortCount * sizeof(uint) && offset % sizeof(uint) == 0;
        }

        private readonly IMachine machine;
        private readonly YuntuCortexM cpu;
        private readonly YuntuNVIC nvic;
        private readonly YuntuSystemClock clock;
        private readonly YuntuResetController resetController;
        private readonly LimitTimer timestampTimer;
        [Transient]
        private Action<byte[]> tracePacket;
        private uint portEnables;
        private uint privilegeMask;
        private uint traceControl;
        private uint timestampCount;
        private UInt128 timestampPhase, timestampRate;
        private ulong timestampUpdatedAt;
        private bool timestampRunning;
        private bool processorClockStopped;

        private const int PortCount = 32, PortsPerGroup = 8, PortGroupCount = PortCount / PortsPerGroup;
        private const long TraceEnable = 0xE00, TracePrivilege = 0xE40, TraceControl = 0xE80;
        private const uint ITMEnable = 1u, TimestampEnable = 1u << 1, SyncEnable = 1u << 2, DWTEnable = 1u << 3, AsyncTimestampEnable = 1u << 4;
        // CoreSight ITM proactively emits a delta before its 21-bit counter could overflow.
        private const uint TimestampInterval = 2_000_000;
        // Retains TraceBusID, TSPrescale, SWOENA, TXENA, SYNCENA, TSENA and ITMENA.
        private const uint TraceControlMask = 0x007F031F;
        private const uint StimulusReady = 1, StimulusDisabled = 2;
        private const byte EventCounterHeader = 0x05, EventCounterPayloadMask = 0x3F, ExceptionTraceHeader = 0x0E;
        private const int DataTracePC = 0x44, DataTraceAddress = 0x4C, DataTraceValue = 0x84, DataTraceWrite = 0x08;
        private const int PeriodicPCSample = 0x14;
    }
}
